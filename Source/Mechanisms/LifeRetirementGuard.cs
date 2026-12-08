using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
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
        private static readonly Queue<MethodInfo> pending = new Queue<MethodInfo>();
        private static readonly List<(MethodInfo Method, LifeAnalysisResult Result)> deferredApplies = new();
        private static readonly HashSet<MethodInfo> queued = new HashSet<MethodInfo>();
        private static readonly Dictionary<Assembly, HashSet<MethodInfo>> candidates = new();
        private static readonly ConcurrentDictionary<MethodBase, int> guarded = new();
        private static readonly Dictionary<MethodBase, int> installed = new Dictionary<MethodBase, int>();
        private static readonly List<Entry> entries = new List<Entry>();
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
        public static int Pending => pending.Count;
        public static int Unreadable { get; private set; }
        public static int Rejected { get; private set; }
        public static long Prevented { get; private set; }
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

        private static bool IsExternalAssembly(Assembly assembly) => assembly != null
            && !assembly.IsDynamic
            && !InfrastructureAssemblies.Contains(assembly)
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
                using (var scope = NativeIlGuards.InstallScope(isolateFailures: true))
                {
                    if (policyChanged)
                    {
                        lastFieldGuardPolicyKey = policyKey;
                        GeneratedMethodBoundary.Invalidate();
                        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                            ScanFieldGuards(assembly, policyKey, false, harmonyPatched);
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
            var callTokenCache = peModule != null ? new Dictionary<int, (bool Interesting, bool Failed)>() : null;
            var references = new LifeIlReader();
            foreach (Type type in types)
            {
                if (!IsExternalCodeType(type)) continue;
                foreach (MethodInfo method in StartupMetadataIndex.DeclaredMethods(type, unavailable))
                {
                    try
                    {
                        FieldReferenceWriterGuard.Discover(method, types);
                        MethodInfo capturedMethod = method;
                        if (!FieldReferenceGetterGuard.DiscoverWithReader(method, references, policyKey, error =>
                        {
                            scan.ReadyPolicy = null;
                            incompleteFieldGuards.Add(assembly);
                            LifeDiscoveryMetadata.Report(capturedMethod, error);
                        }, peModule, callTokenCache, harmonyPatched)) complete = false;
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
                if (assembly.IsDynamic || InfrastructureAssemblies.Contains(assembly) || assembly == typeof(Pawn).Assembly) continue;
                if (!candidates.TryGetValue(assembly, out var methods)) candidates.Add(assembly, methods = new());
                else if (!retry) continue;
                bool complete = true;
                Action unavailable = () => complete = false;
                Type[] types = StartupMetadataIndex.Types(assembly, unavailable);
                foreach (Type type in types)
                {
                    if (type == null || !LifeResourceEvidence.IsCustom(type) || type.IsValueType) continue;
                    foreach (MethodInfo method in StartupMetadataIndex.DeclaredMethods(type, unavailable))
                    {
                        if (LifeRetirementRecipient.Candidate(method) && !PatchProvenance.IsReplacement(method)
                            && methods.Add(method) && queued.Add(method))
                        { pending.Enqueue(method); pendingChanged = true; }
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
            if (pending.Count == 0 || !pendingChanged && lastPublication == coordinator.Published) return;
            pendingChanged = false; lastPublication = coordinator.Published;
            int queuedCount = pending.Count;
            using (var scope = NativeIlGuards.InstallScope(isolateFailures: true))
            {
                for (int i = 0; i < queuedCount; i++)
                    AnalyzeNext();
                scope.Commit();
            }
        }
        internal static void RequestAllPending()
        {
            if (pending.Count == 0) return;
            int count = pending.Count;
            for (int i = 0; i < count; i++)
            {
                MethodInfo method = pending.Dequeue();
                var key = new LifeAnalysisKey(LifeAnalysisKind.Retirement, method);
                if (LifeAnalysisCoordinator.Shared.Find(key) != null || LifeAnalysisCoordinator.Shared.Request(key))
                    pending.Enqueue(method);
                else { queued.Remove(method); Rejected++; }
            }
        }
        internal static int DrainReady(bool deferInstall = false)
        {
            int count = pending.Count;
            if (count == 0) return 0;
            int drained = 0;
            for (int i = 0; i < count; i++)
            {
                MethodInfo method = pending.Dequeue();
                var key = new LifeAnalysisKey(LifeAnalysisKind.Retirement, method);
                LifeAnalysisResult result = LifeAnalysisCoordinator.Shared.Find(key);
                if (result == null)
                {
                    pending.Enqueue(method);
                    continue;
                }
                if (deferInstall && RequiresDeferredInstall(result))
                {
                    queued.Remove(method);
                    deferredApplies.Add((method, result));
                    if (deferredApplies.Count >= 256) FlushDeferredInstalls();
                }
                else ApplyResult(method, result);
                drained++;
            }
            return drained;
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
            MethodInfo method = pending.Dequeue();
            var key = new LifeAnalysisKey(LifeAnalysisKind.Retirement, method);
            LifeAnalysisResult result = LifeAnalysisCoordinator.Shared.Find(key);
            if (result == null)
            {
                if (!LifeAnalysisCoordinator.Shared.Request(key)) { queued.Remove(method); Rejected++; return; }
                pending.Enqueue(method);
                return;
            }
            ApplyResult(method, result);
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
                    NativeIlGuards.RegisterTransform(method, typeof(LifeRetirementGuard).FullName, NativeIlGuards.GateOrder,
                        body => IndependentIl.Guard(method, body, gate, new[] { argument }, tag, deniedResult,
                            method.ReturnType == typeof(bool) ? deniedBoolean : null));
                    installed[method] = id;
                    if (NativeIlGuards.InInstallScope)
                    {
                        int capturedId = id;
                        bool capturedKnown = known;
                        NativeIlGuards.OnDeferredFailure(method, _error =>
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
                            Rejected++;
                        });
                    }
                }
                entries[id].Recipient = recipient; entries[id].Target = target;
                entries[id].Active = true;
                guarded[method] = id;
            }
            catch (Exception)
            {
                guarded.TryRemove(method, out _);
                if (installed.TryGetValue(method, out int id)) entries[id].Active = false;
                Rejected++;
            }
        }
        internal static void QueueRefresh(MethodInfo root)
        {
            if (candidates.TryGetValue(root.Module.Assembly, out HashSet<MethodInfo> roots) && roots.Contains(root) && queued.Add(root))
            { pending.Enqueue(root); pendingChanged = true; }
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
