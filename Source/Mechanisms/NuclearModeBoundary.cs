using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using LihuatLib.Configuration;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    /// <summary>
    /// Helper for generating zero-local default return values for arbitrary struct / generic value types
    /// in Allreturn method body replacements.
    /// </summary>
    public static class NuclearAllReturnDefault<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Value() => default;
    }

    /// <summary>
    /// Extreme military sub-mode ("Nuclear Mode"): activates on startup ONLY when MilitaryMode + NuclearMode
    /// are enabled AND total active mods &lt;= 16. Whitelists vanilla Core, official DLCs, Harmony, lihuat_lib,
    /// consumer mods declaring lihuat.lib dependency, and user-selected whitelist entries; forces full IL
    /// Allreturn neutralization on all non-whitelisted mod assemblies and blocks their native DLLs at LdrLoadDll.
    /// </summary>
    internal static class NuclearModeBoundary
    {
        private static readonly object sync = new();
        private static readonly ConcurrentDictionary<Assembly, byte> neutralizedAssemblies = new();
        private static readonly ConcurrentQueue<Assembly> deferredAssemblies = new();
        private static readonly ConstructorInfo modBaseCtor = typeof(Mod).GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(ModContentPack) }, null);
        private static readonly ConstructorInfo gameCompBaseCtor = typeof(GameComponent).GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(Game) }, null);
        private static readonly ConstructorInfo mapCompBaseCtor = typeof(MapComponent).GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(Map) }, null);
        private static readonly ConstructorInfo worldCompBaseCtor = typeof(RimWorld.Planet.WorldComponent).GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(RimWorld.Planet.World) }, null);
        private static readonly FieldInfo emptyStringField = typeof(string).GetField(nameof(string.Empty), BindingFlags.Public | BindingFlags.Static);
        private static readonly MethodInfo arrayEmptyDef = typeof(Array).GetMethod(nameof(Array.Empty), BindingFlags.Public | BindingFlags.Static);
        private static readonly MethodInfo getTypeFromHandleMethod = typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle), BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(RuntimeTypeHandle) }, null);

        private static volatile bool active;
        private static volatile bool watcherInstalled;
        private static volatile bool skippedLogged;
        private static MechanismSettings activeSettings;
        private static string[] whitelistedRoots = Array.Empty<string>();
        private static HashSet<Assembly> whitelistedModAssemblies = new();
        private static int neutralizedAssemblyCount;
        private static int neutralizedMethodCount;
        private static int neutralizedCtorCount;
        private static int harmonyPurgedCount;
        private static int ilStreamRevertedCount;
        private static int nativeModulesPatchedCount;
        private static int nativeExportsPatchedCount;
        private static int nativePrecodesPatchedCount;
        private static int failedMethodCount;

        internal const string NuclearSaveSuffix = "_Nuclear";
        internal static bool Active => active;
        internal static bool IsNeutralized(Assembly assembly) => assembly != null && neutralizedAssemblies.ContainsKey(assembly);
        internal static int NeutralizedAssemblies => Volatile.Read(ref neutralizedAssemblyCount);
        internal static int NeutralizedMethods => Volatile.Read(ref neutralizedMethodCount);
        internal static int HarmonyPurged => Volatile.Read(ref harmonyPurgedCount);
        internal static int IlStreamsReverted => Volatile.Read(ref ilStreamRevertedCount);
        internal static int NativeModulesPatched => Volatile.Read(ref nativeModulesPatchedCount);
        internal static int NativeExportsPatched => Volatile.Read(ref nativeExportsPatchedCount);
        internal static int NativePrecodesPatched => Volatile.Read(ref nativePrecodesPatchedCount);

        internal static bool TryProtectSaveFileName(string fileName, out string protectedName)
        {
            protectedName = fileName;
            if (!active || NeutralizedAssemblies <= 0 || string.IsNullOrWhiteSpace(fileName)) return false;
            string trimmed = fileName.Trim();
            if (trimmed.EndsWith(NuclearSaveSuffix, StringComparison.OrdinalIgnoreCase)) return false;
            protectedName = trimmed + NuclearSaveSuffix;
            return true;
        }

        internal static void NotifyGameLoaded()
        {
            if (!active || NeutralizedAssemblies <= 0) return;
            try
            {
                Log.Warning("[LihuatLib.Nuclear] Nuclear mode is active (" + NeutralizedAssemblies
                    + " non-whitelisted assemblies neutralized); saves will use the " + NuclearSaveSuffix + " suffix.");
                if (Current.ProgramState == ProgramState.Playing && UnityData.IsInMainThread)
                {
                    Messages.Message(
                        "Lihuat_NuclearActiveSaveNotice".Translate(NeutralizedAssemblies),
                        RimWorld.MessageTypeDefOf.CautionInput,
                        historical: false);
                }
            }
            catch { }
        }

        internal static string FormatSummary()
        {
            if (LibraryMod.NuclearModeSkippedByModLimit)
                return "skipped(mods=" + LibraryMod.StartupActiveModCount + ">" + LibraryMod.NuclearModeMaxModCount + ")";
            if (!active) return "off";
            return "ACTIVE(mods=" + LibraryMod.StartupActiveModCount
                + ",allreturnAsm=" + NeutralizedAssemblies
                + ",allreturnMethods=" + NeutralizedMethods
                + ",ctors=" + Volatile.Read(ref neutralizedCtorCount)
                + ",harmonyPurged=" + HarmonyPurged
                + ",ilReverted=" + IlStreamsReverted
                + ",nativeMods=" + NativeModulesPatched
                + ",nativeExports=" + NativeExportsPatched
                + ",nativePrecodes=" + NativePrecodesPatched
                + ",failed=" + Volatile.Read(ref failedMethodCount) + ")";
        }

        internal static bool IsBuiltinWhitelistedMod(ModContentPack mod)
        {
            if (mod == null) return false;
            if (mod.IsOfficialMod) return true;
            string pkg = MechanismSettings.NormalizePackageId(mod.PackageIdPlayerFacing ?? mod.PackageId);
            if (pkg == "ludeon.rimworld" || pkg.StartsWith("ludeon.rimworld.", StringComparison.Ordinal)) return true;
            if (pkg == "brrainz.harmony") return true;
            if (pkg == "lihuat.lib") return true;
            if (ConsumerModDeclaration.UsesLibrary(mod)) return true;
            List<Assembly> loaded = mod.assemblies?.loadedAssemblies;
            if (loaded != null)
            {
                for (int i = 0; i < loaded.Count; i++)
                {
                    if (InfrastructureAssemblies.ContainsUnobserved(loaded[i])) return true;
                }
            }
            return false;
        }

        internal static bool IsWhitelistedMod(ModContentPack mod, MechanismSettings settings = null)
        {
            if (mod == null) return false;
            if (IsBuiltinWhitelistedMod(mod)) return true;
            MechanismSettings cfg = settings ?? activeSettings ?? LibraryMod.Mechanics;
            if (cfg == null) return false;
            return cfg.IsNuclearWhitelistedPackage(mod.PackageIdPlayerFacing)
                || cfg.IsNuclearWhitelistedPackage(mod.PackageId);
        }

        internal static void InitializeAndSweep(IEnumerable<ModContentPack> mods, MechanismSettings settings)
        {
            if (settings == null || !settings.MilitaryMode) return;
            if (LibraryMod.NuclearModeSkippedByModLimit)
            {
                if (!skippedLogged)
                {
                    skippedLogged = true;
                    try
                    {
                        Log.Warning("[LihuatLib.Nuclear] Nuclear mode configured but NOT activated: active mods="
                            + LibraryMod.StartupActiveModCount + " exceeds limit " + LibraryMod.NuclearModeMaxModCount + ".");
                    }
                    catch { }
                }
                return;
            }
            if (!LibraryMod.NuclearModeActive) return;

            lock (sync)
            {
                activeSettings = settings;
                RebuildWhitelistIndex(mods, settings);
                active = true;
                if (!watcherInstalled)
                {
                    watcherInstalled = true;
                    AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
                }
            }

            SweepLoadedAssemblies();
        }

        private static void RebuildWhitelistIndex(IEnumerable<ModContentPack> mods, MechanismSettings settings)
        {
            var roots = new List<string>();
            var asmSet = new HashSet<Assembly>();
            if (mods != null)
            {
                foreach (ModContentPack mod in mods)
                {
                    if (mod == null || !IsWhitelistedMod(mod, settings)) continue;
                    if (!string.IsNullOrEmpty(mod.RootDir))
                    {
                        try
                        {
                            string root = Path.GetFullPath(mod.RootDir).TrimEnd('\\', '/') + "\\";
                            roots.Add(root);
                        }
                        catch { }
                    }
                    List<Assembly> loaded = mod.assemblies?.loadedAssemblies;
                    if (loaded != null)
                    {
                        for (int i = 0; i < loaded.Count; i++)
                            if (loaded[i] != null) asmSet.Add(loaded[i]);
                    }
                }
            }
            Volatile.Write(ref whitelistedRoots, roots.ToArray());
            Volatile.Write(ref whitelistedModAssemblies, asmSet);
        }

        private static void OnAssemblyLoaded(object sender, AssemblyLoadEventArgs args)
        {
            if (!active) return;
            Assembly asm = args?.LoadedAssembly;
            if (asm == null || IsWhitelistedAssembly(asm) || neutralizedAssemblies.ContainsKey(asm)) return;
            if (LibraryCapabilities.OnPublicationThread)
                NeutralizeAssembly(asm);
            else
                deferredAssemblies.Enqueue(asm);
        }

        internal static void DrainDeferred()
        {
            if (!active || !LibraryCapabilities.OnPublicationThread) return;
            bool any = false;
            while (deferredAssemblies.TryDequeue(out Assembly asm))
            {
                NeutralizeAssembly(asm);
                any = true;
            }
            if (any) SweepNativeAndForeignHooks();
        }

        internal static void SweepLoadedAssemblies()
        {
            if (!active || !LibraryCapabilities.OnPublicationThread) return;
            DrainDeferred();
            Assembly[] all = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < all.Length; i++)
            {
                Assembly asm = all[i];
                if (asm == null || IsWhitelistedAssembly(asm) || neutralizedAssemblies.ContainsKey(asm)) continue;
                NeutralizeAssembly(asm);
            }
            SweepNativeAndForeignHooks();
        }

        internal static void SweepNativeAndForeignHooks()
        {
            if (!active || !LibraryCapabilities.OnPublicationThread) return;

            int purgedHarmony = 0;
            try { purgedHarmony = NuclearHarmonyIlReclaim.PurgeNonWhitelistedHarmonyPatches(); }
            catch { }
            if (purgedHarmony > 0) Interlocked.Add(ref harmonyPurgedCount, purgedHarmony);

            int revertedIl = 0;
            try { revertedIl = NuclearHarmonyIlReclaim.RevertForeignIlStreamMutations(); }
            catch { }
            if (revertedIl > 0) Interlocked.Add(ref ilStreamRevertedCount, revertedIl);

            uint patchedMods = 0, patchedExports = 0;
            string patchedNativeNames = string.Empty;
            try
            {
                if (NativeLoadGate.NuclearAllReturnLoadedNativeModules(out patchedMods, out patchedExports, out patchedNativeNames))
                {
                    if (patchedMods > 0) Interlocked.Add(ref nativeModulesPatchedCount, (int)patchedMods);
                    if (patchedExports > 0) Interlocked.Add(ref nativeExportsPatchedCount, (int)patchedExports);
                }
            }
            catch { }

            if (purgedHarmony > 0 || revertedIl > 0 || patchedExports > 0)
            {
                try
                {
                    Log.Warning("[LihuatLib.Nuclear] 3-layer reclaim complete: harmonyPurged=" + purgedHarmony
                        + " ilStreamReverted=" + revertedIl
                        + " nativeModulesPatched=" + patchedMods
                        + " nativeExportsAllreturned=" + patchedExports
                        + (string.IsNullOrEmpty(patchedNativeNames) ? string.Empty : " nativeModules=[" + patchedNativeNames + "]"));
                }
                catch { }
                try { NativeCounterDefense.AuditAndRepair(force: true); }
                catch { }
            }
        }

        internal static bool IsWhitelistedAssembly(Assembly assembly)
        {
            if (assembly == null) return true;
            if (assembly == typeof(Pawn).Assembly || assembly == typeof(NuclearModeBoundary).Assembly) return true;
            if (InfrastructureAssemblies.ContainsUnobserved(assembly) || ConsumerAssemblies.ContainsUnobserved(assembly))
                return true;
            if (LifePlatformAssemblies.Contains(assembly)) return true;

            string name = assembly.GetName().Name ?? string.Empty;
            if (name.StartsWith("System.", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.", StringComparison.Ordinal)
                || name.StartsWith("Unity", StringComparison.Ordinal)
                || name.StartsWith("Waylith", StringComparison.Ordinal)
                || name.StartsWith("Brutal.", StringComparison.Ordinal)
                || name.StartsWith("Silk.", StringComparison.Ordinal)
                || name.StartsWith("MonoMod", StringComparison.Ordinal)
                || name.StartsWith("HarmonySharedState", StringComparison.Ordinal)
                || name.StartsWith("DMDASM", StringComparison.Ordinal)
                || name.Equals("mscorlib", StringComparison.Ordinal)
                || name.Equals("netstandard", StringComparison.Ordinal)
                || name.Equals("0Harmony", StringComparison.OrdinalIgnoreCase)
                || name.Equals("HarmonyMod", StringComparison.OrdinalIgnoreCase)
                || name.Equals("HarmonyMod.RuntimeIL", StringComparison.OrdinalIgnoreCase)
                || name.Equals("0LihuatLoading", StringComparison.OrdinalIgnoreCase)
                || name.Equals("LihuatPublications", StringComparison.Ordinal)
                || name.Equals("Assembly-CSharp", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Assembly-CSharp-firstpass", StringComparison.OrdinalIgnoreCase)
                || name.Equals("RimWorld", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Anonymously Hosted DynamicMethods Assembly", StringComparison.Ordinal))
            {
                return true;
            }

            HashSet<Assembly> explicitSet = Volatile.Read(ref whitelistedModAssemblies);
            if (explicitSet.Contains(assembly)) return true;

            if (!assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
            {
                string fullLoc;
                try { fullLoc = Path.GetFullPath(assembly.Location); }
                catch { fullLoc = null; }
                if (!string.IsNullOrEmpty(fullLoc))
                {
                    string[] roots = Volatile.Read(ref whitelistedRoots);
                    for (int i = 0; i < roots.Length; i++)
                    {
                        if (fullLoc.StartsWith(roots[i], StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                    // Also allow engine/runtime assemblies located directly in RimWorld's base directory (excluding <gameDir>\Mods\).
                    string baseDir = AppContext.BaseDirectory;
                    if (!string.IsNullOrEmpty(baseDir))
                    {
                        string normBase = baseDir.TrimEnd('\\', '/') + "\\";
                        if (fullLoc.StartsWith(normBase, StringComparison.OrdinalIgnoreCase))
                        {
                            string rel = fullLoc.Substring(normBase.Length);
                            if (!rel.StartsWith("Mods\\", StringComparison.OrdinalIgnoreCase)
                                && rel.IndexOf("\\Mods\\", StringComparison.OrdinalIgnoreCase) < 0)
                                return true;
                        }
                    }
                }
            }

            return false;
        }

        private static void NeutralizeAssembly(Assembly assembly)
        {
            if (assembly == null || IsWhitelistedAssembly(assembly)) return;
            if (!neutralizedAssemblies.TryAdd(assembly, 0)) return;
            if (!RuntimeMethodBodies.Supported) return;

            ScannerSuppressionRegistry.RecordViolation(assembly, TamperKind.NativeEntryHijack, detail: "NuclearModeAllReturn");

            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            catch { return; }
            if (types == null || types.Length == 0) return;

            var handles = new List<RuntimeMethodHandle>(256);
            var methods = new List<MethodBase>(256);
            var blobs = new List<byte[]>(256);
            var nativePrecodes = new List<IntPtr>(32);
            int ctorQueued = 0;

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic
                | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

            using (ScannerSuppressionRegistry.EnterInternalRead())
            {
                for (int t = 0; t < types.Length; t++)
                {
                    Type type = types[t];
                    if (type == null || typeof(Delegate).IsAssignableFrom(type)) continue;

                    // 1. Static constructor (.cctor) -> 1-byte ret (prevents all [StaticConstructorOnStartup] & static init).
                    try
                    {
                        ConstructorInfo cctor = type.TypeInitializer;
                        if (cctor != null && CanReplaceMethodBody(cctor))
                        {
                            byte[] blob = MethodBodyBlob.Create(new byte[] { 0x2A }, 1);
                            handles.Add(cctor.MethodHandle);
                            methods.Add(cctor);
                            blobs.Add(blob);
                        }
                    }
                    catch { }

                    // 2. Instance constructors (.ctor) across Mod, GameComponent, MapComponent, WorldComponent, structs,
                    //    and all normal classes -> chain only to safe base .ctor and return (zero attacker ctor IL).
                    if (!typeof(Attribute).IsAssignableFrom(type))
                    {
                        try
                        {
                            ConstructorInfo[] ctors = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                            for (int c = 0; c < ctors.Length; c++)
                            {
                                ConstructorInfo ctor = ctors[c];
                                if (ctor == null || !CanReplaceMethodBody(ctor)) continue;
                                byte[] blob = BuildSafeCtorAllReturnBlob(type, ctor);
                                if (blob == null) continue;
                                handles.Add(ctor.MethodHandle);
                                methods.Add(ctor);
                                blobs.Add(blob);
                                ctorQueued++;
                            }
                        }
                        catch { }
                    }

                    // 3. Every declared non-abstract IL method -> full IL Allreturn; every [DllImport] P/Invoke or
                    //    non-IL-replaceable ABI-safe method -> Native precode Allreturn (xorps xmm0,xmm0; xor eax,eax; ret).
                    MethodInfo[] declared;
                    try { declared = type.GetMethods(flags); }
                    catch { continue; }
                    for (int m = 0; m < declared.Length; m++)
                    {
                        MethodInfo method = declared[m];
                        if (method == null || method.IsAbstract) continue;

                        if ((method.Attributes & MethodAttributes.PinvokeImpl) != 0)
                        {
                            TryQueueNativePrecode(type, method, nativePrecodes);
                            continue;
                        }

                        if (!CanReplaceMethodBody(method))
                        {
                            TryQueueNativePrecode(type, method, nativePrecodes);
                            continue;
                        }

                        if (method.ReturnType.IsByRef) continue;
                        try
                        {
                            byte[] blob = BuildAllReturnBlob(method);
                            if (blob == null)
                            {
                                TryQueueNativePrecode(type, method, nativePrecodes);
                                continue;
                            }
                            handles.Add(method.MethodHandle);
                            methods.Add(method);
                            blobs.Add(blob);
                        }
                        catch
                        {
                            Interlocked.Increment(ref failedMethodCount);
                            TryQueueNativePrecode(type, method, nativePrecodes);
                        }
                    }
                }
            }

            if (handles.Count == 0 && nativePrecodes.Count == 0) return;

            int succeeded = handles.Count > 0 ? ApplyBatchAllReturn(handles, methods, blobs) : 0;
            uint nativePatched = nativePrecodes.Count > 0
                ? NativeLoadGate.NuclearAllReturnPrecodeEntries(nativePrecodes.ToArray())
                : 0u;
            Interlocked.Increment(ref neutralizedAssemblyCount);
            Interlocked.Add(ref neutralizedMethodCount, succeeded);
            if (ctorQueued > 0) Interlocked.Add(ref neutralizedCtorCount, ctorQueued);
            if (nativePatched > 0) Interlocked.Add(ref nativePrecodesPatchedCount, (int)nativePatched);
            try
            {
                Log.Warning("[LihuatLib.Nuclear] Allreturn applied to non-whitelisted assembly "
                    + (assembly.GetName().Name ?? "<dynamic>")
                    + ": ilMethods=" + succeeded + "/" + handles.Count
                    + " ctors=" + ctorQueued
                    + " nativePrecodes=" + nativePatched + "/" + nativePrecodes.Count);
            }
            catch { }
        }

        private static void TryQueueNativePrecode(Type declaringType, MethodInfo method, List<IntPtr> nativePrecodes)
        {
            if (declaringType.ContainsGenericParameters || method.ContainsGenericParameters) return;
            if (!IsNativeAllReturnSafeReturn(method.ReturnType)) return;
            try
            {
                IntPtr ptr = method.MethodHandle.GetFunctionPointer();
                if (ptr != IntPtr.Zero) nativePrecodes.Add(ptr);
            }
            catch { }
        }

        private static bool IsNativeAllReturnSafeReturn(Type ret)
        {
            if (ret == null || ret.IsByRef || ret.IsByRefLike || ret.IsGenericParameter) return false;
            if (ret == typeof(void)) return true;
            if (!ret.IsValueType) return true;
            if (ret.IsPointer || ret == typeof(IntPtr) || ret == typeof(UIntPtr)) return true;
            Type effective = ret.IsEnum ? Enum.GetUnderlyingType(ret) : ret;
            return effective == typeof(bool) || effective == typeof(sbyte) || effective == typeof(byte)
                || effective == typeof(short) || effective == typeof(ushort) || effective == typeof(char)
                || effective == typeof(int) || effective == typeof(uint)
                || effective == typeof(long) || effective == typeof(ulong)
                || effective == typeof(float) || effective == typeof(double);
        }

        private static byte[] BuildSafeCtorAllReturnBlob(Type type, ConstructorInfo ctor)
        {
            if (type.IsValueType)
            {
                using var vms = new MemoryStream(24);
                using var vw = new BinaryWriter(vms);
                if (!type.ContainsGenericParameters)
                {
                    int selfTok = RuntimeMethodBodies.Token(ctor, type);
                    vw.Write((byte)0x02); // ldarg.0
                    vw.Write((byte)0xFE); vw.Write((byte)0x15); vw.Write(selfTok); // initobj T
                }
                if (!EmitInitOutParameters(vw, ctor)) return null;
                vw.Write((byte)0x2A); // ret
                return MethodBodyBlob.Create(vms.ToArray(), 2);
            }

            Type baseType = type.BaseType;
            if (baseType == null || baseType.ContainsGenericParameters) return null;

            ParameterInfo[] ps = ctor.GetParameters();
            ConstructorInfo baseCtor = null;
            bool passArg1 = false;

            if (baseType == typeof(Mod) && modBaseCtor != null && ps.Length >= 1 && ps[0].ParameterType == typeof(ModContentPack))
            {
                baseCtor = modBaseCtor;
                passArg1 = true;
            }
            else if (baseType == typeof(GameComponent) && gameCompBaseCtor != null && ps.Length >= 1 && ps[0].ParameterType == typeof(Game))
            {
                baseCtor = gameCompBaseCtor;
                passArg1 = true;
            }
            else if (baseType == typeof(MapComponent) && mapCompBaseCtor != null && ps.Length >= 1 && ps[0].ParameterType == typeof(Map))
            {
                baseCtor = mapCompBaseCtor;
                passArg1 = true;
            }
            else if (baseType == typeof(RimWorld.Planet.WorldComponent) && worldCompBaseCtor != null && ps.Length >= 1 && ps[0].ParameterType == typeof(RimWorld.Planet.World))
            {
                baseCtor = worldCompBaseCtor;
                passArg1 = true;
            }
            else
            {
                ConstructorInfo paramless = baseType.GetConstructor(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (paramless != null && (paramless.IsPublic || paramless.IsFamily || paramless.IsFamilyOrAssembly))
                {
                    baseCtor = paramless;
                }
                else if (ps.Length >= 1 && !ps[0].ParameterType.IsByRef)
                {
                    ConstructorInfo oneArg = baseType.GetConstructor(
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { ps[0].ParameterType }, null);
                    if (oneArg != null && (oneArg.IsPublic || oneArg.IsFamily || oneArg.IsFamilyOrAssembly))
                    {
                        baseCtor = oneArg;
                        passArg1 = true;
                    }
                }
            }

            if (baseCtor == null) return null;

            FieldInfo compClassField = null;
            Type extractedCompType = null;
            if (getTypeFromHandleMethod != null && !type.ContainsGenericParameters && !ctor.ContainsGenericParameters)
            {
                FieldInfo candidate = type.GetField("compClass", BindingFlags.Public | BindingFlags.Instance);
                if (candidate != null && candidate.FieldType == typeof(Type)
                    && candidate.DeclaringType?.Assembly == typeof(Pawn).Assembly)
                {
                    FieldInfo declaredField = candidate.DeclaringType.GetField("compClass",
                        BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly) ?? candidate;
                    extractedCompType = TryExtractCompClassType(ctor, declaredField);
                    if (extractedCompType != null) compClassField = declaredField;
                }
            }

            int token = RuntimeMethodBodies.Token(ctor, baseCtor);
            using var ms = new MemoryStream(48);
            using var w = new BinaryWriter(ms);
            w.Write((byte)0x02); // ldarg.0
            if (passArg1) w.Write((byte)0x03); // ldarg.1
            w.Write((byte)0x28); // call
            w.Write(token);
            if (compClassField != null && extractedCompType != null)
            {
                w.Write((byte)0x02); // ldarg.0
                w.Write((byte)0xD0); w.Write(RuntimeMethodBodies.Token(ctor, extractedCompType)); // ldtoken compType
                w.Write((byte)0x28); w.Write(RuntimeMethodBodies.Token(ctor, getTypeFromHandleMethod)); // call Type.GetTypeFromHandle
                w.Write((byte)0x7D); w.Write(RuntimeMethodBodies.Token(ctor, compClassField)); // stfld compClass
            }
            if (!EmitInitOutParameters(w, ctor)) return null;
            w.Write((byte)0x2A); // ret
            return MethodBodyBlob.Create(ms.ToArray(), 3);
        }

        private static Type TryExtractCompClassType(ConstructorInfo ctor, FieldInfo compClassField)
        {
            byte[] il;
            try { il = ctor.GetMethodBody()?.GetILAsByteArray(); }
            catch { return null; }
            if (il == null || il.Length < 15) return null;

            sbyte[] single = LifeIlReader.SingleOperandSizes;
            sbyte[] ext = LifeIlReader.ExtendedOperandSizes;
            Module mod = ctor.Module;
            int lastLdToken = 0;
            bool afterGetTypeFromHandle = false;
            int pos = 0;
            while (pos < il.Length)
            {
                byte op = il[pos++];
                if (op == 0xFE)
                {
                    if (pos >= il.Length) break;
                    sbyte size = ext[il[pos++]];
                    if (size < 0 || pos + size > il.Length) break;
                    pos += size;
                    lastLdToken = 0;
                    afterGetTypeFromHandle = false;
                    continue;
                }
                if (op == 0x45) // switch
                {
                    if (pos + 4 > il.Length) break;
                    int count = BitConverter.ToInt32(il, pos);
                    pos += 4;
                    if (count < 0 || (long)count * 4 > il.Length - pos) break;
                    pos += count * 4;
                    lastLdToken = 0;
                    afterGetTypeFromHandle = false;
                    continue;
                }
                sbyte opSize = single[op];
                if (opSize < 0 || pos + opSize > il.Length) break;

                if (op == 0xD0) // ldtoken
                {
                    lastLdToken = BitConverter.ToInt32(il, pos);
                    afterGetTypeFromHandle = false;
                }
                else if (op == 0x28 && lastLdToken != 0) // call Type.GetTypeFromHandle
                {
                    int mTok = BitConverter.ToInt32(il, pos);
                    try
                    {
                        MethodBase resolved = mod.ResolveMethod(mTok);
                        if (resolved != null && resolved.MethodHandle == getTypeFromHandleMethod.MethodHandle)
                            afterGetTypeFromHandle = true;
                        else
                        {
                            lastLdToken = 0;
                            afterGetTypeFromHandle = false;
                        }
                    }
                    catch
                    {
                        lastLdToken = 0;
                        afterGetTypeFromHandle = false;
                    }
                }
                else if (op == 0x7D && afterGetTypeFromHandle && lastLdToken != 0) // stfld compClass
                {
                    int fTok = BitConverter.ToInt32(il, pos);
                    try
                    {
                        FieldInfo resolvedField = mod.ResolveField(fTok);
                        if (resolvedField != null && resolvedField.FieldHandle == compClassField.FieldHandle)
                        {
                            Type compType = mod.ResolveType(lastLdToken);
                            if (compType != null && !compType.IsAbstract && !compType.ContainsGenericParameters)
                                return compType;
                        }
                    }
                    catch { }
                    lastLdToken = 0;
                    afterGetTypeFromHandle = false;
                }
                else if (op != 0x00) // ignore nop
                {
                    lastLdToken = 0;
                    afterGetTypeFromHandle = false;
                }
                pos += opSize;
            }
            return null;
        }

        private static bool EmitInitOutParameters(BinaryWriter w, MethodBase method)
        {
            ParameterInfo[] parameters = method.GetParameters();
            int argOffset = method.IsStatic ? 0 : 1;
            for (int i = 0; i < parameters.Length; i++)
            {
                ParameterInfo p = parameters[i];
                if (!p.IsOut || !p.ParameterType.IsByRef) continue;
                Type elem = p.ParameterType.GetElementType();
                if (elem == null) continue;
                EmitLdarg(w, i + argOffset);
                if (!elem.IsValueType && !elem.IsGenericParameter)
                {
                    w.Write((byte)0x14); w.Write((byte)0x51);
                }
                else if (elem == typeof(bool) || elem == typeof(sbyte) || elem == typeof(byte))
                {
                    w.Write((byte)0x16); w.Write((byte)0x52);
                }
                else if (elem == typeof(short) || elem == typeof(ushort) || elem == typeof(char))
                {
                    w.Write((byte)0x16); w.Write((byte)0x53);
                }
                else if (elem == typeof(int) || elem == typeof(uint))
                {
                    w.Write((byte)0x16); w.Write((byte)0x54);
                }
                else if (elem == typeof(long) || elem == typeof(ulong))
                {
                    w.Write((byte)0x16); w.Write((byte)0x6A); w.Write((byte)0x55);
                }
                else if (elem == typeof(float))
                {
                    w.Write((byte)0x22); w.Write(0f); w.Write((byte)0x56);
                }
                else if (elem == typeof(double))
                {
                    w.Write((byte)0x23); w.Write(0d); w.Write((byte)0x57);
                }
                else if (elem == typeof(IntPtr) || elem == typeof(UIntPtr))
                {
                    w.Write((byte)0x16); w.Write((byte)0xD3); w.Write((byte)0xDF);
                }
                else
                {
                    if (elem.ContainsGenericParameters) return false;
                    int tok = RuntimeMethodBodies.Token(method, elem);
                    w.Write((byte)0xFE); w.Write((byte)0x15); w.Write(tok);
                }
            }
            return true;
        }

        private static bool CanReplaceMethodBody(MethodBase method)
        {
            if (method.IsAbstract) return false;
            if ((method.Attributes & MethodAttributes.PinvokeImpl) != 0) return false;
            MethodImplAttributes impl = method.GetMethodImplementationFlags();
            if ((impl & (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime | MethodImplAttributes.Native)) != 0)
                return false;
            try
            {
                return method.GetMethodBody() != null;
            }
            catch
            {
                return false;
            }
        }

        private static byte[] BuildAllReturnBlob(MethodInfo method)
        {
            using var ms = new MemoryStream(32);
            using var w = new BinaryWriter(ms);

            // Initialize any 'out' ByRef parameters to default so callers never observe stale/uninitialized memory.
            if (!EmitInitOutParameters(w, method)) return null;

            // Emit safe default return value.
            Type ret = method.ReturnType;
            if (ret == typeof(void))
            {
                w.Write((byte)0x2A); // ret
                return MethodBodyBlob.Create(ms.ToArray(), 2);
            }

            if (ret == typeof(string) && emptyStringField != null)
            {
                int tok = RuntimeMethodBodies.Token(method, emptyStringField);
                w.Write((byte)0x7E); w.Write(tok); // ldsfld string.Empty
                w.Write((byte)0x2A);
                return MethodBodyBlob.Create(ms.ToArray(), 2);
            }

            // Return Array.Empty<T>() for common enumerable/read-only list interfaces so RimWorld foreach loops never NRE.
            if (TryEmitEmptySequence(w, method, ret))
            {
                w.Write((byte)0x2A);
                return MethodBodyBlob.Create(ms.ToArray(), 2);
            }

            if (!ret.IsValueType && !ret.IsGenericParameter)
            {
                w.Write((byte)0x14); // ldnull
                w.Write((byte)0x2A); // ret
                return MethodBodyBlob.Create(ms.ToArray(), 2);
            }

            Type effective = ret.IsEnum ? Enum.GetUnderlyingType(ret) : ret;
            if (effective == typeof(bool) || effective == typeof(sbyte) || effective == typeof(byte)
                || effective == typeof(short) || effective == typeof(ushort) || effective == typeof(char)
                || effective == typeof(int) || effective == typeof(uint))
            {
                w.Write((byte)0x16); // ldc.i4.0
                w.Write((byte)0x2A);
                return MethodBodyBlob.Create(ms.ToArray(), 2);
            }
            if (effective == typeof(long) || effective == typeof(ulong))
            {
                w.Write((byte)0x16); w.Write((byte)0x6A); // ldc.i4.0; conv.i8
                w.Write((byte)0x2A);
                return MethodBodyBlob.Create(ms.ToArray(), 2);
            }
            if (effective == typeof(float))
            {
                w.Write((byte)0x22); w.Write(0f); // ldc.r4 0f
                w.Write((byte)0x2A);
                return MethodBodyBlob.Create(ms.ToArray(), 2);
            }
            if (effective == typeof(double))
            {
                w.Write((byte)0x23); w.Write(0d); // ldc.r8 0d
                w.Write((byte)0x2A);
                return MethodBodyBlob.Create(ms.ToArray(), 2);
            }
            if (effective == typeof(IntPtr) || effective == typeof(UIntPtr))
            {
                w.Write((byte)0x16); w.Write((byte)0xD3); // ldc.i4.0; conv.i
                w.Write((byte)0x2A);
                return MethodBodyBlob.Create(ms.ToArray(), 2);
            }

            // Arbitrary struct / Nullable<T> / open generic T: call NuclearAllReturnDefault<T>.Value() (zero locals needed).
            if (ret.IsByRefLike || (ret.ContainsGenericParameters && !ret.IsGenericParameter)) return null;
            MethodInfo defaultGetter = typeof(NuclearAllReturnDefault<>).MakeGenericType(ret)
                .GetMethod(nameof(NuclearAllReturnDefault<int>.Value), BindingFlags.Public | BindingFlags.Static);
            if (defaultGetter == null) return null;
            int defToken = RuntimeMethodBodies.Token(method, defaultGetter);
            w.Write((byte)0x28); w.Write(defToken); // call NuclearAllReturnDefault<T>.Value()
            w.Write((byte)0x2A);
            return MethodBodyBlob.Create(ms.ToArray(), 2);
        }

        private static bool TryEmitEmptySequence(BinaryWriter w, MethodInfo method, Type ret)
        {
            if (arrayEmptyDef == null) return false;
            if (ret == typeof(IEnumerable))
            {
                MethodInfo empty = arrayEmptyDef.MakeGenericMethod(typeof(object));
                w.Write((byte)0x28); w.Write(RuntimeMethodBodies.Token(method, empty));
                return true;
            }
            if (ret.IsGenericType && !ret.ContainsGenericParameters)
            {
                Type def = ret.GetGenericTypeDefinition();
                if (def == typeof(IEnumerable<>) || def == typeof(IReadOnlyList<>) || def == typeof(IReadOnlyCollection<>)
                    || def == typeof(IList<>) || def == typeof(ICollection<>))
                {
                    Type elem = ret.GetGenericArguments()[0];
                    if (!elem.IsByRefLike && !elem.IsPointer)
                    {
                        MethodInfo empty = arrayEmptyDef.MakeGenericMethod(elem);
                        w.Write((byte)0x28); w.Write(RuntimeMethodBodies.Token(method, empty));
                        return true;
                    }
                }
            }
            return false;
        }

        private static void EmitLdarg(BinaryWriter w, int index)
        {
            switch (index)
            {
                case 0: w.Write((byte)0x02); break;
                case 1: w.Write((byte)0x03); break;
                case 2: w.Write((byte)0x04); break;
                case 3: w.Write((byte)0x05); break;
                default:
                    if (index <= 255) { w.Write((byte)0x0E); w.Write((byte)index); }
                    else { w.Write((byte)0xFE); w.Write((byte)0x09); w.Write((ushort)index); }
                    break;
            }
        }

        private static int ApplyBatchAllReturn(List<RuntimeMethodHandle> handles, List<MethodBase> methods, List<byte[]> blobs)
        {
            int count = handles.Count;
            if (RuntimeMethodBodies.BatchReplaceSupported && count > 1)
            {
                try
                {
                    int totalBytes = 0;
                    var lengths = new int[count];
                    for (int i = 0; i < count; i++)
                    {
                        lengths[i] = blobs[i].Length;
                        totalBytes += lengths[i];
                    }
                    var packed = new byte[totalBytes];
                    int offset = 0;
                    for (int i = 0; i < count; i++)
                    {
                        Buffer.BlockCopy(blobs[i], 0, packed, offset, lengths[i]);
                        offset += lengths[i];
                    }
                    RuntimeMethodBodies.ReplaceBatch(handles.ToArray(), packed, lengths);
                    return count;
                }
                catch
                {
                    // Fall back to isolated per-method replacement so one unusual method never aborts the assembly.
                }
            }

            int ok = 0;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    RuntimeMethodBodies.Replace(methods[i], blobs[i]);
                    ok++;
                }
                catch
                {
                    Interlocked.Increment(ref failedMethodCount);
                }
            }
            return ok;
        }
    }
}
