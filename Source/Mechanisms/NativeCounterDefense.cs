using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using LihuatLib.Configuration;
using LihuatLib.Core;
using RimWorld;
using Verse;

namespace LihuatLib.Mechanisms
{
    /// <summary>
    /// Counter-defense against external Native precode/VTable hijacking without a CLR Profiler:
    /// tracks VTable slots of protected virtual entries (including dynamically discovered subclasses),
    /// audits/repairs hijacked slots in C++ on a tight interval and on any non-system Native DLL load,
    /// attributes hijackers via ICorProfilerInfo10 or multi-hop trampoline unwrap, suppresses offending
    /// assemblies, and surgically neutralizes confirmed native-hook / raw-reference bridge methods.
    /// </summary>
    internal static class NativeCounterDefense
    {
        private const int ReportBufferCapacity = 128;
        private const int MaxDerivedMethodTablesPerBase = 96;
        private static readonly long WarningCooldownTicks = TimeSpan.FromSeconds(5).Ticks;
        private static readonly long RescanCooldownTicks = TimeSpan.FromSeconds(5).Ticks;

        private static readonly ConcurrentDictionary<IntPtr, MethodBase> trackedMethodsByKey = new();
        private static readonly ConcurrentDictionary<MethodBase, byte> neutralizedMethods = new();
        private static readonly ConcurrentDictionary<Assembly, long> lastAssemblyScanTicks = new();
        private static readonly ConcurrentQueue<(Assembly Offender, string NativeDllName, uint DirectToken)> pendingNeutralizations = new();
        private static readonly ConcurrentDictionary<string, byte> observedForeignDlls = new(StringComparer.OrdinalIgnoreCase);
        private static readonly NativeEntryBackend.HijackReport[] reportBuffer = new NativeEntryBackend.HijackReport[ReportBufferCapacity];
        private static readonly NativeEntryBackend.ForeignModuleRecord[] foreignModuleBuffer = new NativeEntryBackend.ForeignModuleRecord[32];

        private static readonly object derivedCacheLock = new();
        private static int derivedCacheAssemblyCount = -1;
        private static List<Type> concreteCandidateTypes = new();
        private static readonly ConcurrentDictionary<Type, Type[]> derivedTypesCache = new();

        private static readonly OpCode[] singleByteOpCodes = new OpCode[256];
        private static readonly OpCode[] twoByteOpCodes = new OpCode[256];
        private static readonly HashSet<string> systemNativeDlls = new(StringComparer.OrdinalIgnoreCase)
        {
            "kernel32", "kernel32.dll", "kernelbase", "kernelbase.dll",
            "ntdll", "ntdll.dll", "user32", "user32.dll",
            "gdi32", "gdi32.dll", "advapi32", "advapi32.dll",
            "ole32", "ole32.dll", "oleaut32", "oleaut32.dll",
            "shell32", "shell32.dll", "winmm", "winmm.dll",
            "msvcrt", "msvcrt.dll", "ucrtbase", "ucrtbase.dll",
            "bcrypt", "bcrypt.dll", "ws2_32", "ws2_32.dll",
            "psapi", "psapi.dll", "dbghelp", "dbghelp.dll",
            "version", "version.dll", "shlwapi", "shlwapi.dll",
            "comdlg32", "comdlg32.dll", "imm32", "imm32.dll",
            "dxgi", "dxgi.dll", "d3d11", "d3d11.dll", "opengl32", "opengl32.dll",
            "vulkan-1", "vulkan-1.dll", "sdl2", "sdl2.dll", "sdl3", "sdl3.dll",
            "steam_api64", "steam_api64.dll", "coreclr", "coreclr.dll",
            "lihuatnative", "lihuatnative.dll", "lihuatclrhost", "lihuatclrhost.dll"
        };

        private static volatile bool active;
        private static int auditing;
        private static readonly NativeAuditSchedule schedule = new();
        private static long lastWarningTimestamp;
        private static long lastAuditErrorTimestamp;
        private static long auditErrors;
        private static long omittedReports;
        private static int trackedVTableSlots;
        private static long totalRepairs;
        private static long precodeRepairs;
        private static long vtableRepairs;
        private static long siteRepairs;
        private static long relayRepairs;
        private static long controlRepairs;
        private static long failedRepairs;
        private static int neutralizedBridges;
        private static long neutralizedBridgeCalls;

        static NativeCounterDefense()
        {
            FieldInfo[] fields = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i].GetValue(null) is not OpCode op) continue;
                ushort value = (ushort)op.Value;
                if (value < 0x100) singleByteOpCodes[value] = op;
                else if ((value & 0xFF00) == 0xFE00) twoByteOpCodes[value & 0xFF] = op;
            }
        }

        internal static int TrackedVTableSlots => Volatile.Read(ref trackedVTableSlots);
        internal static long TotalRepairs => Interlocked.Read(ref totalRepairs);
        internal static long FailedRepairs => Interlocked.Read(ref failedRepairs);
        internal static int NeutralizedBridges => Volatile.Read(ref neutralizedBridges);
        internal static long NeutralizedBridgeCalls => Interlocked.Read(ref neutralizedBridgeCalls);
        internal static int ForeignModuleCount => observedForeignDlls.Count;

        internal static string FormatSummary()
        {
            long failed = Interlocked.Read(ref failedRepairs);
            long ctrl = Interlocked.Read(ref controlRepairs);
            long omitted = Interlocked.Read(ref omittedReports);
            long errors = Interlocked.Read(ref auditErrors);
            return "vtableSlots=" + TrackedVTableSlots
                + " repairs=" + TotalRepairs
                + " (precode=" + Interlocked.Read(ref precodeRepairs)
                + ",vtable=" + Interlocked.Read(ref vtableRepairs)
                + ",site=" + Interlocked.Read(ref siteRepairs)
                + ",relay=" + Interlocked.Read(ref relayRepairs)
                + (ctrl > 0 ? ",control=" + ctrl : string.Empty)
                + ")"
                + (failed > 0 ? " failed=" + failed : string.Empty)
                + (omitted > 0 ? " omitted=" + omitted : string.Empty)
                + (errors > 0 ? " auditErrors=" + errors : string.Empty)
                + " neutralized=" + NeutralizedBridges + "/" + NeutralizedBridgeCalls
                + " foreignDlls=" + ForeignModuleCount;
        }

        internal static void Install()
        {
            if (active || !HighMechanismPolicy.NativeProtection) return;
            MethodInfo getFnPtr = AccessTools.Method(typeof(RuntimeMethodHandle), nameof(RuntimeMethodHandle.GetFunctionPointer), Type.EmptyTypes);
            MethodInfo filter = AccessTools.DeclaredMethod(typeof(NativeCounterDefense), nameof(FilterFunctionPointer));
            if (getFnPtr != null && filter != null)
            {
                PatchIntegrity.RegisterProtectedHub(getFnPtr);
                NativeIlGuards.RegisterTransform(getFnPtr, typeof(NativeCounterDefense).FullName,
                    NativeIlGuards.ResultOrder + 2, body => IndependentIl.Filter(getFnPtr, body, filter));
            }
            NativeIlGuards.OnScopeCommitted(() => active = true);
        }

        private static IntPtr FilterFunctionPointer(ref RuntimeMethodHandle handle, IntPtr result)
            => FilterFunctionPointerCore(handle, result);

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static IntPtr FilterFunctionPointerCore(RuntimeMethodHandle handle, IntPtr result)
        {
            if (!active || result == IntPtr.Zero
                || CoreClrEntryAddress.ReadingPrecode(handle)
                || ExecutableWriteProtection.IsWriting
                || ScannerSuppressionRegistry.IsInternalRead)
                return result;

            MethodBase method;
            using (ScannerSuppressionRegistry.EnterInternalRead())
                method = RuntimeBodyBoundary.Resolve(handle);
            if (method == null) return result;

            bool protectedInternal = ScannerSuppressionPolicy.IsProtectedInternalTarget(method)
                || PatchIntegrity.IsProtectedHub(method);
            bool guardedVanilla = !protectedInternal
                && ScannerSuppressionRegistry.HasSuppressedAssemblies
                && NativeIlGuards.Contains(method);
            if (!protectedInternal && !guardedVanilla) return result;

            Assembly caller = ScannerSuppressionRegistry.FindExternalCaller(out HarmonyCallContext harmonyContext);
            if (caller == null) return result;
            if (harmonyContext == HarmonyCallContext.PatchCompilation && !protectedInternal) return result;

            if (protectedInternal)
            {
                ScannerSuppressionRegistry.RecordViolation(caller, TamperKind.NativeEntryHijack, method, "GetFunctionPointer");
                throw new UnauthorizedAccessException("External native function pointer access to protected infrastructure method was rejected: "
                    + (method.DeclaringType?.FullName ?? "<global>") + "." + method.Name + ".");
            }
            if (ScannerSuppressionRegistry.IsSuppressed(caller) && !ReferenceEquals(method.Module.Assembly, caller))
            {
                ScannerSuppressionRegistry.RecordSuppressedOperation(caller, "GetFunctionPointer", method);
                throw new UnauthorizedAccessException("Suppressed assembly cannot acquire native function pointer of protected method: "
                    + (method.DeclaringType?.FullName ?? "<global>") + "." + method.Name + ".");
            }
            return result;
        }

        private static Type[] ResolveDerivedTypes(Type baseType)
        {
            if (baseType == null || baseType.IsSealed || baseType.IsValueType || baseType.IsInterface)
                return Array.Empty<Type>();
            Assembly[] currentAssemblies = AppDomain.CurrentDomain.GetAssemblies();
            if (Volatile.Read(ref derivedCacheAssemblyCount) != currentAssemblies.Length)
            {
                lock (derivedCacheLock)
                {
                    if (derivedCacheAssemblyCount != currentAssemblies.Length)
                    {
                        var candidates = new List<Type>(2048);
                        for (int a = 0; a < currentAssemblies.Length; a++)
                        {
                            Assembly asm = currentAssemblies[a];
                            if (asm == null || asm.IsDynamic) continue;
                            string name = asm.GetName().Name;
                            if (string.IsNullOrEmpty(name)
                                || name.StartsWith("System", StringComparison.Ordinal)
                                || name.StartsWith("Microsoft", StringComparison.Ordinal)
                                || name == "netstandard" || name == "mscorlib")
                                continue;
                            Type[] types;
                            try { types = asm.GetTypes(); }
                            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                            catch { continue; }
                            if (types == null) continue;
                            for (int t = 0; t < types.Length; t++)
                            {
                                Type type = types[t];
                                if (type == null || !type.IsClass || type.IsAbstract || type.ContainsGenericParameters)
                                    continue;
                                if (typeof(Thing).IsAssignableFrom(type)
                                    || typeof(Root).IsAssignableFrom(type)
                                    || typeof(Hediff).IsAssignableFrom(type)
                                    || typeof(Ability).IsAssignableFrom(type)
                                    || typeof(GameComponent).IsAssignableFrom(type)
                                    || typeof(MapComponent).IsAssignableFrom(type)
                                    || typeof(Verb).IsAssignableFrom(type)
                                    || typeof(ThingComp).IsAssignableFrom(type))
                                {
                                    candidates.Add(type);
                                }
                            }
                        }
                        concreteCandidateTypes = candidates;
                        derivedTypesCache.Clear();
                        derivedCacheAssemblyCount = currentAssemblies.Length;
                    }
                }
            }
            return derivedTypesCache.GetOrAdd(baseType, static bt =>
            {
                List<Type> snapshot = concreteCandidateTypes;
                Assembly gameAsm = typeof(Pawn).Assembly;
                var corePriority = new List<Type>(16);
                var modPriority = new List<Type>(32);
                var others = new List<Type>(32);
                for (int i = 0; i < snapshot.Count; i++)
                {
                    Type candidate = snapshot[i];
                    if (candidate == bt || !bt.IsAssignableFrom(candidate)) continue;
                    // Strictly cap total derived MethodTables per base at MaxDerivedMethodTablesPerBase (96),
                    // prioritizing core vanilla runtime types before mod subclasses so large modpacks stay bounded.
                    bool highValue = typeof(Pawn).IsAssignableFrom(candidate) || typeof(Corpse).IsAssignableFrom(candidate)
                        || typeof(Root).IsAssignableFrom(candidate) || typeof(Hediff).IsAssignableFrom(candidate)
                        || typeof(Ability).IsAssignableFrom(candidate) || typeof(GameComponent).IsAssignableFrom(candidate)
                        || candidate == typeof(ThingWithComps);
                    if (highValue)
                    {
                        if (ReferenceEquals(candidate.Assembly, gameAsm))
                        {
                            if (corePriority.Count < MaxDerivedMethodTablesPerBase) corePriority.Add(candidate);
                        }
                        else if (modPriority.Count < MaxDerivedMethodTablesPerBase)
                        {
                            modPriority.Add(candidate);
                        }
                    }
                    else if (others.Count < MaxDerivedMethodTablesPerBase)
                    {
                        others.Add(candidate);
                    }
                }
                int cap = MaxDerivedMethodTablesPerBase;
                var result = new List<Type>(Math.Min(cap, corePriority.Count + modPriority.Count + others.Count));
                for (int i = 0; i < corePriority.Count && result.Count < cap; i++) result.Add(corePriority[i]);
                for (int i = 0; i < modPriority.Count && result.Count < cap; i++) result.Add(modPriority[i]);
                for (int i = 0; i < others.Count && result.Count < cap; i++) result.Add(others[i]);
                return result.Count == 0 ? Array.Empty<Type>() : result.ToArray();
            });
        }

        internal static void TrackVTable(MethodBase method)
        {
            if (method == null) return;
            TrackVTables(new[] { method });
        }

        internal static void TrackVTables(IReadOnlyList<MethodBase> methods)
        {
            if (methods == null || methods.Count == 0 || !HighMechanismPolicy.NativeProtection || !NativeEntryBackend.Initialized)
                return;

            var items = new List<NativeEntryBackend.BatchVTableItem>(methods.Count * 2 + 16);
            for (int i = 0; i < methods.Count; i++)
            {
                MethodBase method = methods[i];
                if (method == null) continue;
                IntPtr key = method.MethodHandle.Value;
                if (key == IntPtr.Zero) continue;
                trackedMethodsByKey[key] = method;
                Type declaring = method.DeclaringType;
                if (method.IsStatic || !method.IsVirtual || declaring == null
                    || declaring.IsInterface || declaring.IsValueType || declaring.ContainsGenericParameters)
                    continue;

                items.Add(new NativeEntryBackend.BatchVTableItem { Key = key, MethodTable = declaring.TypeHandle.Value });
                Type[] derived = ResolveDerivedTypes(declaring);
                for (int d = 0; d < derived.Length; d++)
                {
                    IntPtr mt = derived[d].TypeHandle.Value;
                    if (mt != IntPtr.Zero)
                        items.Add(new NativeEntryBackend.BatchVTableItem { Key = key, MethodTable = mt });
                }
            }
            if (items.Count == 0) return;
            NativeEntryBackend.BatchVTableItem[] array = items.ToArray();
            int added = NativeEntryBackend.TrackVTableBatch(array, array.Length);
            if (added > 0) Interlocked.Add(ref trackedVTableSlots, added);
        }

        internal static void Pump()
        {
            if (!HighMechanismPolicy.NativeProtection || !NativeEntryBackend.Initialized) return;
            NativeLoadGate.DrainBlockedLoads();
            NativeProcessGate.DrainBlockedLaunches();
            NuclearModeBoundary.DrainDeferred();
            DrainPendingNeutralizations();
            if (schedule.Due(NativeEntryBackend.ForeignModuleGeneration(), TotalRepairs, out bool refreshModules))
                AuditAndRepair(force: refreshModules);
        }

        private static void RecordAuditError(int status)
        {
            Interlocked.Increment(ref auditErrors);
            long now = DateTime.UtcNow.Ticks;
            if (now - Interlocked.Read(ref lastAuditErrorTimestamp) < WarningCooldownTicks) return;
            Interlocked.Exchange(ref lastAuditErrorTimestamp, now);
            Log.Warning("[LihuatLib.Protection] Native audit did not complete. status=" + status);
        }

        private static void RecordTotals(in NativeEntryBackend.AuditTotals totals)
        {
            Interlocked.Add(ref totalRepairs, totals.Repaired);
            Interlocked.Add(ref failedRepairs, totals.Failed);
            Interlocked.Add(ref precodeRepairs, totals.Precode);
            Interlocked.Add(ref vtableRepairs, totals.VTable);
            Interlocked.Add(ref siteRepairs, totals.Site);
            Interlocked.Add(ref relayRepairs, totals.Relay);
            Interlocked.Add(ref controlRepairs, totals.Control);
            Interlocked.Add(ref omittedReports, (long)totals.Repaired + totals.Failed - totals.Reported);
        }

        internal static int AuditAndRepair(bool force = false)
        {
            if (!HighMechanismPolicy.NativeProtection || !NativeEntryBackend.Initialized) return 0;
            if (Interlocked.CompareExchange(ref auditing, 1, 0) != 0) return 0;
            try
            {
                if (force) RefreshForeignModules();
                int status = NativeEntryBackend.AuditAndRepairEntries(reportBuffer, out var totals);
                if (status != 1)
                {
                    RecordAuditError(status);
                    return 0;
                }
                if (totals.Repaired == 0 && totals.Failed == 0) return 0;

                RecordTotals(totals);
                var distinctHijackers = new HashSet<IntPtr>();
                var methodByHijacker = new Dictionary<IntPtr, MethodBase>();
                var affectedMethods = new List<string>(8);
                uint count = Math.Min(totals.Reported, (uint)reportBuffer.Length);
                for (uint i = 0; i < count; i++)
                {
                    NativeEntryBackend.HijackReport report = reportBuffer[i];
                    if (report.HijackerAddress != IntPtr.Zero) distinctHijackers.Add(report.HijackerAddress);
                    if (trackedMethodsByKey.TryGetValue(report.Key, out MethodBase method))
                    {
                        if (report.HijackerAddress != IntPtr.Zero && !methodByHijacker.ContainsKey(report.HijackerAddress))
                            methodByHijacker[report.HijackerAddress] = method;
                        if (affectedMethods.Count < 8)
                        {
                            string name = (method.DeclaringType?.Name ?? "?") + "." + method.Name;
                            if (!affectedMethods.Contains(name)) affectedMethods.Add(name);
                        }
                    }
                }

                var ownerDescriptions = new List<string>(8);
                bool ownersTruncated = false;
                bool newlyNeutralized = false;
                foreach (IntPtr hijackerAddr in distinctHijackers)
                {
                    if (!NativeEntryBackend.ResolveCodeOwner(hijackerAddr, out NativeEntryBackend.CodeOwnerInfo owner) || owner.Kind == 0)
                    {
                        string hex = "0x" + hijackerAddr.ToString("X");
                        if (!ownerDescriptions.Contains(hex))
                        {
                            if (ownerDescriptions.Count < 8) ownerDescriptions.Add(hex);
                            else ownersTruncated = true;
                        }
                        continue;
                    }
                    string path = owner.Path ?? string.Empty;
                    string label = string.IsNullOrEmpty(path) ? "0x" + hijackerAddr.ToString("X") : Path.GetFileName(path);
                    if (!ownerDescriptions.Contains(label))
                    {
                        if (ownerDescriptions.Count < 8) ownerDescriptions.Add(label);
                        else ownersTruncated = true;
                    }

                    string nativeDllName = owner.Kind == 2 && !string.IsNullOrEmpty(path) ? Path.GetFileName(path) : null;
                    uint directToken = owner.Kind == 1 ? owner.MethodToken : 0u;
                    methodByHijacker.TryGetValue(hijackerAddr, out MethodBase attributedMethod);
                    Assembly[] offenders = ResolveOffendingAssemblies(owner);
                    for (int i = 0; i < offenders.Length; i++)
                    {
                        Assembly offender = offenders[i];
                        ScannerSuppressionRegistry.RecordViolation(offender, TamperKind.NativeEntryHijack, attributedMethod, label);
                        if (NeutralizeHijackerBridge(offender, nativeDllName, directToken) > 0)
                            newlyNeutralized = true;
                    }
                }
                if (ownersTruncated) ownerDescriptions.Add("...");

                long now = DateTime.UtcNow.Ticks;
                long prev = Interlocked.Read(ref lastWarningTimestamp);
                if (newlyNeutralized || now - prev >= WarningCooldownTicks)
                {
                    Interlocked.Exchange(ref lastWarningTimestamp, now);
                    try
                    {
                        string outcome = totals.Failed == 0 ? "repaired" : totals.Repaired == 0 ? "repair failed" : "partially repaired";
                        Log.Warning("[LihuatLib.Protection] Native entry hijack detected (" + outcome + "): count=" + totals.Repaired
                            + " failed=" + totals.Failed
                            + " reported=" + count
                            + " omitted=" + ((long)totals.Repaired + totals.Failed - count)
                            + " owners=[" + string.Join(",", ownerDescriptions) + "]"
                            + " targets=[" + string.Join(",", affectedMethods) + "]"
                            + " summary=[" + FormatSummary() + "]");
                    }
                    catch { }
                }
                return (int)totals.Repaired;
            }
            finally
            {
                Interlocked.Exchange(ref auditing, 0);
            }
        }

        private static void RefreshForeignModules()
        {
            if (!NativeEntryBackend.ReadForeignModules(foreignModuleBuffer, out uint count)) return;
            uint bounded = Math.Min(count, (uint)foreignModuleBuffer.Length);
            for (uint i = 0; i < bounded; i++)
            {
                string path = foreignModuleBuffer[i].Path;
                if (!string.IsNullOrEmpty(path)) observedForeignDlls.TryAdd(path, 0);
            }
        }

        private static Assembly[] ResolveOffendingAssemblies(NativeEntryBackend.CodeOwnerInfo owner)
        {
            string normalizedPath = NormalizePath(owner.Path);
            if (string.IsNullOrEmpty(normalizedPath)) return Array.Empty<Assembly>();

            if (owner.Kind == 1)
            {
                var matched = new List<Assembly>(2);
                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < loaded.Length; i++)
                {
                    Assembly asm = loaded[i];
                    if (asm == null || asm.IsDynamic || InfrastructureAssemblies.ContainsUnobserved(asm)) continue;
                    string loc;
                    try { loc = NormalizePath(asm.Location); }
                    catch { continue; }
                    if (string.Equals(loc, normalizedPath, StringComparison.OrdinalIgnoreCase))
                        matched.Add(asm);
                }
                return matched.Count == 0 ? Array.Empty<Assembly>() : matched.ToArray();
            }

            if (owner.Kind == 2)
            {
                var matched = new List<Assembly>(4);
                try
                {
                    List<ModContentPack> mods = LoadedModManager.RunningModsListForReading;
                    if (mods != null)
                    {
                        for (int i = 0; i < mods.Count; i++)
                        {
                            ModContentPack mod = mods[i];
                            string rootDir = NormalizePath(mod?.RootDir);
                            if (string.IsNullOrEmpty(rootDir)) continue;
                            if (!rootDir.EndsWith("\\", StringComparison.Ordinal)) rootDir += "\\";
                            if (!normalizedPath.StartsWith(rootDir, StringComparison.OrdinalIgnoreCase)) continue;
                            List<Assembly> modAssemblies = mod.assemblies?.loadedAssemblies;
                            if (modAssemblies == null) continue;
                            for (int j = 0; j < modAssemblies.Count; j++)
                            {
                                Assembly asm = modAssemblies[j];
                                if (asm != null && !asm.IsDynamic && !InfrastructureAssemblies.ContainsUnobserved(asm)
                                    && !matched.Contains(asm))
                                    matched.Add(asm);
                            }
                        }
                    }
                }
                catch { }
                if (matched.Count > 0) return matched.ToArray();

                // Fallback when LoadedModManager is not active (e.g., offline harness): match sibling assemblies under mod root.
                string modRoot = InferModRootFromNativePath(normalizedPath);
                if (!string.IsNullOrEmpty(modRoot))
                {
                    Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                    for (int i = 0; i < loaded.Length; i++)
                    {
                        Assembly asm = loaded[i];
                        if (asm == null || asm.IsDynamic || InfrastructureAssemblies.ContainsUnobserved(asm)) continue;
                        string loc;
                        try { loc = NormalizePath(asm.Location); }
                        catch { continue; }
                        if (!string.IsNullOrEmpty(loc) && loc.StartsWith(modRoot, StringComparison.OrdinalIgnoreCase))
                            matched.Add(asm);
                    }
                }
                return matched.Count == 0 ? Array.Empty<Assembly>() : matched.ToArray();
            }
            return Array.Empty<Assembly>();
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try { return Path.GetFullPath(path).Replace('/', '\\'); }
            catch { return path.Replace('/', '\\'); }
        }

        private static string InferModRootFromNativePath(string normalizedPath)
        {
            try
            {
                DirectoryInfo dir = Directory.GetParent(normalizedPath);
                if (dir != null && string.Equals(dir.Name, "Native", StringComparison.OrdinalIgnoreCase))
                    dir = dir.Parent;
                if (dir != null && dir.Parent != null) dir = dir.Parent;
                if (dir == null) return null;
                string root = dir.FullName.Replace('/', '\\');
                return root.EndsWith("\\", StringComparison.Ordinal) ? root : root + "\\";
            }
            catch { return null; }
        }

        private static void DrainPendingNeutralizations()
        {
            if (!LibraryCapabilities.OnPublicationThread || pendingNeutralizations.IsEmpty) return;
            while (pendingNeutralizations.TryDequeue(out var item))
                NeutralizeHijackerBridge(item.Offender, item.NativeDllName, item.DirectToken);
        }

        private static int NeutralizeHijackerBridge(Assembly offender, string attributedNativeDll, uint directMethodToken = 0)
        {
            if (offender == null || offender.IsDynamic || InfrastructureAssemblies.ContainsUnobserved(offender)) return 0;
            if (!LibraryCapabilities.OnPublicationThread)
            {
                pendingNeutralizations.Enqueue((offender, attributedNativeDll, directMethodToken));
                return 0;
            }

            long now = DateTime.UtcNow.Ticks;
            bool shouldRescanAssembly = true;
            if (lastAssemblyScanTicks.TryGetValue(offender, out long lastScan) && now - lastScan < RescanCooldownTicks)
                shouldRescanAssembly = false;

            var candidates = new List<MethodInfo>();
            using (ScannerSuppressionRegistry.EnterInternalRead())
            {
                // If attribution resolved a concrete ManagedJit method token, neutralize it directly even if it was
                // not matched by static bridge heuristics or was emitted later.
                if (directMethodToken != 0)
                {
                    try
                    {
                        if (offender.ManifestModule.ResolveMethod((int)directMethodToken) is MethodInfo directMethod
                            && IsGuardableBridgeCandidate(directMethod)
                            && !neutralizedMethods.ContainsKey(directMethod))
                        {
                            candidates.Add(directMethod);
                        }
                    }
                    catch { }
                }

                if (shouldRescanAssembly)
                {
                    lastAssemblyScanTicks[offender] = now;
                    List<MethodInfo> discovered = FindNativeHookBridgeMethods(offender, attributedNativeDll);
                    for (int i = 0; i < discovered.Count; i++)
                    {
                        MethodInfo m = discovered[i];
                        if (!neutralizedMethods.ContainsKey(m) && !candidates.Contains(m))
                            candidates.Add(m);
                    }
                }
            }
            if (candidates.Count == 0) return 0;

            MethodInfo denyGate = AccessTools.DeclaredMethod(typeof(NativeCounterDefense), nameof(DenyHijackerBridge));
            if (denyGate == null) return 0;

            int installed = 0;
            int failed = 0;
            var attempted = new List<MethodInfo>(candidates.Count);
            var failedSet = new HashSet<MethodBase>();
            try
            {
                using var scope = NativeIlGuards.InstallScope(isolateFailures: true, scopeFailureHandler: (m, _) =>
                {
                    failed++;
                    if (m != null) failedSet.Add(m);
                });
                for (int i = 0; i < candidates.Count; i++)
                {
                    MethodInfo target = candidates[i];
                    if (NativeIlGuards.Contains(target) || neutralizedMethods.ContainsKey(target)) continue;
                    try
                    {
                        NativeIlGuards.Guard(target, denyGate);
                        attempted.Add(target);
                        installed++;
                    }
                    catch { }
                }
                scope.Commit();
            }
            catch { installed = 0; failed = 0; attempted.Clear(); }

            for (int i = 0; i < attempted.Count; i++)
            {
                if (!failedSet.Contains(attempted[i]))
                    neutralizedMethods.TryAdd(attempted[i], 0);
            }
            int succeeded = Math.Max(0, installed - failed);
            if (succeeded > 0) Interlocked.Add(ref neutralizedBridges, succeeded);
            return succeeded;
        }

        private static bool DenyHijackerBridge() => RecordNeutralizedBridgeCall();

        private static bool RecordNeutralizedBridgeCall()
        {
            Interlocked.Increment(ref neutralizedBridgeCalls);
            return false;
        }

        /// <summary>
        /// Pure behavioral classifier that locates managed native-hook / periodic-reassert / raw-reference
        /// bridge methods inside a confirmed hijacking assembly without relying on any hardcoded mod, type,
        /// or method names.
        /// </summary>
        internal static List<MethodInfo> FindNativeHookBridgeMethods(Assembly offender, string attributedNativeDll)
        {
            var results = new List<MethodInfo>();
            if (offender == null || offender.IsDynamic) return results;

            Type[] types;
            try { types = offender.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            catch { return results; }
            if (types == null || types.Length == 0) return results;

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                | BindingFlags.Static | BindingFlags.DeclaredOnly;

            var nativePInvokes = new HashSet<MethodBase>();
            var nativeDelegateTypes = new HashSet<Type>();
            var bridgeTypes = new HashSet<Type>();
            var directHookMethods = new HashSet<MethodInfo>();
            var directRawBridgeMethods = new HashSet<MethodInfo>();
            var genericNativeBridgeDefs = new HashSet<MethodInfo>();
            var candidateIlMethods = new List<MethodInfo>();
            var genericCandidateMethods = new List<MethodInfo>();

            // Pass 1: discover non-system P/Invokes, UnmanagedFunctionPointer delegates, and IL methods.
            for (int t = 0; t < types.Length; t++)
            {
                Type type = types[t];
                if (type == null || type.ContainsGenericParameters) continue;

                if (typeof(Delegate).IsAssignableFrom(type)
                    && type.IsDefined(typeof(UnmanagedFunctionPointerAttribute), false))
                {
                    nativeDelegateTypes.Add(type);
                    if (type.DeclaringType != null) bridgeTypes.Add(type.DeclaringType);
                    continue;
                }

                MethodInfo[] methods;
                try { methods = type.GetMethods(flags); }
                catch { continue; }
                for (int m = 0; m < methods.Length; m++)
                {
                    MethodInfo method = methods[m];
                    if (method == null) continue;
                    if ((method.Attributes & MethodAttributes.PinvokeImpl) != 0)
                    {
                        if (IsRelevantNativePInvoke(method, attributedNativeDll))
                        {
                            nativePInvokes.Add(method);
                            bridgeTypes.Add(type);
                        }
                        continue;
                    }
                    if (IsGuardableBridgeCandidate(method))
                        candidateIlMethods.Add(method);
                    else if (method.IsGenericMethod && !method.IsAbstract
                        && (method.GetMethodImplementationFlags() & MethodImplAttributes.CodeTypeMask) == MethodImplAttributes.IL)
                        genericCandidateMethods.Add(method);
                }
            }

            // Pass 1b: inspect generic IL methods in non-generic types so Pass 3 can neutralize non-generic callers
            // in the same bridge type that route through generic native bridges (e.g. TryRemoveFromListNative<T>).
            for (int i = 0; i < genericCandidateMethods.Count; i++)
            {
                MethodInfo gm = genericCandidateMethods[i];
                if (InspectMethodIl(gm, nativePInvokes, nativeDelegateTypes,
                    out bool callsNative, out bool usesNativeExportOrFnPtr, out bool escapesRawRef, out _)
                    && (callsNative && (escapesRawRef || usesNativeExportOrFnPtr)))
                {
                    bridgeTypes.Add(gm.DeclaringType);
                    genericNativeBridgeDefs.Add(gm);
                }
            }

            // Pass 2: inspect IL of candidate methods for direct native hook / function-pointer invocation
            // and raw-object native reference escape. Require explicit hook/code/export signals rather than
            // flagging arbitrary primitive-argument utility helpers (e.g. brightness/math conversions).
            var callsByMethod = new Dictionary<MethodInfo, List<MethodBase>>();
            var zeroParamNativeMethods = new List<MethodInfo>();
            var confirmedBridgeTypes = new HashSet<Type>();
            foreach (MethodInfo gm in genericNativeBridgeDefs)
                if (gm.DeclaringType != null) confirmedBridgeTypes.Add(gm.DeclaringType);

            for (int i = 0; i < candidateIlMethods.Count; i++)
            {
                MethodInfo method = candidateIlMethods[i];
                if (!InspectMethodIl(method, nativePInvokes, nativeDelegateTypes,
                    out bool callsNative, out bool usesNativeExportOrFnPtr, out bool escapesRawRef, out List<MethodBase> intraAssemblyCalls))
                    continue;

                if (intraAssemblyCalls != null && intraAssemblyCalls.Count > 0)
                    callsByMethod[method] = intraAssemblyCalls;

                bool explicitHook = (usesNativeExportOrFnPtr && HasHookOrReassertParameters(method))
                    || (callsNative && HasExplicitHookTargetParameter(method));
                bool rawNativeObjectBridge = callsNative && escapesRawRef;
                if (explicitHook || rawNativeObjectBridge)
                {
                    confirmedBridgeTypes.Add(method.DeclaringType);
                    bridgeTypes.Add(method.DeclaringType);
                    if (explicitHook) directHookMethods.Add(method);
                    if (rawNativeObjectBridge) directRawBridgeMethods.Add(method);
                }
                else if (callsNative && method.GetParameters().Length == 0)
                {
                    zeroParamNativeMethods.Add(method);
                }
            }

            // Promote 0-parameter native methods (e.g. VerifyAndReassertAll, Preload, VaultClear) ONLY when
            // their declaring type is already a confirmed native-hook / raw-object bridge type.
            for (int i = 0; i < zeroParamNativeMethods.Count; i++)
            {
                MethodInfo m = zeroParamNativeMethods[i];
                if (confirmedBridgeTypes.Contains(m.DeclaringType))
                    directHookMethods.Add(m);
            }

            // Pass 3: include orchestrators calling confirmed direct hook/reassert bridges or generic native
            // bridges, without propagating from unrelated primitive-signature utility P/Invokes.
            var selected = new HashSet<MethodInfo>(directHookMethods);
            selected.UnionWith(directRawBridgeMethods);
            foreach (KeyValuePair<MethodInfo, List<MethodBase>> kv in callsByMethod)
            {
                MethodInfo caller = kv.Key;
                if (selected.Contains(caller)) continue;
                bool sameConfirmedType = confirmedBridgeTypes.Contains(caller.DeclaringType);
                bool hookParams = HasHookOrReassertParameters(caller);
                bool zeroParams = caller.GetParameters().Length == 0;
                List<MethodBase> callees = kv.Value;
                for (int c = 0; c < callees.Count; c++)
                {
                    if (callees[c] is not MethodInfo callee) continue;
                    MethodInfo calleeDef = callee.IsGenericMethod ? callee.GetGenericMethodDefinition() : callee;
                    if (sameConfirmedType && genericNativeBridgeDefs.Contains(calleeDef))
                    {
                        selected.Add(caller);
                        break;
                    }
                    if (!directHookMethods.Contains(callee)) continue;
                    if (zeroParams || (sameConfirmedType && hookParams))
                    {
                        selected.Add(caller);
                        break;
                    }
                }
            }

            foreach (MethodInfo method in selected) results.Add(method);
            return results;
        }

        private static bool IsRelevantNativePInvoke(MethodInfo method, string attributedNativeDll)
        {
            try
            {
                DllImportAttribute import = method.GetCustomAttribute<DllImportAttribute>();
                if (import == null || string.IsNullOrEmpty(import.Value)) return false;
                string dllName = Path.GetFileName(import.Value);
                if (systemNativeDlls.Contains(dllName)) return false;
                if (!string.IsNullOrEmpty(attributedNativeDll))
                {
                    string attributedNoExt = Path.GetFileNameWithoutExtension(attributedNativeDll);
                    string dllNoExt = Path.GetFileNameWithoutExtension(dllName);
                    if (!string.Equals(dllName, attributedNativeDll, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(dllNoExt, attributedNoExt, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            }
            catch { return false; }
        }

        private static bool IsGuardableBridgeCandidate(MethodInfo method)
        {
            if (method.IsAbstract || method.IsGenericMethod || method.ContainsGenericParameters
                || method.DeclaringType == null || method.DeclaringType.ContainsGenericParameters
                || method.IsSpecialName)
                return false;
            if ((method.GetMethodImplementationFlags() & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL)
                return false;
            if (string.Equals(method.Name, "ExposeData", StringComparison.Ordinal))
                return false;
            Type ret = method.ReturnType;
            return ret == typeof(void) || ret == typeof(bool) || ret == typeof(int)
                || ret == typeof(uint) || ret == typeof(long) || ret == typeof(ulong)
                || ret == typeof(IntPtr);
        }

        private static bool HasExplicitHookTargetParameter(MethodInfo method)
        {
            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length == 0) return false;
            bool hasTargetSignal = false;
            for (int i = 0; i < parameters.Length; i++)
            {
                Type p = parameters[i].ParameterType;
                if (p.IsByRef) p = p.GetElementType();
                if (p == null) return false;
                if (p == typeof(MethodBase) || p == typeof(MethodInfo) || p == typeof(ConstructorInfo)
                    || p == typeof(RuntimeMethodHandle) || p == typeof(IntPtr) || p == typeof(UIntPtr)
                    || p == typeof(Type) || p.IsPointer || typeof(Delegate).IsAssignableFrom(p))
                {
                    hasTargetSignal = true;
                    continue;
                }
                if (p == typeof(string) || p == typeof(bool)
                    || p == typeof(int) || p == typeof(uint) || p == typeof(long) || p == typeof(ulong))
                    continue;
                return false;
            }
            return hasTargetSignal;
        }

        private static bool HasHookOrReassertParameters(MethodInfo method)
        {
            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length == 0) return true;
            for (int i = 0; i < parameters.Length; i++)
            {
                Type p = parameters[i].ParameterType;
                if (p.IsByRef) p = p.GetElementType();
                if (p == null) return false;
                if (p == typeof(MethodBase) || p == typeof(MethodInfo) || p == typeof(ConstructorInfo)
                    || p == typeof(RuntimeMethodHandle) || p == typeof(IntPtr) || p == typeof(UIntPtr)
                    || p == typeof(Type) || p == typeof(string) || p == typeof(bool)
                    || p == typeof(int) || p == typeof(uint) || p == typeof(long) || p == typeof(ulong)
                    || p.IsPointer)
                    continue;
                if (typeof(Delegate).IsAssignableFrom(p)) continue;
                return false;
            }
            return true;
        }

        private static bool InspectMethodIl(
            MethodInfo method,
            HashSet<MethodBase> nativePInvokes,
            HashSet<Type> nativeDelegateTypes,
            out bool callsNative,
            out bool usesNativeExportOrFnPtr,
            out bool escapesRawRef,
            out List<MethodBase> intraAssemblyCalls)
        {
            callsNative = false;
            usesNativeExportOrFnPtr = false;
            escapesRawRef = false;
            intraAssemblyCalls = null;

            byte[] il;
            try { il = method.GetMethodBody()?.GetILAsByteArray(); }
            catch { return false; }
            if (il == null || il.Length == 0) return false;

            Module module = method.Module;
            Assembly offenderAssembly = module.Assembly;
            Type[] genericTypeArgs = method.DeclaringType?.IsGenericType == true ? method.DeclaringType.GetGenericArguments() : null;
            Type[] genericMethodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
            int offset = 0;
            while (offset < il.Length)
            {
                byte b = il[offset++];
                OpCode op;
                if (b == 0xFE)
                {
                    if (offset >= il.Length) break;
                    op = twoByteOpCodes[il[offset++]];
                }
                else
                {
                    op = singleByteOpCodes[b];
                }
                if (op.Size == 0) break;

                if (op == OpCodes.Calli)
                {
                    callsNative = true;
                }

                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                        offset += 1;
                        break;
                    case OperandType.InlineVar:
                        offset += 2;
                        break;
                    case OperandType.InlineType:
                        if (offset + 4 > il.Length) return callsNative || usesNativeExportOrFnPtr || escapesRawRef || intraAssemblyCalls != null;
                        int typeToken = BitConverter.ToInt32(il, offset);
                        offset += 4;
                        if (op == OpCodes.Mkrefany)
                        {
                            Type refType;
                            try { refType = module.ResolveType(typeToken, genericTypeArgs, genericMethodArgs); }
                            catch { refType = null; }
                            if (refType == null || MayEscapeReferenceType(refType))
                                escapesRawRef = true;
                        }
                        break;
                    case OperandType.InlineI:
                    case OperandType.ShortInlineR:
                    case OperandType.InlineBrTarget:
                    case OperandType.InlineString:
                    case OperandType.InlineSig:
                    case OperandType.InlineField:
                    case OperandType.InlineTok:
                        offset += 4;
                        break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        offset += 8;
                        break;
                    case OperandType.InlineSwitch:
                        if (offset + 4 > il.Length) return callsNative || usesNativeExportOrFnPtr || escapesRawRef || intraAssemblyCalls != null;
                        int count = BitConverter.ToInt32(il, offset);
                        offset += 4;
                        if (count < 0 || count > (il.Length - offset) / 4) return callsNative || usesNativeExportOrFnPtr || escapesRawRef || intraAssemblyCalls != null;
                        offset += count * 4;
                        break;
                    case OperandType.InlineMethod:
                        if (offset + 4 > il.Length) return callsNative || usesNativeExportOrFnPtr || escapesRawRef || intraAssemblyCalls != null;
                        int token = BitConverter.ToInt32(il, offset);
                        offset += 4;
                        if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Ldftn)
                        {
                            MethodBase target;
                            try { target = module.ResolveMethod(token, genericTypeArgs, genericMethodArgs); }
                            catch { target = null; }
                            if (target == null) break;
                            if (nativePInvokes.Contains(target))
                            {
                                callsNative = true;
                            }
                            else if (target.DeclaringType != null && nativeDelegateTypes.Contains(target.DeclaringType)
                                && string.Equals(target.Name, "Invoke", StringComparison.Ordinal))
                            {
                                callsNative = true;
                            }
                            else if (IsRawReferenceEscapeApi(target))
                            {
                                escapesRawRef = true;
                            }
                            else if (IsNativeExportOrFunctionPointerApi(target))
                            {
                                usesNativeExportOrFnPtr = true;
                            }
                            else if (ReferenceEquals(target.Module.Assembly, offenderAssembly))
                            {
                                intraAssemblyCalls ??= new List<MethodBase>(4);
                                intraAssemblyCalls.Add(target);
                            }
                        }
                        break;
                    default:
                        return callsNative || usesNativeExportOrFnPtr || escapesRawRef || intraAssemblyCalls != null;
                }
            }
            return callsNative || usesNativeExportOrFnPtr || escapesRawRef || intraAssemblyCalls != null;
        }

        private static bool MayEscapeReferenceType(Type type)
            => type != null && (type.IsGenericParameter || ObjectAddressCalls.MayContainReferences(type));

        private static bool IsRawReferenceEscapeApi(MethodBase target)
        {
            Type declaring = target.DeclaringType;
            if (declaring == typeof(GCHandle)
                && (target.Name == nameof(GCHandle.ToIntPtr) || target.Name == nameof(GCHandle.Alloc)
                    || target.Name == nameof(GCHandle.AddrOfPinnedObject)))
                return true;
            if (declaring == typeof(TypedReference) && target.Name == nameof(TypedReference.MakeTypedReference))
                return true;
            if (declaring == typeof(Unsafe))
            {
                if (target.Name == nameof(Unsafe.BitCast))
                {
                    if (!target.IsGenericMethod) return false;
                    Type[] args = target.GetGenericArguments();
                    return args.Length == 2 && (MayEscapeReferenceType(args[0]) || MayEscapeReferenceType(args[1]));
                }
                if (target.Name == nameof(Unsafe.AsPointer))
                {
                    if (!target.IsGenericMethod) return false;
                    Type[] args = target.GetGenericArguments();
                    return args.Length == 1 && MayEscapeReferenceType(args[0]);
                }
            }
            return false;
        }

        private static bool IsNativeExportOrFunctionPointerApi(MethodBase target)
        {
            Type declaring = target.DeclaringType;
            if (declaring == typeof(RuntimeMethodHandle) && target.Name == nameof(RuntimeMethodHandle.GetFunctionPointer))
                return true;
            if (declaring == typeof(NativeLibrary)
                && (target.Name == nameof(NativeLibrary.GetExport) || target.Name == nameof(NativeLibrary.TryGetExport)
                    || target.Name == nameof(NativeLibrary.Load) || target.Name == nameof(NativeLibrary.TryLoad)))
                return true;
            if (declaring == typeof(Marshal) && target.Name == nameof(Marshal.GetDelegateForFunctionPointer))
                return true;
            return false;
        }
    }
}
