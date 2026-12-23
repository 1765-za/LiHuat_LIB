using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Verse;
using LihuatLib.Core;
using LihuatLib.Mechanisms;

namespace LihuatLib.StarBlood
{
    internal sealed class LifeCounterWatch
    {
        private readonly LifeResourceEvidence evidence;
        private readonly HashSet<Type> componentTypes = new HashSet<Type>();
        private readonly HashSet<MethodInfo> seen = new HashSet<MethodInfo>();
        private readonly HashSet<MethodInfo> pendingSet = new HashSet<MethodInfo>();
        private readonly Queue<MethodInfo> unrequested = new Queue<MethodInfo>();
        private int publishedCursor;
        private MethodInfo[] damageEntries;
        private Map map;
        private int nextDiscovery;
        private int lastFrame = -1;
        private int auditFrame = -1;
        private int assemblyRevision;
        private int lastPublication = -1;
        private bool pendingChanged;
        public int Analyzed { get; private set; }
        public int Pending => pendingSet.Count;
        private readonly Func<int> now;
        public LifeCounterWatch(LifeResourceEvidence evidence, Func<int> now)
        { this.evidence = evidence; this.now = now; }

        public void Initialize(Pawn pawn)
        {
            Discover(pawn);
            auditFrame = UnityEngine.Time.frameCount + 120;
            assemblyRevision = LifeMethodRevisions.AssemblyRevision;
            while (unrequested.Count > 0 && LifeResourceEvidence.CounterPrepared(unrequested.Peek()))
            {
                MethodInfo method = unrequested.Dequeue();
                if (!pendingSet.Contains(method)) continue;
                if (evidence.TryInspectCounterMethod(method, out MethodInfo[] nested))
                {
                    pendingSet.Remove(method);
                    foreach (MethodInfo item in nested) Enqueue(item);
                    Analyzed++;
                }
            }
        }

        internal void DiscoverLoadedTypes()
        {
            foreach (Type type in GenTypes.AllTypes)
                if (typeof(GameComponent).IsAssignableFrom(type) || typeof(MapComponent).IsAssignableFrom(type)
                    || typeof(RimWorld.Planet.WorldComponent).IsAssignableFrom(type)) Component(type);
            DiscoverDamageEntries();
            foreach (Type type in typeof(DamageWorker).AllSubclassesNonAbstract())
                DamageEntry(LifeAnalysisCoordinator.Shared.DamageEntries.Worker(type));
        }

        public void Update(Pawn pawn)
        {
            if (pawn == null) return;
            int frame = UnityEngine.Time.frameCount;
            if (lastFrame == frame) return;
            lastFrame = frame;
            bool newAssemblies = assemblyRevision != LifeMethodRevisions.AssemblyRevision;
            if (newAssemblies)
            {
                assemblyRevision = LifeMethodRevisions.AssemblyRevision;
                LifeRetirementGuard.Discover();
                LifeAvailabilityGuard.Discover();
                Discover(pawn);
            }
            bool movedToAnotherMap = map != pawn.MapHeld;
            if (movedToAnotherMap || newAssemblies) auditFrame = frame + 120;
            if (movedToAnotherMap || now() >= nextDiscovery) Discover(pawn);
            if (!StarBloodScanPolicy.CacheOnly)
            {
                if (auditFrame >= 0 && frame >= auditFrame) { LifeMethodRevisions.Request(); auditFrame = -1; }
                LifeMethodRevisions.Update();
            }
            if (pendingSet.Count != 0 && (pendingChanged || lastPublication != LifeAnalysisCoordinator.Shared.Published))
            {
                pendingChanged = false; lastPublication = LifeAnalysisCoordinator.Shared.Published;
                DrainRuntime();
            }
        }

        private void Discover(Pawn pawn)
        {
            map = pawn?.MapHeld;
            nextDiscovery = now() + 600;
            if (Current.Game != null) foreach (GameComponent component in Current.Game.components) Component(component.GetType());
            if (Find.World != null) foreach (RimWorld.Planet.WorldComponent component in Find.World.components) Component(component.GetType());
            if (map != null) foreach (MapComponent component in map.components) Component(component.GetType());
            DiscoverDamageEntries();
        }

        private void DiscoverDamageEntries()
        {
            MethodInfo[] current = LifeAnalysisCoordinator.Shared.DamageEntries.CaptureCandidates();
            if (ReferenceEquals(current, damageEntries)) return;
            damageEntries = current;
            foreach (MethodInfo method in current) Enqueue(method);
        }

        private void Component(Type type)
        {
            if (!LifeResourceEvidence.IsCustom(type) || !componentTypes.Add(type)) return;
            foreach (MethodInfo method in LifeDiscoveryMetadata.Methods(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (method.IsVirtual && (method.Name.EndsWith("ComponentTick", StringComparison.Ordinal)
                    || method.Name.EndsWith("ComponentUpdate", StringComparison.Ordinal))) Enqueue(method);
        }

        private void DamageEntry(MethodInfo method)
        {
            if (method == null) return;
            foreach (MethodInfo candidate in LifeAnalysisCoordinator.Shared.DamageEntries.Read(method)) Enqueue(candidate);
        }

        private void Enqueue(MethodInfo method)
        {
            if (method == null || method.IsAbstract || method.ContainsGenericParameters) return;
            method = MethodIdentity.Declaration(method);
            if (method == null || !LifeResourceEvidence.IsCustom(method.DeclaringType) || !seen.Add(method)) return;
            pendingSet.Add(method);
            unrequested.Enqueue(method);
            pendingChanged = true;
        }

        private void DrainRuntime()
        {
            var snapshot = new List<MethodInfo>(pendingSet);
            unrequested.Clear();
            for (int i = 0; i < snapshot.Count; i++)
            {
                MethodInfo method = snapshot[i];
                if (!pendingSet.Contains(method)) continue;
                if (!evidence.TryInspectCounterMethod(method, out MethodInfo[] nested)) continue;
                pendingSet.Remove(method);
                for (int n = 0; n < nested.Length; n++) Enqueue(nested[n]);
                Analyzed++;
            }
        }

        internal int DrainReady()
        {
            if (pendingSet.Count == 0) return 0;
            if (LifeAnalysisPreparation.AnalysisFinished)
            {
                int before = Analyzed;
                DrainRuntime();
                return Analyzed - before;
            }
            LifeAnalysisCoordinator coordinator = LifeAnalysisCoordinator.Shared;
            int drained = 0;
            while (true)
            {
                bool progressed = false;
                while (unrequested.Count > 0)
                {
                    MethodInfo method = unrequested.Dequeue();
                    if (!pendingSet.Contains(method)) continue;
                    if (evidence.TryInspectCounterMethod(method, out MethodInfo[] nested))
                    {
                        pendingSet.Remove(method);
                        for (int i = 0; i < nested.Length; i++) Enqueue(nested[i]);
                        Analyzed++;
                        drained++;
                        progressed = true;
                    }
                }
                if (coordinator != null)
                {
                    IReadOnlyList<MethodInfo> ready = coordinator.PublishedCounters;
                    while (publishedCursor < ready.Count)
                    {
                        MethodInfo method = ready[publishedCursor++];
                        if (!pendingSet.Contains(method)) continue;
                        if (evidence.TryInspectCounterMethod(method, out MethodInfo[] nested))
                        {
                            pendingSet.Remove(method);
                            for (int i = 0; i < nested.Length; i++) Enqueue(nested[i]);
                            Analyzed++;
                            drained++;
                            progressed = true;
                        }
                    }
                }
                if (pendingSet.Count > 0 && unrequested.Count == 0 && (coordinator == null || coordinator.Pending == 0))
                {
                    int before = Analyzed;
                    DrainRuntime();
                    int recovered = Analyzed - before;
                    drained += recovered;
                    if (recovered > 0) progressed = true;
                }
                if (!progressed || unrequested.Count == 0) break;
            }
            return drained;
        }
    }
}
