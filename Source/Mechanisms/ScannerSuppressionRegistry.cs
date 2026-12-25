using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal enum HarmonyCallContext
    {
        None,
        PatchCompilation,
        TranspilerDispatch,
    }

    internal enum TamperKind
    {
        ProtectedHubTamper,
        InfrastructureDetour,
        RuntimeBodyTamper,
        ExecutableWriteTamper,
        PatchRejected,
        FieldWriteTamper,
        UnauthorizedInternalInvoke,
        DynamicEmissionTamper,
        NativeEntryHijack,
        NativeObjectEscape,
    }

    internal readonly struct SuppressionRecordSnapshot
    {
        internal readonly string AssemblyName;
        internal readonly int Strikes;
        internal readonly bool Suppressed;
        internal readonly long StealthHiddenReads;
        internal readonly long SuppressedOperations;
        internal readonly string FirstReason;
        internal readonly string LastReason;

        internal SuppressionRecordSnapshot(string assemblyName, int strikes, bool suppressed,
            long stealthHiddenReads, long suppressedOperations, string firstReason, string lastReason)
        {
            AssemblyName = assemblyName;
            Strikes = strikes;
            Suppressed = suppressed;
            StealthHiddenReads = stealthHiddenReads;
            SuppressedOperations = suppressedOperations;
            FirstReason = firstReason;
            LastReason = lastReason;
        }
    }

    internal readonly struct SuppressionReport
    {
        internal readonly bool Enabled;
        internal readonly bool StrictQuarantine;
        internal readonly int SuppressedAssemblies;
        internal readonly long TotalStrikes;
        internal readonly long StealthHiddenReads;
        internal readonly long SuppressedOperations;
        internal readonly SuppressionRecordSnapshot[] Records;

        internal SuppressionReport(bool enabled, bool strictQuarantine, int suppressedAssemblies,
            long totalStrikes, long stealthHiddenReads, long suppressedOperations, SuppressionRecordSnapshot[] records)
        {
            Enabled = enabled;
            StrictQuarantine = strictQuarantine;
            SuppressedAssemblies = suppressedAssemblies;
            TotalStrikes = totalStrikes;
            StealthHiddenReads = stealthHiddenReads;
            SuppressedOperations = suppressedOperations;
            Records = records;
        }
    }

    internal static class ScannerSuppressionRegistry
    {
        internal const int SuppressionThreshold = 2;

        internal readonly struct InternalReadScope : IDisposable
        {
            private readonly bool active;
            internal InternalReadScope(bool active)
            {
                this.active = active;
                if (active) internalReadDepth++;
            }
            public void Dispose()
            {
                if (active) internalReadDepth--;
            }
        }

        private sealed class AssemblyRecord
        {
            internal readonly string Name;
            internal int Strikes;
            internal long StealthHiddenReads;
            internal long SuppressedOperations;
            internal string FirstReason;
            internal string LastReason;
            internal volatile bool Suppressed;

            internal AssemblyRecord(Assembly assembly)
            {
                Name = assembly?.GetName().Name ?? assembly?.FullName ?? "<unknown>";
            }
        }

        private static readonly ConcurrentDictionary<Assembly, AssemblyRecord> records = new();
        private static readonly ConcurrentDictionary<Assembly, bool> platformOrHostCache = new();
        private static readonly ConcurrentDictionary<Assembly, bool> runtimeLibraryCache = new();
        private static readonly ConcurrentDictionary<Assembly, bool> harmonyHostExtensionCache = new();
        private static readonly ConcurrentDictionary<Assembly, DirectCallerResolution> directCallerCache = new();
        private static readonly object suppressedSnapshotLock = new();
        private static Assembly[] suppressedSnapshot = Array.Empty<Assembly>();
        private static readonly HashSet<Type> boundaryAdapterTypeSet = new()
        {
            typeof(ScannerSuppressionRegistry),
            typeof(ScannerSuppressionPolicy),
            typeof(ScannerSuppressionBoundary),
            typeof(StartupLifecycleBoundary),
            typeof(RuntimeBodyBoundary),
            typeof(ExecutableWriteProtection),
            typeof(FieldWriteProtection),
            typeof(DynamicWriteBoundary),
            typeof(DynamicTypeBoundary),
            typeof(DynamicTypeGuard),
            typeof(MarshalAccessBoundary),
            typeof(PointerAccessProtection),
            typeof(NativeCounterDefense),
            typeof(LateAssemblyLoadBoundary),
            typeof(PreArmingDelegateAudit),
            typeof(DynamicWritePolicy),
            typeof(ReflectionInvocationBoundary),
            typeof(GeneratedMethodBoundary),
            typeof(PatchIntegrity),
            typeof(HarmonyPatchAuthority),
            typeof(Integrations.HarmonySourceBody),
            typeof(Integrations.HarmonyNativeDetourBoundary),
            typeof(Integrations.HarmonyCodeWriter),
        };

        private static readonly Assembly coreLibAssembly = typeof(object).Assembly;
        private static readonly Assembly gameAssembly = typeof(Pawn).Assembly;
        private static readonly Assembly harmonyAssembly = typeof(Harmony).Assembly;
        private static readonly Assembly libraryAssembly = typeof(ScannerSuppressionRegistry).Assembly;

        [ThreadStatic] private static int internalReadDepth;
        [ThreadStatic] private static int harmonyCompilationDepth;
        [ThreadStatic] private static int harmonyTranspilerDepth;
        private static volatile bool enabled = true;
        private static volatile bool forceActiveForTesting;
        private static volatile bool activeFast;
        private static volatile bool strictQuarantine;
        private static int suppressedCount;
        private static long totalStrikes;
        private static long stealthHiddenReads;
        private static long suppressedOperations;

        static ScannerSuppressionRegistry()
        {
            RefreshActiveState();
        }

        internal static void RefreshActiveState()
        {
            activeFast = (enabled && Configuration.HighMechanismPolicy.Configured
                && Configuration.HighMechanismPolicy.NativeProtection) || forceActiveForTesting;
        }

        internal static bool Enabled
        {
            get => enabled;
            set
            {
                enabled = value;
                RefreshActiveState();
            }
        }

        internal static bool IsActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => activeFast;
        }

        internal static bool StrictQuarantine
        {
            get => strictQuarantine;
            set => strictQuarantine = value;
        }

        internal static bool HasSuppressedAssemblies
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Volatile.Read(ref suppressedCount) > 0;
        }

        internal static bool IsInternalRead
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => internalReadDepth > 0;
        }

        internal static bool InPureHarmonyCompilation
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => harmonyCompilationDepth > 0 && harmonyTranspilerDepth == 0;
        }
        internal static InternalReadScope EnterInternalRead() => new(true);
        internal static void EnterHarmonyCompilation() => harmonyCompilationDepth++;
        internal static void ExitHarmonyCompilation() { if (harmonyCompilationDepth > 0) harmonyCompilationDepth--; }
        internal static void EnterHarmonyTranspiler() => harmonyTranspilerDepth++;
        internal static void ExitHarmonyTranspiler() { if (harmonyTranspilerDepth > 0) harmonyTranspilerDepth--; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsSuppressed(Assembly assembly)
        {
            if (assembly == null) return false;
            Assembly[] snapshot = Volatile.Read(ref suppressedSnapshot);
            if (snapshot.Length == 0) return false;
            for (int i = 0; i < snapshot.Length; i++)
                if (ReferenceEquals(snapshot[i], assembly)) return true;
            return false;
        }

        internal static void RecordViolation(Assembly offender, TamperKind kind, MemberInfo target = null, string detail = null)
        {
            if (!IsActive || offender == null || offender.IsDynamic) return;
            if (InfrastructureAssemblies.ContainsUnobserved(offender) || IsPlatformOrHost(offender)) return;
            int weight = StrikeWeight(kind);
            AssemblyRecord record = records.GetOrAdd(offender, static asm => new AssemblyRecord(asm));
            string reason = FormatReason(kind, target, detail);
            bool newlySuppressed = false;
            lock (record)
            {
                record.Strikes += weight;
                record.FirstReason ??= reason;
                record.LastReason = reason;
                if (weight > 0 && !record.Suppressed && record.Strikes >= SuppressionThreshold)
                {
                    record.Suppressed = true;
                    newlySuppressed = true;
                }
            }
            if (weight > 0) Interlocked.Add(ref totalStrikes, weight);
            if (newlySuppressed)
            {
                lock (suppressedSnapshotLock)
                {
                    Assembly[] prev = suppressedSnapshot;
                    bool exists = false;
                    for (int i = 0; i < prev.Length; i++)
                        if (ReferenceEquals(prev[i], offender)) { exists = true; break; }
                    if (!exists)
                    {
                        var next = new Assembly[prev.Length + 1];
                        Array.Copy(prev, next, prev.Length);
                        next[prev.Length] = offender;
                        Volatile.Write(ref suppressedSnapshot, next);
                    }
                }
                Interlocked.Increment(ref suppressedCount);
                try
                {
                    Log.Warning("[LihuatLib.Protection] Scanner suppression activated for assembly "
                        + record.Name + " (strikes=" + record.Strikes + ", trigger=" + reason + ").");
                }
                catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static Assembly RecordCallerViolation(TamperKind kind, MemberInfo target = null, string detail = null)
        {
            if (!IsActive) return null;
            Assembly caller = FindExternalCaller(out _);
            if (caller != null) RecordViolation(caller, kind, target, detail);
            return caller;
        }

        internal static void RecordStealthHide(Assembly caller, MemberInfo target)
        {
            Interlocked.Increment(ref stealthHiddenReads);
            if (caller == null) return;
            AssemblyRecord record = records.GetOrAdd(caller, static asm => new AssemblyRecord(asm));
            Interlocked.Increment(ref record.StealthHiddenReads);
        }

        internal static void RecordSuppressedOperation(Assembly caller, string operation, MemberInfo target = null)
        {
            Interlocked.Increment(ref suppressedOperations);
            if (caller == null) return;
            AssemblyRecord record = records.GetOrAdd(caller, static asm => new AssemblyRecord(asm));
            Interlocked.Increment(ref record.SuppressedOperations);
        }

        private enum DirectCallerResolution
        {
            Ambiguous,
            Trusted,
            External,
        }

        /// <summary>
        /// Classifies the direct caller assembly resolved via StackCrawlMark.LookForMyCallersCaller (~0.8 us, zero-alloc)
        /// before falling back to a full StackTrace (~18 us). Any CoreLib/System, Harmony, HarmonyMod, LihuatLib, or
        /// dynamic frame is treated as Ambiguous and falls back to full FindExternalCaller for exact attribution.
        /// </summary>
        private static DirectCallerResolution ClassifyDirectCaller(Assembly directCaller)
        {
            if (directCaller == null
                || ReferenceEquals(directCaller, coreLibAssembly)
                || ReferenceEquals(directCaller, harmonyAssembly)
                || ReferenceEquals(directCaller, libraryAssembly)
                || directCaller.IsDynamic)
                return DirectCallerResolution.Ambiguous;

            if (InfrastructureAssemblies.ContainsUnobserved(directCaller))
                return DirectCallerResolution.Trusted;

            return directCallerCache.GetOrAdd(directCaller, static asm =>
            {
                if (IsHarmonyHostExtension(asm) || IsRuntimeLibrary(asm))
                    return DirectCallerResolution.Ambiguous;
                return IsPlatformOrHost(asm)
                    ? DirectCallerResolution.Trusted
                    : DirectCallerResolution.External;
            });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool AllowMethodBodyDirect(MethodBase method, bool protectedTarget, Assembly directCaller)
        {
            if (!IsActive || method == null || internalReadDepth > 0) return true;
            if (!protectedTarget)
            {
                if (!HasSuppressedAssemblies || InPureHarmonyCompilation) return true;
                // Suppressed assemblies are guaranteed non-platform, non-dynamic external offenders;
                // short-circuit via the O(1) ReferenceEquals snapshot before any dictionary lookup.
                if (IsSuppressed(directCaller))
                {
                    if (!ReferenceEquals(method.Module.Assembly, directCaller))
                    {
                        RecordSuppressedOperation(directCaller, "MethodBodyRead", method);
                        return false;
                    }
                    return true;
                }
            }

            DirectCallerResolution resolution = ClassifyDirectCaller(directCaller);
            if (resolution == DirectCallerResolution.Trusted) return true;
            if (resolution == DirectCallerResolution.External)
            {
                if (protectedTarget)
                {
                    RecordStealthHide(directCaller, method);
                    return false;
                }
                if (IsSuppressed(directCaller) && !ReferenceEquals(method.Module.Assembly, directCaller))
                {
                    RecordSuppressedOperation(directCaller, "MethodBodyRead", method);
                    return false;
                }
                return true;
            }
            return AllowMethodBodyWithFullStack(method, protectedTarget);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool AllowMethodBody(MethodBase method)
        {
            if (!IsActive || method == null || internalReadDepth > 0) return true;
            bool protectedTarget = ScannerSuppressionPolicy.IsProtectedInternalTarget(method);
            // Zero-stack-walk fast path for non-protected targets when either no scanner is suppressed
            // or Harmony is compiling a wrapper outside user transpiler code.
            if (!protectedTarget && (!HasSuppressedAssemblies || InPureHarmonyCompilation)) return true;
            return AllowMethodBodyWithFullStack(method, protectedTarget);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool AllowMethodBodyWithFullStack(MethodBase method, bool protectedTarget)
        {
            Assembly caller = FindExternalCaller(out HarmonyCallContext harmonyContext);
            if (caller == null) return true;
            // Never return null during Harmony wrapper compilation for non-protected targets;
            // PatchIntegrity enforces patch admission without corrupting vanilla method wrappers.
            if (harmonyContext == HarmonyCallContext.PatchCompilation) return !protectedTarget;
            if (protectedTarget)
            {
                RecordStealthHide(caller, method);
                return false;
            }
            if (IsSuppressed(caller) && !ReferenceEquals(method.Module.Assembly, caller))
            {
                RecordSuppressedOperation(caller, "MethodBodyRead", method);
                return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool AllowMethodHandleBodyDirect(RuntimeMethodHandle handle, Assembly directCaller)
        {
            if (!IsActive || handle.Value == IntPtr.Zero || internalReadDepth > 0) return true;
            MethodBase method;
            using (EnterInternalRead())
                method = RuntimeBodyBoundary.Resolve(handle);
            if (method == null) return true;
            bool protectedTarget = ScannerSuppressionPolicy.IsProtectedInternalTarget(method);
            if (!protectedTarget && (!HasSuppressedAssemblies || InPureHarmonyCompilation)) return true;
            return AllowMethodBodyDirect(method, protectedTarget, directCaller);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool AllowMethodHandleBody(RuntimeMethodHandle handle)
        {
            if (!IsActive || handle.Value == IntPtr.Zero || internalReadDepth > 0) return true;
            MethodBase method;
            using (EnterInternalRead())
                method = RuntimeBodyBoundary.Resolve(handle);
            return AllowMethodBody(method);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool AllowProtectedFieldReadDirect(FieldInfo field, Assembly directCaller)
        {
            if (!IsActive || field == null || internalReadDepth > 0) return true;
            DirectCallerResolution resolution = ClassifyDirectCaller(directCaller);
            if (resolution == DirectCallerResolution.Trusted) return true;
            if (resolution == DirectCallerResolution.External)
            {
                RecordStealthHide(directCaller, field);
                return false;
            }
            Assembly caller = FindExternalCaller(out _);
            if (caller == null) return true;
            RecordStealthHide(caller, field);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool AllowFieldRead(FieldInfo field)
        {
            if (!IsActive || field == null || internalReadDepth > 0) return true;
            if (!ScannerSuppressionPolicy.IsProtectedReflectionMember(field)) return true;
            Assembly caller = FindExternalCaller(out _);
            if (caller == null) return true;
            RecordStealthHide(caller, field);
            return false;
        }

        internal static bool TryResolveHarmonyRequester(MethodBase method, out Assembly requester)
        {
            requester = null;
            if (!IsActive || !HasSuppressedAssemblies
                || !ScannerSuppressionPolicy.IsRuntimeOrPatchingInfrastructure(method)) return false;
            requester = FindCaller(out _, null, true);
            if (IsSuppressed(requester) && method.Module.Assembly != requester)
            {
                RecordSuppressedOperation(requester, "HarmonyUpdate", method);
                throw new UnauthorizedAccessException("Suppressed scanner cannot change runtime or patching infrastructure patches.");
            }
            return true;
        }

        internal static Assembly HarmonyRequester(MethodBase method)
        {
            TryResolveHarmonyRequester(method, out Assembly requester);
            return requester;
        }

        internal static Assembly FindExternalCaller(out HarmonyCallContext harmonyContext)
            => FindCaller(out harmonyContext, null, false);

        internal static Assembly RuntimeBodyCaller(MethodBase target)
            => FindCaller(out _, target, false);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Assembly FindCaller(out HarmonyCallContext harmonyContext, MethodBase publicationTarget, bool resolvingRequest)
        {
            harmonyContext = HarmonyCallContext.None;
            bool sawCompilation = false;
            bool sawCodeTranspiler = false;
            using var _ = EnterInternalRead();
            StackFrame[] frames = new StackTrace(1, false).GetFrames();
            if (frames == null) return null;
            for (int i = 0; i < frames.Length; i++)
            {
                MethodBase method = frames[i].GetMethod();
                if (method == null) continue;
                Type declaringType = method.DeclaringType;
                if (declaringType == null) continue;
                Assembly asm = method.Module.Assembly;
                if (asm == null) continue;

                if (asm == harmonyAssembly)
                {
                    if (IsHarmonyTranspilerDispatchFrame(declaringType))
                        sawCodeTranspiler = true;
                    if (IsHarmonyCompilationFrame(declaringType, method.Name))
                        sawCompilation = true;
                    continue;
                }

                if (IsHarmonyHostExtension(asm))
                {
                    sawCompilation = true;
                    continue;
                }

                if (asm.IsDynamic)
                {
                    if (NativeRuntime.OwnsPublication(method.Module)) continue;
                    string dynName = asm.GetName().Name ?? string.Empty;
                    if (IsInternalDynamicHost(dynName)) continue;
                    harmonyContext = ResolveHarmonyContext(sawCompilation, sawCodeTranspiler);
                    return asm;
                }

                if (asm == libraryAssembly)
                {
                    if (resolvingRequest && declaringType == typeof(Integrations.HarmonyBodyPublication)) continue;
                    if (boundaryAdapterTypeSet.Contains(declaringType)) continue;
                    return null;
                }

                if (InfrastructureAssemblies.ContainsUnobserved(asm))
                    return null;

                if (IsPlatformOrHost(asm))
                {
                    // System/CoreLib frames sit between an external caller and reflection/Harmony APIs;
                    // continue walking past runtime frames, but stop when RimWorld/Waylith host itself is the direct caller.
                    if (IsRuntimeLibrary(asm)) continue;
                    return null;
                }

                harmonyContext = ResolveHarmonyContext(sawCompilation, sawCodeTranspiler);
                return publicationTarget == null ? asm
                    : Integrations.HarmonyBodyPublication.PublicationCaller(publicationTarget, frames, i, asm);
            }
            return null;
        }

        private static HarmonyCallContext ResolveHarmonyContext(bool sawCompilation, bool sawCodeTranspiler)
            => !sawCompilation ? HarmonyCallContext.None
                : sawCodeTranspiler ? HarmonyCallContext.TranspilerDispatch
                : HarmonyCallContext.PatchCompilation;

        internal static SuppressionReport GetReport()
        {
            var list = new List<SuppressionRecordSnapshot>(records.Count);
            foreach (AssemblyRecord rec in records.Values)
            {
                lock (rec)
                {
                    list.Add(new SuppressionRecordSnapshot(
                        rec.Name,
                        rec.Strikes,
                        rec.Suppressed,
                        Interlocked.Read(ref rec.StealthHiddenReads),
                        Interlocked.Read(ref rec.SuppressedOperations),
                        rec.FirstReason,
                        rec.LastReason));
                }
            }
            list.Sort((a, b) => string.CompareOrdinal(a.AssemblyName, b.AssemblyName));
            return new SuppressionReport(
                enabled,
                strictQuarantine,
                Volatile.Read(ref suppressedCount),
                Interlocked.Read(ref totalStrikes),
                Interlocked.Read(ref stealthHiddenReads),
                Interlocked.Read(ref suppressedOperations),
                list.ToArray());
        }

        internal static string FormatSummary()
        {
            SuppressionReport report = GetReport();
            string baseInfo = "suppressed=" + report.SuppressedAssemblies
                + " strikes=" + report.TotalStrikes
                + " stealthReads=" + report.StealthHiddenReads
                + " suppressedOps=" + report.SuppressedOperations;
            if (report.SuppressedAssemblies == 0) return baseInfo;
            IEnumerable<string> active = report.Records
                .Where(r => r.Suppressed)
                .Select(r => r.AssemblyName + ":" + r.Strikes + "/" + r.SuppressedOperations);
            return baseInfo + " targets=[" + string.Join(",", active) + "]";
        }

        internal static void ResetForTesting(bool forceActive = true)
        {
            records.Clear();
            lock (suppressedSnapshotLock) Volatile.Write(ref suppressedSnapshot, Array.Empty<Assembly>());
            Volatile.Write(ref suppressedCount, 0);
            Interlocked.Exchange(ref totalStrikes, 0);
            Interlocked.Exchange(ref stealthHiddenReads, 0);
            Interlocked.Exchange(ref suppressedOperations, 0);
            strictQuarantine = false;
            enabled = true;
            forceActiveForTesting = forceActive;
            RefreshActiveState();
        }

        private static int StrikeWeight(TamperKind kind) => kind switch
        {
            TamperKind.ProtectedHubTamper => SuppressionThreshold,
            TamperKind.InfrastructureDetour => SuppressionThreshold,
            TamperKind.RuntimeBodyTamper => SuppressionThreshold,
            TamperKind.ExecutableWriteTamper => SuppressionThreshold,
            TamperKind.NativeEntryHijack => SuppressionThreshold,
            TamperKind.NativeObjectEscape => SuppressionThreshold,
            // Ordinary Harmony patch conflicts are already rejected at the specific patch site;
            // do not escalate normal gameplay patch collisions to assembly-wide scanner suppression.
            TamperKind.PatchRejected => 0,
            _ => 1,
        };

        private static string FormatReason(TamperKind kind, MemberInfo target, string detail)
        {
            string targetName = target == null ? null : (target.DeclaringType?.FullName ?? target.Name) + "." + target.Name;
            if (!string.IsNullOrEmpty(targetName) && !string.IsNullOrEmpty(detail))
                return kind + ":" + targetName + "(" + detail + ")";
            if (!string.IsNullOrEmpty(targetName)) return kind + ":" + targetName;
            if (!string.IsNullOrEmpty(detail)) return kind + ":" + detail;
            return kind.ToString();
        }

        private static bool IsHarmonyCompilationFrame(Type declaringType, string methodName)
        {
            string fullName = declaringType.FullName;
            if (string.IsNullOrEmpty(fullName)) return false;
            return fullName.Equals("HarmonyLib.MethodCreator", StringComparison.Ordinal)
                || fullName.StartsWith("HarmonyLib.MethodCreator+", StringComparison.Ordinal)
                || fullName.Equals("HarmonyLib.MethodPatcher", StringComparison.Ordinal)
                || fullName.StartsWith("HarmonyLib.MethodPatcher+", StringComparison.Ordinal)
                || fullName.Equals("HarmonyLib.InfixInlining", StringComparison.Ordinal)
                || fullName.Equals("HarmonyLib.RuntimeAsync", StringComparison.Ordinal)
                || fullName.Equals("HarmonyLib.ReversePatcher", StringComparison.Ordinal)
                || (fullName.Equals("HarmonyLib.MethodBaseExtensions", StringComparison.Ordinal) && methodName == "HasMethodBody")
                || (fullName.Equals("HarmonyLib.MethodBodyPatching", StringComparison.Ordinal)
                    && (methodName == "Prepare" || methodName == "Install" || methodName == "Release"))
                || (fullName.Equals("HarmonyLib.PatchFunctions", StringComparison.Ordinal)
                    && (methodName == "UpdateWrapper" || methodName == "ReversePatch"));
        }

        private static bool IsHarmonyHostExtension(Assembly assembly)
        {
            return harmonyHostExtensionCache.GetOrAdd(assembly, static asm =>
            {
                string name = asm.GetName().Name ?? string.Empty;
                return name.Equals("HarmonyMod", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("HarmonyMod.", StringComparison.OrdinalIgnoreCase);
            });
        }

        private static bool IsHarmonyTranspilerDispatchFrame(Type declaringType)
        {
            string fullName = declaringType.FullName;
            if (string.IsNullOrEmpty(fullName)) return false;
            return fullName.Equals("HarmonyLib.CodeTranspiler", StringComparison.Ordinal)
                || fullName.StartsWith("HarmonyLib.CodeTranspiler+", StringComparison.Ordinal);
        }

        private static bool IsInternalDynamicHost(string name)
            => name.Equals("Anonymously Hosted DynamicMethods Assembly", StringComparison.Ordinal)
                || name.StartsWith("LihuatPublications", StringComparison.Ordinal)
                || name.StartsWith("HarmonySharedState", StringComparison.Ordinal)
                || name.StartsWith("DMDASM", StringComparison.Ordinal)
                || name.StartsWith("MonoMod.", StringComparison.Ordinal);

        private static bool IsRuntimeLibrary(Assembly assembly)
        {
            if (ReferenceEquals(assembly, coreLibAssembly)) return true;
            return runtimeLibraryCache.GetOrAdd(assembly, static asm =>
            {
                string name = asm.GetName().Name ?? string.Empty;
                return name.StartsWith("System.", StringComparison.Ordinal)
                    || name.StartsWith("Microsoft.", StringComparison.Ordinal)
                    || name.Equals("mscorlib", StringComparison.Ordinal)
                    || name.Equals("netstandard", StringComparison.Ordinal);
            });
        }

        private static bool IsPlatformOrHost(Assembly assembly)
        {
            return platformOrHostCache.GetOrAdd(assembly, static asm =>
            {
                if (asm == coreLibAssembly || asm == gameAssembly || asm == harmonyAssembly) return true;
                string name = asm.GetName().Name ?? string.Empty;
                return name.StartsWith("System.", StringComparison.Ordinal)
                    || name.StartsWith("Microsoft.", StringComparison.Ordinal)
                    || name.Equals("mscorlib", StringComparison.Ordinal)
                    || name.Equals("netstandard", StringComparison.Ordinal)
                    || name.Equals("HarmonyMod", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("HarmonyMod.", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("RimWorld", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("UnityStubs", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Waylith", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Waylith.", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("RimWorldWaylith.", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("0LihuatLoading", StringComparison.OrdinalIgnoreCase);
            });
        }
    }
}
