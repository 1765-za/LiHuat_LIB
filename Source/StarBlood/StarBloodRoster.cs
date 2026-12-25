using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.StarBlood
{
    internal sealed class StarBloodRoster
    {
        internal const int NoSubjectMode = 0;
        internal const int SingleSubjectMode = 1;
        internal const int AmbiguousMode = 2;
        private readonly StarBloodOwners owners = new StarBloodOwners();
        private volatile int hintMode = NoSubjectMode;
        private Pawn singlePawn;
        internal bool HasSubjects => owners.Engines.Count != 0;
        internal IReadOnlyList<StarBloodRules> ActiveEngines => owners.Engines;
        internal int HintMode => hintMode;
        internal Pawn SinglePawn => singlePawn;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal StarBloodRules Find(object target)
        {
            if (target == null) return null;
            int mode = hintMode;
            if (mode == NoSubjectMode) return null;
            if (mode == SingleSubjectMode && target is Pawn pawn && !ReferenceEquals(singlePawn, pawn)) return null;
            if (!HasSubjects || !owners.TryGetValue(target, out StarBloodRules engine)) return null;
            return engine;
        }

        internal void RefreshHint()
        {
            List<StarBloodRules> engines = owners.Engines;
            hintMode = AmbiguousMode;
            if (engines.Count == 0)
            {
                singlePawn = null;
                hintMode = NoSubjectMode;
            }
            else if (engines.Count == 1 && engines[0].Subject.Pawn is Pawn pawn)
            {
                singlePawn = pawn;
                hintMode = SingleSubjectMode;
            }
            else
            {
                singlePawn = null;
                hintMode = AmbiguousMode;
            }
            StarBloodRegistry.SyncHint(this);
        }

        internal void Register(StarBloodRules engine)
        {
            Pawn pawn = engine.Subject.Pawn;
            StarBloodRules previous = Find(pawn);
            if (previous != null) Remove(previous);
            owners.Engines.Add(engine);
            owners.Add(pawn, engine);
            owners.Add(engine.Anchor.Health, engine);
            owners.Add(engine.Anchor.Hediffs, engine);
            foreach (object owned in engine.Anchor.OwnedStructures)
                if (!owners.TryGetValue(owned, out _)) owners.Add(owned, engine);
            RefreshHint();
        }
        internal void Remove(StarBloodRules engine)
        {
            if (!owners.Engines.Remove(engine)) return;
            owners.Remove(engine.Subject.Pawn);
            owners.Remove(engine.Anchor.Health);
            owners.Remove(engine.Anchor.Hediffs);
            foreach (object owned in engine.Anchor.OwnedStructures) owners.Remove(owned);
            RefreshHint();
        }
        internal void Update()
        {
            List<StarBloodRules> engines = owners.Engines;
            for (int i = engines.Count - 1; i >= 0; i--) engines[i].Update();
        }
        internal void AcceptTransfers(Assembly scopeOwner)
        {
            foreach (StarBloodRules engine in owners.Engines)
                if (OperationScope.AuthorizesOwner(scopeOwner, engine.OwnerAssembly))
                    engine.Anchor.AcceptLocation();
        }

        internal Action CaptureDeveloperChanges(Pawn selected)
        {
            if (!DeveloperExecution.Active) return null;
            Action complete = null;
            foreach (StarBloodRules engine in owners.Engines)
                if (selected == null || engine.Subject.Pawn == selected) complete += engine.CaptureDeveloperChanges();
            return complete;
        }
    }
}
