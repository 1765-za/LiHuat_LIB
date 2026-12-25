using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    public static class RegenerationGuard
    {
        private sealed class Entry
        {
            internal MethodInfo Method;
            internal RegenerationSource Source;
            internal MapSpawnSource Factory;
            internal RegenerationKind Kind;
            internal bool Active, TrackSource, CheckMap, CreatesPawn, InPlaceRecovery;
        }
        private static readonly HashSet<Assembly> examined = new HashSet<Assembly>();
        private static readonly Queue<Entry> unrequested = new Queue<Entry>();
        private static readonly Queue<Entry> ready = new Queue<Entry>();
        private static readonly List<(Entry Entry, LifeAnalysisResult Result, bool CheckMap, bool TrackSource)> deferredApplies = new();
        private static readonly HashSet<MethodInfo> queued = new HashSet<MethodInfo>();
        private static readonly Dictionary<MethodInfo, Entry> candidates = new Dictionary<MethodInfo, Entry>();
        private static readonly Dictionary<MethodInfo, int> installed = new Dictionary<MethodInfo, int>();
        private static readonly List<Entry> entries = new List<Entry>();
        private static readonly List<string> installFailures = new();
        private static int lastPublication = -1;
        private static bool pendingChanged;
        public static int Installed => installed.Count;
        public static int Pending => queued.Count;
        public static int Rejected { get; private set; }
        public static int InstallFailureCount { get; private set; }
        internal static IReadOnlyList<string> InstallFailures => installFailures;
        public static int Unreadable { get; private set; }
        public static long AmbiguousSources { get; private set; }
        public static long DeniedFactories { get; private set; }

        private static void RecordInstallFailure(MethodInfo method, Exception error)
        {
            Rejected++;
            InstallFailureCount++;
            string reason = (error?.GetType().Name ?? "Error") + ": " + (error?.Message ?? "");
            string detail = "RegenerationGuard: " + (method?.DeclaringType?.FullName ?? "<method>") + "." + (method?.Name ?? "?")
                + " (" + reason + ")";
            if (installFailures.Count < 32) installFailures.Add(detail);
            LibraryPreparation.RecordInstallFailure("RegenerationGuard", method, reason);
            Log.Warning("[LihuatLib.Regeneration] Admission was not installed for " + method + ": " + (error?.GetType().Name ?? "Error"));
        }
        internal static bool Active(MethodInfo method) => candidates.TryGetValue(method, out Entry entry) && entry.Active;
        internal static void Discover()
        {
            if (!LihuatLib.Configuration.HighMechanismPolicy.Scanning) return;
            if (!LibraryCapabilities.Has(LibraryCapability.Regeneration)) return;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic || InfrastructureAssemblies.Contains(assembly)
                    || NuclearModeBoundary.IsNeutralized(assembly)
                    || assembly == typeof(Pawn).Assembly || !examined.Add(assembly)) continue;
                Type[] types = StartupMetadataIndex.Types(assembly);
                foreach (Type type in types)
                {
                    if (type == null || type.IsGenericType || type.IsValueType || !LifeResourceEvidence.IsCustom(type)) continue;
                    foreach (MethodInfo raw in StartupMetadataIndex.DeclaredMethods(type))
                    {
                        if (PatchProvenance.IsReplacement(raw)) continue;
                        MethodInfo method = MethodIdentity.Declaration(raw);
                        if (method == null) continue;
                        if (LifeIlReader.HasMetadataBody(method)) SerializedPawnReconstruction.Discover(method);
                        if (!LifeIlReader.HasMetadataBody(method) || method.IsSpecialName || method.ContainsGenericParameters
                            || !SupportsResult(method.ReturnType)) continue;
                        RegenerationSource source;
                        try { source = RegenerationSource.Find(method); }
                        catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error))
                        {
                            LifeDiscoveryMetadata.Report(method, error);
                            continue;
                        }
                        MapSpawnSource factory = MapSpawnSource.Find(method);
                        if (source == null && factory == null) continue;
                        if (candidates.ContainsKey(method)) continue;
                        var entry = new Entry { Method = method, Source = source, Factory = factory };
                        candidates.Add(method, entry); queued.Add(method); unrequested.Enqueue(entry); pendingChanged = true;
                    }
                }
            }
        }
        internal static bool SupportsResult(Type type) => type == typeof(void) || typeof(Thing).IsAssignableFrom(type)
            || type.IsEnum || type == typeof(bool) || type == typeof(byte) || type == typeof(sbyte)
            || type == typeof(short) || type == typeof(ushort) || type == typeof(int) || type == typeof(uint)
            || type == typeof(long) || type == typeof(ulong);
        internal static void RequestAllPending()
        {
            while (unrequested.Count > 0)
            {
                Entry entry = unrequested.Dequeue();
                if (!queued.Contains(entry.Method)) continue;
                var key = new LifeAnalysisKey(LifeAnalysisKind.Regeneration, entry.Method);
                if (LifeAnalysisCoordinator.Shared.Find(key) != null)
                    ready.Enqueue(entry);
                else if (!LifeAnalysisCoordinator.Shared.Request(key))
                { queued.Remove(entry.Method); Rejected++; }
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
            while (coordinator.TryDequeueReady(LifeAnalysisKind.Regeneration, out MethodInfo method))
            {
                if (candidates.TryGetValue(method, out Entry entry) && TryConsumeReady(entry, coordinator, deferInstall))
                    drained++;
            }
            if (queued.Count > 0 && unrequested.Count == 0 && ready.Count == 0 && coordinator.Pending == 0)
            {
                foreach (MethodInfo method in queued.ToArray())
                {
                    if (!candidates.TryGetValue(method, out Entry entry)) { queued.Remove(method); drained++; continue; }
                    if (TryConsumeReady(entry, coordinator, deferInstall)) drained++;
                    else if (!coordinator.Request(new LifeAnalysisKey(LifeAnalysisKind.Regeneration, entry.Method)))
                    { queued.Remove(method); Rejected++; drained++; }
                }
            }
            return drained;
        }
        private static bool TryConsumeReady(Entry entry, LifeAnalysisCoordinator coordinator, bool deferInstall)
        {
            if (!queued.Contains(entry.Method)) return false;
            LifeAnalysisResult result = coordinator.Find(new LifeAnalysisKey(LifeAnalysisKind.Regeneration, entry.Method));
            if (result == null) return false;
            EvaluateResult(entry, result, out bool checkMap, out bool trackSource);
            if (deferInstall && (checkMap || trackSource))
            {
                queued.Remove(entry.Method);
                deferredApplies.Add((entry, result, checkMap, trackSource));
                if (deferredApplies.Count >= 256) FlushDeferredInstalls();
            }
            else ApplyResult(entry, result, checkMap, trackSource);
            return true;
        }
        private static void EvaluateResult(Entry entry, LifeAnalysisResult result, out bool checkMap, out bool trackSource)
        {
            var evidence = (RegenerationEvidence)result.Regeneration;
            checkMap = entry.Factory != null && entry.Factory.Proven(entry.Method, evidence, checkDirectWhenZero: result.Limited != 0);
            trackSource = entry.Source != null
                && RegenerationAnalysis.Proven(evidence, entry.Source.Snapshot, entry.Source.RecordedIdentity, entry.Source.ControllerSlot);
        }
        internal static void FlushDeferredInstalls()
        {
            if (deferredApplies.Count == 0) return;
            var batch = deferredApplies.ToArray();
            deferredApplies.Clear();
            var latest = new Dictionary<MethodInfo, int>(batch.Length);
            for (int i = 0; i < batch.Length; i++) latest[batch[i].Entry.Method] = i;
            using (var scope = NativeIlGuards.InstallScope(isolateFailures: true))
            {
                for (int i = 0; i < batch.Length; i++)
                {
                    MethodInfo method = batch[i].Entry.Method;
                    if (latest[method] != i || queued.Contains(method)) continue;
                    LifeAnalysisResult current = LifeAnalysisCoordinator.Shared.Find(new LifeAnalysisKey(LifeAnalysisKind.Regeneration, method));
                    if (!ReferenceEquals(current, batch[i].Result)) continue;
                    ApplyResult(batch[i].Entry, batch[i].Result, batch[i].CheckMap, batch[i].TrackSource);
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
            while (coordinator.TryDequeueReady(LifeAnalysisKind.Regeneration, out MethodInfo method))
            {
                if (candidates.TryGetValue(method, out Entry entry) && TryConsumeReady(entry, coordinator, false)) return;
            }
        }
        private static void ApplyResult(Entry entry, LifeAnalysisResult result, bool checkMap, bool trackSource)
        {
            queued.Remove(entry.Method);
            Unreadable += result.Unreadable;
            entry.Kind = ((RegenerationEvidence)result.Regeneration & RegenerationEvidence.Generation) != 0
                ? RegenerationKind.Replacement : RegenerationKind.Resurrection;
            entry.CreatesPawn = ((RegenerationEvidence)result.Regeneration & RegenerationEvidence.Generation) != 0;
            entry.CheckMap = checkMap;
            entry.TrackSource = trackSource;
            entry.InPlaceRecovery = entry.Source != null && ((RegenerationEvidence)result.Regeneration & RegenerationEvidence.InPlaceRecovery) != 0;
            entry.Active = entry.CheckMap || entry.TrackSource || entry.InPlaceRecovery;
            if (entry.TrackSource && entry.Source.Snapshot)
            {
                if (!entry.Source.RecordedIdentity && !entry.Source.ControllerSlot) RegenerationSupplyGuard.Register(entry.Method, result.Supplies);
                RegenerationRecordScribe.Register(entry.Source);
            }
            if (!entry.Active || installed.ContainsKey(entry.Method)) return;
            try
            {
                Action recovered = LibraryPreparation.BeginInstallRetry(nameof(RegenerationGuard), entry.Method);
                int id = entries.Count; entries.Add(entry);
                NativeIlGuards.RegisterTransform(entry.Method, "lihuat.lib.regeneration", 1500,
                    body => RegenerationEmitter.Wrap(entry.Method, body, id, entry.Source?.Argument ?? -1, entry.Factory?.Argument ?? -1));
                installed.Add(entry.Method, id);
                if (NativeIlGuards.InInstallScope)
                {
                    NativeIlGuards.OnDeferredFailure(entry.Method, e =>
                    {
                        entry.Active = false;
                        installed.Remove(entry.Method);
                        RecordInstallFailure(entry.Method, e);
                    });
                }
                NativeIlGuards.OnScopeCommitted(recovered);
            }
            catch (Exception e) { entry.Active = false; RecordInstallFailure(entry.Method, e); }
        }
        internal static void QueueRefresh(MethodInfo root)
        {
            root = MethodIdentity.Declaration(root);
            if (root != null && candidates.TryGetValue(root, out Entry entry) && queued.Add(root))
            { unrequested.Enqueue(entry); pendingChanged = true; }
        }
        internal static void Update()
        {
            if (!LihuatLib.Configuration.HighMechanismPolicy.Scanning) return;
            if (queued.Count == 0 || !pendingChanged && lastPublication == LifeAnalysisCoordinator.Shared.Published) return;
            pendingChanged = false; lastPublication = LifeAnalysisCoordinator.Shared.Published;
            RequestAllPending();
            using (var scope = NativeIlGuards.InstallScope(isolateFailures: true))
            {
                DrainReady(deferInstall: false);
                scope.Commit();
            }
        }
        internal static bool Begin(int id, object value, Map map, out RegenerationFlow.Scope scope)
        {
            scope = default;
            Entry entry = entries[id];
            if (!entry.Active || LihuatGame.Current == null) return true;
            if (entry.CreatesPawn && !LihuatGame.Current.Lifecycle.AllowsGeneration())
            {
                DeniedFactories++;
                return false;
            }
            if (entry.CheckMap && !LihuatGame.Current.Domains.AllowsSpawn(null, map))
            {
                DeniedFactories++;
                return false;
            }
            if (entry.InPlaceRecovery && value is Pawn pawn && PawnLife.Dead(pawn)
                && LihuatGame.Current.Lifecycle.DeniesDirectRegistration(pawn)) return false;
            if (!entry.TrackSource) return true;
            Pawn source = entry.Source.Resolve(value);
            if (entry.Source.Snapshot)
                return LihuatGame.Current.Regeneration.BeginRecord(
                    entry.Source.Record(value), source, entry.Source.Identity(value), entry.Kind, out scope,
                    entry.Source.ControllerSlot ? entry.Source.Resolve : null);
            if (source == null) { AmbiguousSources++; return true; }
            return LihuatGame.Current.Regeneration.Begin(source, entry.Kind, out scope);
        }
        internal static void End(RegenerationFlow.Scope scope) => scope.Dispose();
        internal static void ThrowIfFactoryCancelling(int id)
        {
            Entry entry = entries[id];
            if (entry.CreatesPawn || entry.CheckMap)
                PawnGenerationBoundary.ThrowIfCancelling();
        }
    }
}
