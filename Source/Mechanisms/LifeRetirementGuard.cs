using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using LihuatLib.Core;
using LihuatLib.StarBlood;
using RimWorld;
using Verse;

namespace LihuatLib.Mechanisms
{
    public static class LifeRetirementGuard
    {
        private sealed class Entry { internal bool Active; internal MethodInfo Method; internal int Recipient; internal LifeRetirementTarget Target; }
        private sealed class FieldGuardScan
        {
            internal string AttemptedPolicy;
            internal volatile string ReadyPolicy;
        }
        private static readonly HashSet<Assembly> incompleteFieldGuards = new();
        private static readonly HashSet<Assembly> incompleteCandidates = new();
        private static readonly ConditionalWeakTable<Assembly, FieldGuardScan> fieldGuards = new();
        private static readonly ConcurrentQueue<Assembly> loadedAssemblies = new ConcurrentQueue<Assembly>();
        private static readonly Queue<MethodInfo> unrequested = new Queue<MethodInfo>();
        private static readonly Queue<MethodInfo> ready = new Queue<MethodInfo>();
        private static readonly List<(MethodInfo Method, LifeAnalysisResult Result)> deferredApplies = new();
        private static readonly HashSet<MethodInfo> queued = new HashSet<MethodInfo>();
        private static readonly Dictionary<Assembly, HashSet<MethodInfo>> candidates = new();
        private static readonly ConcurrentDictionary<MethodBase, int> guarded = new();
        private static readonly Dictionary<MethodBase, int> installed = new Dictionary<MethodBase, int>();
        private const int RetirementGateOrder = NativeIlGuards.GateOrder + 80;
        private static readonly List<Entry> entries = new List<Entry>();
        private static readonly List<string> installFailures = new();
        private static readonly MethodInfo gate = typeof(LifeRetirementGuard).GetMethod(nameof(Allows), BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly MethodInfo deniedBoolean = typeof(LifeRetirementGuard).GetMethod(nameof(DeniedBoolean), BindingFlags.Static | BindingFlags.NonPublic);
        private static int lastFrame = -1;
        private static int lastPublication = -1;
        private static bool pendingChanged;
        private static volatile bool assemblyWatcherInstalled;
        private static volatile string lastFieldGuardPolicyKey;
        private static int retryMetadata;
        [ThreadStatic] private static bool scanningFieldGuards;
        public static int Installed => guarded.Count;
        public static int Pending => queued.Count;
        public static int Unreadable { get; private set; }
        public static int Rejected { get; private set; }
        public static int InstallFailureCount { get; private set; }
        internal static IReadOnlyList<string> InstallFailures => installFailures;
        public static long Prevented { get; private set; }

        private static void RecordInstallFailure(MethodInfo method, Exception error)
        {
            Rejected++;
            InstallFailureCount++;
            string reason = (error?.GetType().Name ?? "Error") + ": " + (error?.Message ?? "");
            string detail = "LifeRetirementGuard: " + (method?.DeclaringType?.FullName ?? "<method>") + "." + (method?.Name ?? "?")
                + " (" + reason + ")";
            if (installFailures.Count < 32) installFailures.Add(detail);
            LibraryPreparation.RecordInstallFailure("LifeRetirementGuard", method, reason);
            Log.Warning("[LihuatLib.StarBlood] Retirement guard unavailable: " + detail);
        }
        public static MethodInfo LastPreventedMethod { get; private set; }
        private static long reflectedCalls;
        public static long ReflectedCalls => System.Threading.Interlocked.Read(ref reflectedCalls);
        public static MethodInfo LastReflectedMethod { get; private set; }

        internal static IEnumerable<MethodInfo> Candidates(Assembly assembly) => candidates.TryGetValue(assembly, out HashSet<MethodInfo> methods)
            ? (IEnumerable<MethodInfo>)methods : Array.Empty<MethodInfo>();

        internal static void InstallAssemblyWatcher()
        {
            if (assemblyWatcherInstalled) return;
            assemblyWatcherInstalled = true;
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
        }

        private static void OnAssemblyLoaded(object sender, AssemblyLoadEventArgs args)
        {
            Assembly loaded = args?.LoadedAssembly;
            if (loaded == null || loaded.IsDynamic) return;
            Interlocked.Exchange(ref retryMetadata, 1);
            if (!IsExternalAssembly(loaded)) return;
            fieldGuards.GetOrCreateValue(loaded);
            loadedAssemblies.Enqueue(loaded);
            if (!scanningFieldGuards && LibraryCapabilities.OnPublicationThread
                && Configuration.HighMechanismPolicy.NativeProtection && DynamicWriteCatalogue.Ready)
            {
                try { DrainLoadedAssemblies(); }
                catch (Exception error)
                {
                    Log.Warning("[LihuatLib.Protection] Assembly field guard scan skipped for " + loaded.FullName
                        + ": " + error.GetType().Name + ": " + error.Message);
                }
            }
        }

        internal static bool IsExternalAssembly(Assembly assembly) => assembly != null
            && !assembly.IsDynamic
            && !InfrastructureAssemblies.Contains(assembly)
            && !NuclearModeBoundary.IsNeutralized(assembly)
            && assembly != typeof(Pawn).Assembly
            && !OriginalGameMetadata.IsReplica(assembly.ManifestModule)
            && !LifePlatformAssemblies.Contains(assembly)
            && assembly != typeof(object).Assembly
            && assembly != typeof(HashSet<>).Assembly
            && assembly != typeof(Uri).Assembly
            && assembly != typeof(System.Xml.XmlReader).Assembly
            && assembly != typeof(System.Xml.Linq.XElement).Assembly
            && assembly != typeof(UnityEngine.Mathf).Assembly
            && assembly != typeof(Harmony).Assembly;

        private static bool IsExternalCodeType(Type type) => type != null
            && IsExternalAssembly(type.Assembly)
            && !typeof(Delegate).IsAssignableFrom(type);

        internal static bool RequiresFieldPolicy(Assembly assembly) => !scanningFieldGuards
            && fieldGuards.TryGetValue(assembly, out FieldGuardScan scan)
            && scan.ReadyPolicy != InfrastructureAssemblies.ObservedPolicyKey;

        internal static void MarkPendingOffThreadAssembly(Assembly loaded)
        {
            if (loaded == null || loaded.IsDynamic || !IsExternalAssembly(loaded)) return;
            fieldGuards.GetOrCreateValue(loaded).ReadyPolicy = null;
            loadedAssemblies.Enqueue(loaded);
            Interlocked.Exchange(ref retryMetadata, 1);
        }

        internal static bool AssemblyNeedsGuardsReadOnly(Assembly assembly)
        {
            if (assembly == null || assembly.IsDynamic || !IsExternalAssembly(assembly)) return false;
            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            catch { return true; }
            if (types == null) return false;
            string policyKey = InfrastructureAssemblies.ObservedPolicyKey;
            var localReader = new LifeIlReader();
            var callTokenCache = new Dictionary<int, FieldReferenceGetterGuard.CallTokenInfo>();
            var fieldTokenCache = new Dictionary<int, FieldReferenceGetterGuard.FieldTokenInfo>();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            for (int t = 0; t < types.Length; t++)
            {
                Type type = types[t];
                if (!IsExternalCodeType(type)) continue;
                MethodInfo[] methods;
                try { methods = type.GetMethods(flags); }
                catch { return true; }
                for (int m = 0; m < methods.Length; m++)
                {
                    MethodInfo method = methods[m];
                    if (method == null || method.IsAbstract) continue;
                    try
                    {
                        if (method.IsStatic && method.IsDefined(typeof(ModuleInitializerAttribute), false)) return true;
                        if (FieldReferenceWriterPlan.FastSignatureMatch(method)) return true;
                        if (!FieldReferenceGetterGuard.CanSkipInPreScan(method, localReader, policyKey, null, callTokenCache, fieldTokenCache, null))
                            return true;
                        if (HediffMutationGuard.MethodNeedsGuardReadOnly(method, localReader)) return true;
                        if (LifeRetirementRecipient.Candidate(method))
                        {
                            var analysis = new LifeRetirementAnalysis(localReader);
                            int retirement = analysis.Inspect(method);
                            if (LifeRetirementAnalysis.RequiresRemovalGuard(retirement)) return true;
                        }
                    }
                    catch { return true; }
                }
            }
            return false;
        }

        internal static void ScanAssemblySynchronously(Assembly assembly, bool includeHediffAndRetirement)
        {
            if (assembly == null || assembly.IsDynamic || !IsExternalAssembly(assembly)) return;
            if (!LibraryCapabilities.OnPublicationThread || scanningFieldGuards) return;
            bool fieldScan = Configuration.HighMechanismPolicy.NativeProtection && DynamicWriteCatalogue.Ready;
            if (!fieldScan && !includeHediffAndRetirement) return;
            string policyKey = fieldScan ? InfrastructureAssemblies.ObservedPolicyKey : null;
            scanningFieldGuards = true;
            try
            {
                HashSet<MethodBase> harmonyPatched = null;
                if (fieldScan)
                {
                    try { harmonyPatched = new HashSet<MethodBase>(Harmony.GetAllPatchedMethods().Select(m => m is MethodInfo mi ? NativeIlGuards.Definition(mi) : m)); }
                    catch { }
                }
                using (var scope = NativeIlGuards.InstallScope(isolateFailures: true))
                {
                    if (fieldScan) ScanFieldGuards(assembly, policyKey, retry: false, harmonyPatched);
                    if (includeHediffAndRetirement && Configuration.HighMechanismPolicy.ScannedProtection)
                    {
                        if (LibraryCapabilities.Has(LibraryCapability.HediffProtection))
                            HediffMutationGuard.ScanAssemblySynchronously(assembly);
                        if (LibraryCapabilities.Has(LibraryCapability.StarBlood))
                            ScanRetirementSynchronously(assembly);
                    }
                    scope.Commit();
                }
            }
            finally { scanningFieldGuards = false; }
        }

        private static void ScanRetirementSynchronously(Assembly assembly)
        {
            if (assembly.IsDynamic || InfrastructureAssemblies.Contains(assembly)
                || NuclearModeBoundary.IsNeutralized(assembly)
                || assembly == typeof(Pawn).Assembly) return;
            if (!candidates.TryGetValue(assembly, out var methods)) candidates.Add(assembly, methods = new());
            bool complete = true;
            Action unavailable = () => complete = false;
            Type[] types = StartupMetadataIndex.Types(assembly, unavailable);
            var localReader = new LifeIlReader();
            foreach (Type type in types)
            {
                if (type == null || !LifeResourceEvidence.IsCustom(type) || type.IsValueType) continue;
                foreach (MethodInfo raw in StartupMetadataIndex.DeclaredMethods(type, unavailable))
                {
                    if (!LifeRetirementRecipient.Candidate(raw) || PatchProvenance.IsReplacement(raw)) continue;
                    MethodInfo method = MethodIdentity.Declaration(raw);
                    if (method == null || installed.ContainsKey(method)) continue;
                    methods.Add(method);
                    try
                    {
                        var analysis = new LifeRetirementAnalysis(localReader);
                        int retirement = analysis.Inspect(method);
                        ApplyResult(method, new LifeAnalysisResult { Retirement = retirement, Unreadable = analysis.Unreadable });
                    }
                    catch (Exception error) { RecordInstallFailure(method, error); }
                }
            }
            if (complete) incompleteCandidates.Remove(assembly);
            else incompleteCandidates.Add(assembly);
        }

        internal static void DiscoverFieldGuards()
        {
            InstallAssemblyWatcher();
            DrainLoadedAssemblies();
        }

        internal static void DrainLoadedAssemblies()
        {
            if (!LibraryCapabilities.OnPublicationThread || scanningFieldGuards) return;
            bool fieldScan = Configuration.HighMechanismPolicy.NativeProtection && DynamicWriteCatalogue.Ready;
            bool retirement = Configuration.HighMechanismPolicy.ScannedProtection && LibraryCapabilities.Has(LibraryCapability.StarBlood);
            if (!fieldScan && !retirement) return;
            string policyKey = fieldScan ? InfrastructureAssemblies.ObservedPolicyKey : null;
            bool policyChanged = fieldScan && lastFieldGuardPolicyKey != policyKey;
            if (loadedAssemblies.IsEmpty && !policyChanged && Volatile.Read(ref retryMetadata) == 0) return;
            scanningFieldGuards = true;
            try
            {
                bool retry = Interlocked.Exchange(ref retryMetadata, 0) != 0;
                HashSet<MethodBase> harmonyPatched = null;
                if (fieldScan)
                {
                    try { harmonyPatched = new HashSet<MethodBase>(Harmony.GetAllPatchedMethods().Select(m => m is MethodInfo mi ? NativeIlGuards.Definition(mi) : m)); }
                    catch { }
                }
                List<Assembly> policyAssemblies = null;
                AssemblyFieldPreScan[] preScans = null;
                if (policyChanged)
                {
                    lastFieldGuardPolicyKey = policyKey;
                    GeneratedMethodBoundary.Invalidate();
                    Assembly[] all = AppDomain.CurrentDomain.GetAssemblies();
                    if (LibraryMod.UseDualNative)
                    {
                        policyAssemblies = new List<Assembly>(all.Length);
                        for (int i = 0; i < all.Length; i++)
                        {
                            Assembly assembly = all[i];
                            if (!IsExternalAssembly(assembly)) continue;
                            FieldGuardScan scan = fieldGuards.GetOrCreateValue(assembly);
                            if (scan.AttemptedPolicy != policyKey) policyAssemblies.Add(assembly);
                        }
                        if (policyAssemblies.Count >= 4)
                        {
                            using (LifeDiscoveryMetadata.Batch())
                                preScans = PreScanFieldGuardsParallel(policyAssemblies, policyKey, harmonyPatched);
                        }
                    }
                    else
                    {
                        policyAssemblies = new List<Assembly>(all);
                    }
                }
                using (var scope = NativeIlGuards.InstallScope(isolateFailures: true))
                {
                    if (policyChanged)
                    {
                        if (preScans != null)
                        {
                            for (int i = 0; i < policyAssemblies.Count; i++)
                                ApplyPreScannedFieldGuards(policyAssemblies[i], policyKey, preScans[i], harmonyPatched);
                        }
                        else
                        {
                            for (int i = 0; i < policyAssemblies.Count; i++)
                                ScanFieldGuards(policyAssemblies[i], policyKey, false, harmonyPatched);
                        }
                    }
                    bool added = false;
                    while (loadedAssemblies.TryDequeue(out Assembly loaded))
                    {
                        if (fieldScan) ScanFieldGuards(loaded, policyKey, false, harmonyPatched);
                        added = true;
                    }
                    if (retirement && added) DiscoverCandidates(false);
                    if (retry || added)
                    {
                        if (fieldScan && incompleteFieldGuards.Count != 0)
                        {
                            if (!policyChanged) GeneratedMethodBoundary.Invalidate();
                            foreach (Assembly assembly in incompleteFieldGuards.ToArray())
                                ScanFieldGuards(assembly, policyKey, true, harmonyPatched);
                        }
                        if (retirement && incompleteCandidates.Count != 0) DiscoverCandidates(true);
                    }
                    scope.Commit();
                }
            }
            finally { scanningFieldGuards = false; }
        }

        private sealed class AssemblyFieldPreScan
        {
            internal Type[] Types;
            internal NativePeModule PeModule;
            internal Dictionary<int, FieldReferenceGetterGuard.CallTokenInfo> CallTokenCache;
            internal Dictionary<int, FieldReferenceGetterGuard.FieldTokenInfo> FieldTokenCache;
            internal List<MethodInfo> WriterCandidates;
            internal List<MethodInfo> GetterCandidates;
            internal bool MetadataUnavailable;
        }

        private static AssemblyFieldPreScan[] PreScanFieldGuardsParallel(List<Assembly> assemblies, string policyKey, HashSet<MethodBase> harmonyPatched)
        {
            var results = new AssemblyFieldPreScan[assemblies.Count];
            int workers = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
            Parallel.For(0, assemblies.Count, new ParallelOptions { MaxDegreeOfParallelism = workers, TaskScheduler = TaskScheduler.Default }, i =>
            {
                Assembly assembly = assemblies[i];
                bool unavailable = false;
                Action markUnavailable = () => unavailable = true;
                Type[] types = StartupMetadataIndex.Types(assembly, markUnavailable);
                NativePePrescan.TryAcquireVerifiedModule(assembly, out NativePeModule peModule, scanIfMissing: false, countGraphStat: false);
                var callTokenCache = new Dictionary<int, FieldReferenceGetterGuard.CallTokenInfo>();
                var fieldTokenCache = new Dictionary<int, FieldReferenceGetterGuard.FieldTokenInfo>();
                var reader = new LifeIlReader();
                List<MethodInfo> writers = null;
                List<MethodInfo> getters = null;
                for (int t = 0; t < types.Length; t++)
                {
                    Type type = types[t];
                    if (!IsExternalCodeType(type)) continue;
                    IReadOnlyList<MethodInfo> methods = StartupMetadataIndex.DeclaredMethods(type, markUnavailable);
                    for (int m = 0; m < methods.Count; m++)
                    {
                        MethodInfo method = methods[m];
                        try
                        {
                            if (FieldReferenceWriterPlan.FastSignatureMatch(method))
                                (writers ??= new List<MethodInfo>()).Add(method);
                            if (!FieldReferenceGetterGuard.CanSkipInPreScan(method, reader, policyKey, peModule, callTokenCache, fieldTokenCache, harmonyPatched))
                                (getters ??= new List<MethodInfo>()).Add(method);
                        }
                        catch
                        {
                            (writers ??= new List<MethodInfo>()).Add(method);
                            (getters ??= new List<MethodInfo>()).Add(method);
                        }
                    }
                }
                results[i] = new AssemblyFieldPreScan
                {
                    Types = types,
                    PeModule = peModule,
                    CallTokenCache = callTokenCache,
                    FieldTokenCache = fieldTokenCache,
                    WriterCandidates = writers,
                    GetterCandidates = getters,
                    MetadataUnavailable = unavailable
                };
            });
            return results;
        }

        internal static void FieldInstallFailed(string guard, MethodInfo method, Exception error)
        {
            Assembly assembly = method.Module.Assembly;
            fieldGuards.GetOrCreateValue(assembly).ReadyPolicy = null;
            incompleteFieldGuards.Add(assembly);
            GeneratedMethodCatalogue.Invalidate();
            string reason = error.GetType().Name + ": " + error.Message;
            LibraryPreparation.RecordInstallFailure(guard, method, reason);
            Log.Warning("[LihuatLib.Protection] Field guard installation failed: " + guard + " "
                + method.DeclaringType?.FullName + "." + method.Name + " (" + reason + ")");
        }

        private static void ApplyPreScannedFieldGuards(Assembly assembly, string policyKey, AssemblyFieldPreScan preScan, HashSet<MethodBase> harmonyPatched)
        {
            FieldGuardScan scan = fieldGuards.GetOrCreateValue(assembly);
            bool firstAttempt = scan.AttemptedPolicy != policyKey;
            if (!firstAttempt) return;
            scan.AttemptedPolicy = policyKey;
            bool complete = !preScan.MetadataUnavailable;
            using var diagnostics = LifeDiscoveryMetadata.Batch();
            if (preScan.WriterCandidates != null)
            {
                for (int i = 0; i < preScan.WriterCandidates.Count; i++)
                {
                    MethodInfo method = preScan.WriterCandidates[i];
                    try { if (!FieldReferenceWriterGuard.Discover(method, preScan.Types)) complete = false; }
                    catch (Exception error)
                    {
                        complete = false;
                        LifeDiscoveryMetadata.Report(method, error);
                    }
                }
            }
            if (preScan.GetterCandidates != null)
            {
                var references = new LifeIlReader();
                var memberCache = new Dictionary<long, (object Member, Exception Error)>();
                for (int i = 0; i < preScan.GetterCandidates.Count; i++)
                {
                    MethodInfo method = preScan.GetterCandidates[i];
                    try
                    {
                        if (!FieldReferenceGetterGuard.DiscoverWithReader(method, references, policyKey,
                            preScan.PeModule, preScan.CallTokenCache, harmonyPatched, preScan.FieldTokenCache,
                            skipPreScan: true, memberCache: memberCache)) complete = false;
                    }
                    catch (Exception error)
                    {
                        complete = false;
                        LifeDiscoveryMetadata.Report(method, error);
                    }
                }
            }
            if (complete)
            {
                scan.ReadyPolicy = policyKey;
                incompleteFieldGuards.Remove(assembly);
            }
            else
            {
                incompleteFieldGuards.Add(assembly);
                if (firstAttempt) Log.Warning("[LihuatLib.Protection] Assembly field guards are incomplete: " + assembly.FullName);
            }
        }

        private static void ScanFieldGuards(Assembly assembly, string policyKey, bool retry = false, HashSet<MethodBase> harmonyPatched = null)
        {
            if (!IsExternalAssembly(assembly)) return;
            FieldGuardScan scan = fieldGuards.GetOrCreateValue(assembly);
            bool firstAttempt = scan.AttemptedPolicy != policyKey;
            if (!firstAttempt && (!retry || scan.ReadyPolicy == policyKey)) return;
            scan.AttemptedPolicy = policyKey;
            bool complete = true;
            Action unavailable = () => complete = false;
            using var diagnostics = LifeDiscoveryMetadata.Batch();
            Type[] types = StartupMetadataIndex.Types(assembly, unavailable);
            NativePePrescan.TryAcquireVerifiedModule(assembly, out NativePeModule peModule, scanIfMissing: false, countGraphStat: false);
            var callTokenCache = new Dictionary<int, FieldReferenceGetterGuard.CallTokenInfo>();
            var fieldTokenCache = new Dictionary<int, FieldReferenceGetterGuard.FieldTokenInfo>();
            var references = new LifeIlReader();
            foreach (Type type in types)
            {
                if (!IsExternalCodeType(type)) continue;
                foreach (MethodInfo method in StartupMetadataIndex.DeclaredMethods(type, unavailable))
                {
                    try
                    {
                        if (!FieldReferenceWriterGuard.Discover(method, types)) complete = false;
                        if (!FieldReferenceGetterGuard.DiscoverWithReader(method, references, policyKey,
                            peModule, callTokenCache, harmonyPatched, fieldTokenCache)) complete = false;
                    }
                    catch (Exception error)
                    {
                        complete = false;
                        LifeDiscoveryMetadata.Report(method, error);
                    }
                }
            }
            if (complete)
            {
                scan.ReadyPolicy = policyKey;
                incompleteFieldGuards.Remove(assembly);
            }
            else
            {
                incompleteFieldGuards.Add(assembly);
                if (firstAttempt) Log.Warning("[LihuatLib.Protection] Assembly field guards are incomplete: " + assembly.FullName);
            }
        }

        internal static void Discover()
        {
            DiscoverFieldGuards();
            DiscoverCandidates(false);
        }

        private static void DiscoverCandidates(bool retry)
        {
            if (!Configuration.HighMechanismPolicy.ScannedProtection) return;
            if (!LibraryCapabilities.Has(LibraryCapability.StarBlood)) return;
            IEnumerable<Assembly> assemblies = retry ? incompleteCandidates.ToArray() : AppDomain.CurrentDomain.GetAssemblies();
            foreach (Assembly assembly in assemblies)
            {
                if (assembly.IsDynamic || InfrastructureAssemblies.Contains(assembly)
                    || NuclearModeBoundary.IsNeutralized(assembly)
                    || assembly == typeof(Pawn).Assembly) continue;
                if (!candidates.TryGetValue(assembly, out var methods)) candidates.Add(assembly, methods = new());
                else if (!retry) continue;
                bool complete = true;
                Action unavailable = () => complete = false;
                Type[] types = StartupMetadataIndex.Types(assembly, unavailable);
                foreach (Type type in types)
                {
                    if (type == null || !LifeResourceEvidence.IsCustom(type) || type.IsValueType) continue;
                    foreach (MethodInfo raw in StartupMetadataIndex.DeclaredMethods(type, unavailable))
                    {
                        if (!LifeRetirementRecipient.Candidate(raw) || PatchProvenance.IsReplacement(raw)) continue;
                        MethodInfo method = MethodIdentity.Declaration(raw);
                        if (method != null && methods.Add(method) && queued.Add(method))
                        { unrequested.Enqueue(method); pendingChanged = true; }
                    }
                }
                if (complete) incompleteCandidates.Remove(assembly);
                else incompleteCandidates.Add(assembly);
            }
        }
        internal static void Update()
        {
            DrainLoadedAssemblies();
            if (!Configuration.HighMechanismPolicy.ScannedProtection) return;
            LifeAnalysisCoordinator coordinator = LifeAnalysisCoordinator.Shared;
            if (coordinator == null) return;
            if (lastFrame == UnityEngine.Time.frameCount) return;
            lastFrame = UnityEngine.Time.frameCount;
            if (queued.Count == 0 || !pendingChanged && lastPublication == coordinator.Published) return;
            pendingChanged = false; lastPublication = coordinator.Published;
            RequestAllPending();
            using (var scope = NativeIlGuards.InstallScope(isolateFailures: true))
            {
                DrainReady(deferInstall: false);
                scope.Commit();
            }
        }
        internal static void RequestAllPending()
        {
            while (unrequested.Count > 0)
            {
                MethodInfo method = unrequested.Dequeue();
                if (!queued.Contains(method)) continue;
                var key = new LifeAnalysisKey(LifeAnalysisKind.Retirement, method);
                if (LifeAnalysisCoordinator.Shared.Find(key) != null)
                    ready.Enqueue(method);
                else if (!LifeAnalysisCoordinator.Shared.Request(key))
                { queued.Remove(method); Rejected++; }
            }
        }
        internal static int DrainReady(bool deferInstall = false)
        {
            if (unrequested.Count > 0) RequestAllPending();
            if (queued.Count == 0) return 0;
            LifeAnalysisCoordinator coordinator = LifeAnalysisCoordinator.Shared;
            int drained = 0;
            while (ready.Count > 0)
            {
                if (TryConsumeReady(ready.Dequeue(), coordinator, deferInstall)) drained++;
            }
            while (coordinator.TryDequeueReady(LifeAnalysisKind.Retirement, out MethodInfo method))
            {
                if (TryConsumeReady(method, coordinator, deferInstall)) drained++;
            }
            if (queued.Count > 0 && unrequested.Count == 0 && ready.Count == 0 && coordinator.Pending == 0)
            {
                foreach (MethodInfo method in queued.ToArray())
                {
                    if (TryConsumeReady(method, coordinator, deferInstall)) drained++;
                    else if (!coordinator.Request(new LifeAnalysisKey(LifeAnalysisKind.Retirement, method)))
                    { queued.Remove(method); Rejected++; drained++; }
                }
            }
            return drained;
        }
        private static bool TryConsumeReady(MethodInfo method, LifeAnalysisCoordinator coordinator, bool deferInstall)
        {
            if (!queued.Contains(method)) return false;
            LifeAnalysisResult result = coordinator.Find(new LifeAnalysisKey(LifeAnalysisKind.Retirement, method));
            if (result == null) return false;
            if (deferInstall && RequiresDeferredInstall(result))
            {
                queued.Remove(method);
                deferredApplies.Add((method, result));
                if (deferredApplies.Count >= 256) FlushDeferredInstalls();
            }
            else ApplyResult(method, result);
            return true;
        }
        private static bool RequiresDeferredInstall(LifeAnalysisResult result)
        {
            LifeRetirementTarget target = (LifeRetirementTarget)(result.Retirement & (int)LifeRetirementTarget.Mask);
            return LifeRetirementAnalysis.RequiresRemovalGuard(result.Retirement)
                && target is (LifeRetirementTarget.Argument or LifeRetirementTarget.Instance or LifeRetirementTarget.ComponentParent);
        }
        internal static void FlushDeferredInstalls()
        {
            if (deferredApplies.Count == 0) return;
            var batch = deferredApplies.ToArray();
            deferredApplies.Clear();
            var latest = new Dictionary<MethodInfo, int>(batch.Length);
            for (int i = 0; i < batch.Length; i++) latest[batch[i].Method] = i;
            using (var scope = NativeIlGuards.InstallScope(isolateFailures: true))
            {
                for (int i = 0; i < batch.Length; i++)
                {
                    MethodInfo method = batch[i].Method;
                    if (latest[method] != i || queued.Contains(method)) continue;
                    LifeAnalysisResult current = LifeAnalysisCoordinator.Shared.Find(new LifeAnalysisKey(LifeAnalysisKind.Retirement, method));
                    if (!ReferenceEquals(current, batch[i].Result)) continue;
                    ApplyResult(method, batch[i].Result);
                }
                scope.Commit();
            }
        }
        internal static void ClearDeferredInstalls() => deferredApplies.Clear();
        internal static void AnalyzeNext()
        {
            if (unrequested.Count > 0) RequestAllPending();
            LifeAnalysisCoordinator coordinator = LifeAnalysisCoordinator.Shared;
            while (ready.Count > 0)
            {
                if (TryConsumeReady(ready.Dequeue(), coordinator, false)) return;
            }
            while (coordinator.TryDequeueReady(LifeAnalysisKind.Retirement, out MethodInfo method))
            {
                if (TryConsumeReady(method, coordinator, false)) return;
            }
        }
        private static void ApplyResult(MethodInfo method, LifeAnalysisResult result)
        {
            queued.Remove(method);
            try
            {
                Unreadable += result.Unreadable;
                LifeRetirementTarget target = (LifeRetirementTarget)(result.Retirement & (int)LifeRetirementTarget.Mask);
                if (!LifeRetirementAnalysis.RequiresRemovalGuard(result.Retirement)
                    || target is not (LifeRetirementTarget.Argument or LifeRetirementTarget.Instance or LifeRetirementTarget.ComponentParent))
                {
                    guarded.TryRemove(method, out _);
                    if (installed.TryGetValue(method, out int inactive)) entries[inactive].Active = false;
                    return;
                }
                int recipient = target == LifeRetirementTarget.Argument ? LifeRetirementRecipient.For(method) : LifeRetirementRecipient.Receiver;
                bool known = installed.TryGetValue(method, out int id);
                int prevRecipient = known ? entries[id].Recipient : recipient;
                LifeRetirementTarget prevTarget = known ? entries[id].Target : target;
                bool prevActive = known && entries[id].Active;
                if (!known)
                {
                    id = entries.Count;
                    entries.Add(new Entry { Method = method, Recipient = recipient, Target = target });
                }
                if (!known || entries[id].Recipient != recipient)
                {
                    int argument = recipient + (method.IsStatic ? 0 : 1);
                    int tag = id;
                    int? deniedResult = LifeRetirementRecipient.ExceptionArgument(method);
                    Action recovered = LibraryPreparation.BeginInstallRetry(nameof(LifeRetirementGuard), method);
                    NativeIlGuards.RegisterTransform(method, typeof(LifeRetirementGuard).FullName, RetirementGateOrder,
                        body => IndependentIl.Guard(method, body, gate, new[] { argument }, tag, deniedResult,
                            method.ReturnType == typeof(bool) ? deniedBoolean : null));
                    installed[method] = id;
                    if (NativeIlGuards.InInstallScope)
                    {
                        int capturedId = id;
                        bool capturedKnown = known;
                        NativeIlGuards.OnDeferredFailure(method, error =>
                        {
                            guarded.TryRemove(method, out _);
                            if (!capturedKnown)
                            {
                                installed.Remove(method);
                                entries[capturedId].Active = false;
                            }
                            else
                            {
                                entries[capturedId].Recipient = prevRecipient;
                                entries[capturedId].Target = prevTarget;
                                entries[capturedId].Active = prevActive;
                            }
                            RecordInstallFailure(method, error);
                        });
                    }
                    NativeIlGuards.OnScopeCommitted(recovered);
                }
                entries[id].Recipient = recipient; entries[id].Target = target;
                entries[id].Active = true;
                guarded[method] = id;
            }
            catch (Exception error)
            {
                guarded.TryRemove(method, out _);
                if (installed.TryGetValue(method, out int id)) entries[id].Active = false;
                RecordInstallFailure(method, error);
            }
        }
        internal static void QueueRefresh(MethodInfo root)
        {
            root = MethodIdentity.Declaration(root);
            if (root != null && candidates.TryGetValue(root.Module.Assembly, out HashSet<MethodInfo> roots) && roots.Contains(root) && queued.Add(root))
            { unrequested.Enqueue(root); pendingChanged = true; }
        }
        internal static void ObserveInvocation(MethodInfo method, object instance, object[] arguments)
        {
            if (!guarded.TryGetValue(method, out int id)) return;
            Entry entry = entries[id];
            if (!entry.Active || entry.Recipient >= 0 && (arguments == null || entry.Recipient >= arguments.Length)) return;
            object target = entry.Recipient == LifeRetirementRecipient.Receiver ? instance : arguments[entry.Recipient];
            Pawn pawn = PawnFor(entry, target);
            if (!PawnContinuity.Protects(pawn)) return;
            System.Threading.Interlocked.Increment(ref reflectedCalls);
            LastReflectedMethod = method;
        }

        private static bool Allows(int id, object target)
        {
            if (!entries[id].Active) return true;
            Pawn pawn = PawnFor(entries[id], target);
            if (!PawnContinuity.Protects(pawn)) return true;
            Prevented++;
            LastPreventedMethod = entries[id].Method;
            return false;
        }

        private static bool DeniedBoolean(int id) => Integrations.HarmonyRegistrations.Contains(entries[id].Method);

        private static Pawn PawnFor(Entry entry, object target) => entry.Target switch
        {
            LifeRetirementTarget.ComponentParent => (target as ThingComp)?.parent as Pawn,
            LifeRetirementTarget.Instance => target as Pawn,
            _ => target as Pawn ?? LihuatGame.Current?.Subjects.Find(target)?.Subject.Pawn
        };
    }
}
