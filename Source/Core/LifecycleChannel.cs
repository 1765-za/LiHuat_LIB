using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using LihuatLib.StarBlood;
using Verse;
using RimWorld;
using Verse.AI.Group;

namespace LihuatLib.Core
{
    public enum DestructiveEntry { Kill, SetDead, ShouldBeDead, Destroy, Discard, DeSpawn, WorldGC }
    public sealed class LifecycleHandler
    {
        public string Id;
        public int Order;
        public Func<Pawn, DestructiveEntry, bool> Block;
        public Func<Thing, DestructiveEntry, bool> BlockThing;
        public Func<Thing, FieldInfo[], bool> BlocksGeneratedMutation;
        public Func<Pawn, bool> BlocksComponentRemoval;
        public Action<Pawn, DestructiveEntry> Preparing;
        public Action<Pawn, DestructiveEntry> Completed;
        public Func<Pawn, bool> AllowsRestore;
        public Func<Pawn, bool> AllowsForcedUnspawn;
        public Func<Pawn, bool> AllowsRegistration;
        public Func<Pawn, bool> DeniesDirectRegistration;
        public Func<Pawn, Map, IntVec3, bool> AllowsMovement;
        public Func<Pawn, ThingDef, IntVec3, Ability, bool> AllowsFlight;
        public Func<Pawn, Hediff, bool> AllowsHediffInsertion;
        public Func<bool> AllowsGeneration;
        public Action<Pawn> Restored;
        public Func<RegenerationOrigin, bool> AllowsRegeneration;
        public Func<Pawn, bool> AllowsErasureObservers;
        public Action<Pawn> Generated;
        public Action<Pawn> Registered;
        public Action<Pawn, Faction, Map> Kidnapped;
        public Func<Pawn, Lord, bool> AllowsLord;
        public Func<Pawn, bool> BeforeWorldDeparture;
        public Func<Pawn, Action> CaptureDeveloperChanges;
        public Func<Map, bool> BlocksMapRemoval;
        public Action<Map> MapRemoving;
        public Action<Map, bool> MapRemovalFinished;
        internal LifecycleHandler Copy(string id)
        {
            var copy = (LifecycleHandler)MemberwiseClone();
            copy.Id = id;
            return copy;
        }
    }
    public sealed class LifecycleChannel
    {
        private readonly GenerationAdmission admission;
        internal LifecycleChannel(GenerationAdmission admission) { this.admission = admission; }
        private readonly OrderedHandlers<LifecycleHandler> handlers = new(h => h.Id, h => h.Order);
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Register(LifecycleHandler handler)
        {
            if (!InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()))
                throw new InvalidOperationException("Lifecycle registration requires infrastructure authority.");
            LibraryCapabilities.Require(LibraryCapability.Lifecycle);
            if (handler == null || string.IsNullOrWhiteSpace(handler.Id)) throw new ArgumentException("Lifecycle registration requires an identity.");
            handlers.Register(handler);
        }
        internal void Unregister(LifecycleHandler handler) => handlers.Remove(handler);
        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool Block(Pawn pawn, DestructiveEntry entry)
        {
            if (!InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()))
                throw new InvalidOperationException("Lifecycle decisions require infrastructure authority.");
            return Blocks(pawn, entry);
        }
        internal bool Blocks(Pawn pawn, DestructiveEntry entry)
        {
            if (pawn == null || OperationScope.Terminates(pawn)) return false;
            if (DeveloperExecution.Allows(pawn)) return false;
            if (entry != DestructiveEntry.DeSpawn && entry != DestructiveEntry.WorldGC && StarBloodRegistry.For(pawn)?.BeforeDeath(pawn) == true) return true;
            foreach (LifecycleHandler handler in handlers.Items) if (handler.Block?.Invoke(pawn, entry) == true) return true;
            return false;
        }
        internal bool Before(Pawn pawn, DestructiveEntry entry)
        {
            if (Blocks(pawn, entry))
            {
                if (entry != DestructiveEntry.ShouldBeDead && entry != DestructiveEntry.WorldGC)
                    Mechanisms.TransformationSpawnGuard.NoteBlockedRemoval(pawn);
                return false;
            }
            foreach (LifecycleHandler handler in handlers.Items) handler.Preparing?.Invoke(pawn, entry);
            return true;
        }
        internal bool BeforeThing(Thing thing, DestructiveEntry entry)
        {
            if (thing == null || thing is Pawn || OperationScope.Terminates(thing) || DeveloperExecution.Allows(thing)) return true;
            foreach (LifecycleHandler handler in handlers.Items) if (handler.BlockThing?.Invoke(thing, entry) == true) return false;
            return true;
        }
        internal bool AllowsGeneratedMutation(Thing thing, FieldInfo[] fields)
        {
            if (thing == null || thing is Pawn || OperationScope.Terminates(thing)) return true;
            foreach (LifecycleHandler handler in handlers.Items) if (handler.BlocksGeneratedMutation?.Invoke(thing, fields) == true) return false;
            return true;
        }
        internal void After(Pawn pawn, DestructiveEntry entry)
        {
            foreach (LifecycleHandler handler in handlers.Items) handler.Completed?.Invoke(pawn, entry);
        }
        public bool AllowsComponentRemoval(Pawn pawn)
        {
            if (DeveloperExecution.Allows(pawn)) return true;
            foreach (LifecycleHandler handler in handlers.Items) if (handler.BlocksComponentRemoval?.Invoke(pawn) == true) return false;
            return true;
        }
        public bool AllowsRestore(Pawn pawn)
        {
            if (DeveloperExecution.Allows(pawn)) return true;
            if (!admission.AllowsRestore(pawn)) return false;
            foreach (LifecycleHandler handler in handlers.Items) if (handler.AllowsRestore?.Invoke(pawn) == false) return false;
            return true;
        }
        internal bool AllowsForcedUnspawn(Pawn pawn)
        {
            if (OperationScope.Terminates(pawn) || DeveloperExecution.Allows(pawn)) return true;
            foreach (LifecycleHandler handler in handlers.Items) if (handler.AllowsForcedUnspawn?.Invoke(pawn) == false) return false;
            return true;
        }
        public bool AllowsRegistration(Pawn pawn)
        {
            if (DeveloperExecution.Allows(pawn)) return true;
            if (!admission.AllowsArrival(pawn)) return false;
            foreach (LifecycleHandler handler in handlers.Items) if (handler.AllowsRegistration?.Invoke(pawn) == false) return false;
            return true;
        }
        internal bool DeniesDirectRegistration(Pawn pawn)
        {
            if (pawn == null || DeveloperExecution.Allows(pawn)) return false;
            foreach (LifecycleHandler handler in handlers.Items) if (handler.DeniesDirectRegistration?.Invoke(pawn) == true) return true;
            return false;
        }
        public bool AllowsGeneration()
        {
            if (DeveloperExecution.AllowsGlobalActions) return true;
            if (!admission.AllowsGeneration) return false;
            foreach (LifecycleHandler handler in handlers.Items) if (handler.AllowsGeneration?.Invoke() == false) return false;
            return true;
        }
        public bool AllowsMovement(Pawn pawn, Map map, IntVec3 cell)
        {
            if (pawn == null || DeveloperExecution.Allows(pawn)) return true;
            foreach (LifecycleHandler handler in handlers.Items)
                if (handler.AllowsMovement?.Invoke(pawn, map, cell) == false) return false;
            return true;
        }
        public bool AllowsFlight(Pawn pawn, ThingDef flyingDef, IntVec3 destination, Ability triggeringAbility)
        {
            if (pawn == null || DeveloperExecution.Allows(pawn)) return true;
            foreach (LifecycleHandler handler in handlers.Items)
                if (handler.AllowsFlight?.Invoke(pawn, flyingDef, destination, triggeringAbility) == false) return false;
            return true;
        }
        internal bool AllowsHediffInsertion(Pawn pawn, Hediff value)
        {
            foreach (LifecycleHandler handler in handlers.Items)
                if (handler.AllowsHediffInsertion?.Invoke(pawn, value) == false) return false;
            return true;
        }
        public bool AllowsRegeneration(RegenerationOrigin origin)
        {
            if (origin.Kind == RegenerationKind.Resurrection && DeveloperExecution.Allows(origin.Source)) return true;
            foreach (LifecycleHandler handler in handlers.Items) if (handler.AllowsRegeneration?.Invoke(origin) == false) return false;
            return true;
        }
        public bool AllowsErasureObservers(Pawn pawn)
        {
            foreach (LifecycleHandler handler in handlers.Items) if (handler.AllowsErasureObservers?.Invoke(pawn) == false) return false;
            return true;
        }
        public void Generated(Pawn pawn) { foreach (LifecycleHandler handler in handlers.Items) handler.Generated?.Invoke(pawn); }
        public void Registered(Pawn pawn)
        {
            admission.Registered(pawn);
            foreach (LifecycleHandler handler in handlers.Items) handler.Registered?.Invoke(pawn);
        }
        internal void Kidnapped(Pawn pawn, Faction captor, Map source)
        {
            foreach (LifecycleHandler handler in handlers.Items) handler.Kidnapped?.Invoke(pawn, captor, source);
        }
        public bool AllowsLord(Pawn pawn, Lord lord)
        {
            if (DeveloperExecution.Allows(pawn)) return true;
            foreach (LifecycleHandler handler in handlers.Items) if (handler.AllowsLord?.Invoke(pawn, lord) == false) return false;
            return true;
        }
        internal bool BeforeWorldDeparture(Pawn pawn)
        {
            if (DeveloperExecution.Allows(pawn)) return true;
            foreach (LifecycleHandler handler in handlers.Items) if (handler.BeforeWorldDeparture?.Invoke(pawn) == false) return false;
            return true;
        }
        internal bool BeforeMapRemoval(Map map)
        {
            foreach (LifecycleHandler handler in handlers.Items) if (handler.BlocksMapRemoval?.Invoke(map) == true) return false;
            foreach (LifecycleHandler handler in handlers.Items) handler.MapRemoving?.Invoke(map);
            return true;
        }
        internal void AfterMapRemoval(Map map, bool removed)
        {
            foreach (LifecycleHandler handler in handlers.Items) handler.MapRemovalFinished?.Invoke(map, removed);
        }
        internal void Restored(Pawn pawn)
        {
            if (!PawnLife.Dead(pawn)) StarBloodRegistry.For(pawn)?.AcceptRestoration();
            foreach (LifecycleHandler handler in handlers.Items) handler.Restored?.Invoke(pawn);
        }

        internal Action CaptureDeveloperChanges(Pawn pawn)
        {
            if (!DeveloperExecution.Active) return null;
            Action completion = null;
            foreach (LifecycleHandler handler in handlers.Items) completion += handler.CaptureDeveloperChanges?.Invoke(pawn);
            return completion;
        }
    }
}
