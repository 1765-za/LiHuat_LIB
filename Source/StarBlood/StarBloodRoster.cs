using System;
using System.Collections.Generic;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.StarBlood
{
    internal sealed class StarBloodRoster
    {
        private readonly StarBloodOwners owners = new StarBloodOwners();
        internal bool HasSubjects => owners.Engines.Count != 0;
        internal StarBloodRules Find(object target) => target != null && HasSubjects && owners.TryGetValue(target, out StarBloodRules engine) ? engine : null;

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
        }
        internal void Remove(StarBloodRules engine)
        {
            if (!owners.Engines.Remove(engine)) return;
            owners.Remove(engine.Subject.Pawn);
            owners.Remove(engine.Anchor.Health);
            owners.Remove(engine.Anchor.Hediffs);
            foreach (object owned in engine.Anchor.OwnedStructures) owners.Remove(owned);
        }
        internal void Update()
        {
            List<StarBloodRules> engines = owners.Engines;
            for (int i = engines.Count - 1; i >= 0; i--) engines[i].Update();
        }
        internal void AcceptTransfers()
        {
            foreach (StarBloodRules engine in owners.Engines) engine.Anchor.AcceptLocation();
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
