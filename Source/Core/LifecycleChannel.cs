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
        internal Assembly OwnerAssembly;
        internal bool IsInfrastructure;
        internal bool Sealed;
        internal LifecycleHandler Copy(string id)
        {
            var copy = (LifecycleHandler)MemberwiseClone();
            copy.Id = id;
            copy.OwnerAssembly = null;
            copy.IsInfrastructure = false;
            copy.Sealed = false;
            return copy;
        }
    }
    public sealed class LifecycleChannel
    {
        private readonly struct BlockEntry
        {
            internal readonly Func<Pawn, DestructiveEntry, bool> Callback;
            internal readonly Assembly Owner;
            internal readonly bool IsInfrastructure;
            internal BlockEntry(Func<Pawn, DestructiveEntry, bool> callback, Assembly owner, bool isInfrastructure)
            {
                Callback = callback;
                Owner = owner;
                IsInfrastructure = isInfrastructure;
            }
        }
        private readonly struct HediffInsertionEntry
        {
            internal readonly Func<Pawn, Hediff, bool> Callback;
            internal readonly bool IsInfrastructure;
            internal HediffInsertionEntry(Func<Pawn, Hediff, bool> callback, bool isInfrastructure)
            {
                Callback = callback;
                IsInfrastructure = isInfrastructure;
            }
        }
        private readonly struct GuardedEntry<T> where T : class
        {
            internal readonly T Callback;
            internal readonly bool IsInfrastructure;
            internal GuardedEntry(T callback, bool isInfrastructure)
            {
                Callback = callback;
                IsInfrastructure = isInfrastructure;
            }
        }
        private readonly GenerationAdmission admission;
        internal LifecycleChannel(GenerationAdmission admission) { this.admission = admission; }
        private readonly OrderedHandlers<LifecycleHandler> handlers = new(h => h.Id, h => h.Order);
        private BlockEntry[] blockHandlers = Array.Empty<BlockEntry>();
        private GuardedEntry<Func<Thing, DestructiveEntry, bool>>[] blockThingHandlers = Array.Empty<GuardedEntry<Func<Thing, DestructiveEntry, bool>>>();
        private Action<Pawn, DestructiveEntry>[] preparingHandlers = Array.Empty<Action<Pawn, DestructiveEntry>>();
        private Action<Pawn, DestructiveEntry>[] completedHandlers = Array.Empty<Action<Pawn, DestructiveEntry>>();
        private GuardedEntry<Func<Pawn, bool>>[] allowsRegistrationHandlers = Array.Empty<GuardedEntry<Func<Pawn, bool>>>();
        private GuardedEntry<Func<Pawn, bool>>[] deniesDirectRegistrationHandlers = Array.Empty<GuardedEntry<Func<Pawn, bool>>>();
        private GuardedEntry<Func<Pawn, Map, IntVec3, bool>>[] allowsMovementHandlers = Array.Empty<GuardedEntry<Func<Pawn, Map, IntVec3, bool>>>();
        private HediffInsertionEntry[] allowsHediffInsertionHandlers = Array.Empty<HediffInsertionEntry>();

        private void RebuildEventArrays()
        {
            LifecycleHandler[] items = handlers.Items;
            int blockCount = 0;
            int insertionCount = 0;
            for (int i = 0; i < items.Length; i++)
            {
                if (items[i].Block != null) blockCount++;
                if (items[i].AllowsHediffInsertion != null) insertionCount++;
            }
            if (blockCount == 0) blockHandlers = Array.Empty<BlockEntry>();
            else
            {
                var blocks = new BlockEntry[blockCount];
                int idx = 0;
                for (int i = 0; i < items.Length; i++)
                    if (items[i].Block != null)
                        blocks[idx++] = new BlockEntry(items[i].Block, items[i].OwnerAssembly, items[i].IsInfrastructure);
                blockHandlers = blocks;
            }
            if (insertionCount == 0) allowsHediffInsertionHandlers = Array.Empty<HediffInsertionEntry>();
            else
            {
                var insertions = new HediffInsertionEntry[insertionCount];
                int idx = 0;
                for (int i = 0; i < items.Length; i++)
                    if (items[i].AllowsHediffInsertion != null)
                        insertions[idx++] = new HediffInsertionEntry(items[i].AllowsHediffInsertion, items[i].IsInfrastructure);
                allowsHediffInsertionHandlers = insertions;
            }
            blockThingHandlers = SelectGuarded(items, static h => h.BlockThing);
            preparingHandlers = SelectNonNull(items, static h => h.Preparing);
            completedHandlers = SelectNonNull(items, static h => h.Completed);
            allowsRegistrationHandlers = SelectGuarded(items, static h => h.AllowsRegistration);
            deniesDirectRegistrationHandlers = SelectGuarded(items, static h => h.DeniesDirectRegistration);
            allowsMovementHandlers = SelectGuarded(items, static h => h.AllowsMovement);
        }

        private static GuardedEntry<T>[] SelectGuarded<T>(LifecycleHandler[] items, Func<LifecycleHandler, T> selector) where T : class
        {
            int count = 0;
            for (int i = 0; i < items.Length; i++) if (selector(items[i]) != null) count++;
            if (count == 0) return Array.Empty<GuardedEntry<T>>();
            var result = new GuardedEntry<T>[count];
            int idx = 0;
            for (int i = 0; i < items.Length; i++)
            {
                T value = selector(items[i]);
                if (value != null) result[idx++] = new GuardedEntry<T>(value, items[i].IsInfrastructure);
            }
            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsErasedPawn(Pawn pawn) =>
            pawn != null && (Mechanisms.ErasureObservers.Contains(pawn) || pawn.Discarded || pawn.markedForDiscard);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsProtectedSubject(Pawn pawn) =>
            pawn != null && StarBloodRegistry.For(pawn) != null;

        private static T[] SelectNonNull<T>(LifecycleHandler[] items, Func<LifecycleHandler, T> selector) where T : class
        {
            int count = 0;
            for (int i = 0; i < items.Length; i++) if (selector(items[i]) != null) count++;
            if (count == 0) return Array.Empty<T>();
            var result = new T[count];
            int idx = 0;
            for (int i = 0; i < items.Length; i++)
            {
                T value = selector(items[i]);
                if (value != null) result[idx++] = value;
            }
            return result;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Register(LifecycleHandler handler)
        {
            Assembly observed = Assembly.GetCallingAssembly();
            Assembly infraOwner = InfrastructureAssemblies.ResolveInfrastructureCaller(observed);
            Assembly owner = infraOwner ?? (observed != null && !observed.IsDynamic && ConsumerAssemblies.ContainsUnobserved(observed) ? observed : null);
            if (owner == null)
                throw new InvalidOperationException("Lifecycle registration requires infrastructure or library consumer authority.");
            RegisterCore(handler, owner, infraOwner != null);
        }

        internal void RegisterForOwner(LifecycleHandler handler, Assembly owner)
        {
            bool isInfra = owner != null && InfrastructureAssemblies.ContainsUnobserved(owner);
            RegisterCore(handler, owner, isInfra);
        }

        private void RegisterCore(LifecycleHandler handler, Assembly owner, bool isInfrastructure)
        {
            LibraryCapabilities.Require(LibraryCapability.Lifecycle);
            if (handler == null || string.IsNullOrWhiteSpace(handler.Id)) throw new ArgumentException("Lifecycle registration requires an identity.");
            handler.OwnerAssembly = owner;
            handler.IsInfrastructure = isInfrastructure;
            handler.Sealed = true;
            handlers.Register(handler);
            RebuildEventArrays();
        }
        internal void Unregister(LifecycleHandler handler) { handlers.Remove(handler); RebuildEventArrays(); }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool Block(Pawn pawn, DestructiveEntry entry)
        {
            if (!InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly()))
                throw new InvalidOperationException("Lifecycle decisions require infrastructure authority.");
            return BlocksInfrastructure(pawn, entry);
        }
        internal bool BlocksInfrastructure(Pawn pawn, DestructiveEntry entry)
        {
            if (pawn == null || OperationScope.HasLibraryTerminalIntent(pawn) || DeveloperExecution.Allows(pawn)) return false;
            if (entry != DestructiveEntry.DeSpawn && entry != DestructiveEntry.WorldGC && StarBloodRegistry.For(pawn)?.BeforeDeath(pawn) == true) return true;
            var list = blockHandlers;
            for (int i = 0; i < list.Length; i++)
            {
                if (!list[i].IsInfrastructure) continue;
                if (OperationScope.BypassesHandler(OperationKind.TerminalDeath, pawn, list[i].Owner, true)) continue;
                if (list[i].Callback(pawn, entry)) return true;
            }
            return false;
        }
        internal bool Blocks(Pawn pawn, DestructiveEntry entry)
        {
            if (pawn == null || OperationScope.HasLibraryTerminalIntent(pawn)) return false;
            if (DeveloperExecution.Allows(pawn)) return false;
            if (entry != DestructiveEntry.DeSpawn && entry != DestructiveEntry.WorldGC && StarBloodRegistry.For(pawn)?.BeforeDeath(pawn) == true) return true;
            bool bypassConsumers = OperationScope.HasInfrastructureScope(OperationKind.ControlledDamage, pawn) || IsErasedPawn(pawn);
            var list = blockHandlers;
            for (int i = 0; i < list.Length; i++)
            {
                if (!list[i].IsInfrastructure && bypassConsumers) continue;
                if (OperationScope.BypassesHandler(OperationKind.TerminalDeath, pawn, list[i].Owner, list[i].IsInfrastructure)) continue;
                if (list[i].Callback(pawn, entry)) return true;
            }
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
            var list = preparingHandlers;
            for (int i = 0; i < list.Length; i++) list[i](pawn, entry);
            return true;
        }
        internal bool BeforeThing(Thing thing, DestructiveEntry entry)
        {
            var list = blockThingHandlers;
            if (list.Length == 0 || thing == null || thing is Pawn || OperationScope.HasInfrastructureScope(OperationKind.TerminalDeath, thing) || DeveloperExecution.Allows(thing)) return true;
            bool bypassConsumers = thing is Corpse corpse && IsErasedPawn(corpse.InnerPawn);
            for (int i = 0; i < list.Length; i++)
            {
                if (!list[i].IsInfrastructure && bypassConsumers) continue;
                if (list[i].Callback(thing, entry)) return false;
            }
            return true;
        }
        internal bool AllowsGeneratedMutation(Thing thing, FieldInfo[] fields)
        {
            if (thing == null || thing is Pawn || OperationScope.HasInfrastructureScope(OperationKind.TerminalDeath, thing)) return true;
            bool bypassConsumers = thing is Corpse corpse && IsErasedPawn(corpse.InnerPawn);
            foreach (LifecycleHandler handler in handlers.Items)
            {
                if (!handler.IsInfrastructure && bypassConsumers) continue;
                if (handler.BlocksGeneratedMutation?.Invoke(thing, fields) == true) return false;
            }
            return true;
        }
        internal void After(Pawn pawn, DestructiveEntry entry)
        {
            var list = completedHandlers;
            for (int i = 0; i < list.Length; i++) list[i](pawn, entry);
        }
        public bool AllowsComponentRemoval(Pawn pawn)
        {
            if (DeveloperExecution.Allows(pawn)) return true;
            bool bypassConsumers = OperationScope.HasInfrastructureScope(OperationKind.TerminalDeath, pawn)
                || OperationScope.HasInfrastructureScope(OperationKind.ControlledDamage, pawn)
                || OperationScope.HasInfrastructureScope(OperationKind.Medical, pawn)
                || IsErasedPawn(pawn);
            foreach (LifecycleHandler handler in handlers.Items)
            {
                if (!handler.IsInfrastructure && bypassConsumers) continue;
                if (handler.BlocksComponentRemoval?.Invoke(pawn) == true) return false;
            }
            return true;
        }
        public bool AllowsRestore(Pawn pawn)
        {
            if (DeveloperExecution.Allows(pawn)) return true;
            if (!admission.AllowsRestore(pawn)) return false;
            bool bypassConsumers = IsProtectedSubject(pawn)
                || OperationScope.HasInfrastructureKind(OperationKind.Rebirth)
                || OperationScope.HasInfrastructureKind(OperationKind.Transfer)
                || OperationScope.HasInfrastructureScope(OperationKind.Medical, pawn);
            foreach (LifecycleHandler handler in handlers.Items)
            {
                if (!handler.IsInfrastructure && bypassConsumers) continue;
                if (handler.AllowsRestore?.Invoke(pawn) == false) return false;
            }
            return true;
        }
        internal bool AllowsForcedUnspawn(Pawn pawn)
        {
            if (OperationScope.HasInfrastructureScope(OperationKind.TerminalDeath, pawn) || DeveloperExecution.Allows(pawn)) return true;
            bool bypassConsumers = OperationScope.HasInfrastructureScope(OperationKind.ControlledDamage, pawn)
                || IsErasedPawn(pawn)
                || OperationScope.HasInfrastructureKind(OperationKind.Transfer)
                || OperationScope.HasInfrastructureKind(OperationKind.Rebirth);
            foreach (LifecycleHandler handler in handlers.Items)
            {
                if (!handler.IsInfrastructure && bypassConsumers) continue;
                if (handler.AllowsForcedUnspawn?.Invoke(pawn) == false) return false;
            }
            return true;
        }
        public bool AllowsRegistration(Pawn pawn)
        {
            if (DeveloperExecution.Allows(pawn)) return true;
            if (!admission.AllowsArrival(pawn)) return false;
            var list = allowsRegistrationHandlers;
            for (int i = 0; i < list.Length; i++)
            {
                if (!list[i].IsInfrastructure
                    && (IsProtectedSubject(pawn) || OperationScope.HasInfrastructureKind(OperationKind.Transfer) || OperationScope.HasInfrastructureKind(OperationKind.Rebirth)))
                    continue;
                if (!list[i].Callback(pawn)) return false;
            }
            return true;
        }
        internal bool DeniesDirectRegistration(Pawn pawn)
        {
            var list = deniesDirectRegistrationHandlers;
            if (list.Length == 0 || pawn == null || DeveloperExecution.Allows(pawn)) return false;
            for (int i = 0; i < list.Length; i++)
            {
                if (!list[i].IsInfrastructure
                    && (IsProtectedSubject(pawn) || OperationScope.HasInfrastructureKind(OperationKind.Transfer) || OperationScope.HasInfrastructureKind(OperationKind.Rebirth)))
                    continue;
                if (list[i].Callback(pawn)) return true;
            }
            return false;
        }
        public bool AllowsGeneration()
        {
            if (DeveloperExecution.AllowsGlobalActions) return true;
            if (!admission.AllowsGeneration) return false;
            bool bypassConsumers = OperationScope.HasInfrastructureKind(OperationKind.Rebirth)
                || OperationScope.HasInfrastructureKind(OperationKind.Transfer);
            foreach (LifecycleHandler handler in handlers.Items)
            {
                if (!handler.IsInfrastructure && bypassConsumers) continue;
                if (handler.AllowsGeneration?.Invoke() == false) return false;
            }
            return true;
        }
        public bool AllowsMovement(Pawn pawn, Map map, IntVec3 cell)
        {
            var list = allowsMovementHandlers;
            if (list.Length == 0 || pawn == null || DeveloperExecution.Allows(pawn)) return true;
            for (int i = 0; i < list.Length; i++)
            {
                if (!list[i].IsInfrastructure
                    && (IsProtectedSubject(pawn) || OperationScope.HasInfrastructureKind(OperationKind.Transfer)
                        || OperationScope.HasInfrastructureKind(OperationKind.Rebirth)
                        || OperationScope.HasInfrastructureScope(OperationKind.TerminalDeath, pawn)))
                    continue;
                if (!list[i].Callback(pawn, map, cell)) return false;
            }
            return true;
        }
        public bool AllowsFlight(Pawn pawn, ThingDef flyingDef, IntVec3 destination, Ability triggeringAbility)
        {
            if (pawn == null || DeveloperExecution.Allows(pawn)) return true;
            bool bypassConsumers = IsProtectedSubject(pawn)
                || OperationScope.HasInfrastructureKind(OperationKind.Transfer)
                || OperationScope.HasInfrastructureKind(OperationKind.Rebirth);
            foreach (LifecycleHandler handler in handlers.Items)
            {
                if (!handler.IsInfrastructure && bypassConsumers) continue;
                if (handler.AllowsFlight?.Invoke(pawn, flyingDef, destination, triggeringAbility) == false) return false;
            }
            return true;
        }
        internal bool AllowsHediffInsertion(Pawn pawn, Hediff value)
        {
            var list = allowsHediffInsertionHandlers;
            if (list.Length == 0) return true;
            bool bypassConsumers = pawn != null
                && (IsProtectedSubject(pawn)
                    || OperationScope.HasInfrastructureScope(OperationKind.ControlledDamage, pawn)
                    || OperationScope.HasInfrastructureScope(OperationKind.TerminalDeath, pawn)
                    || OperationScope.HasInfrastructureScope(OperationKind.Medical, pawn));
            for (int i = 0; i < list.Length; i++)
            {
                if (!list[i].IsInfrastructure && bypassConsumers) continue;
                if (!list[i].Callback(pawn, value)) return false;
            }
            return true;
        }
        public bool AllowsRegeneration(RegenerationOrigin origin)
        {
            if (origin.Kind == RegenerationKind.Resurrection && DeveloperExecution.Allows(origin.Source)) return true;
            bool bypassConsumers = IsProtectedSubject(origin.Source) || IsProtectedSubject(origin.Candidate)
                || OperationScope.HasInfrastructureKind(OperationKind.Rebirth);
            foreach (LifecycleHandler handler in handlers.Items)
            {
                if (!handler.IsInfrastructure && bypassConsumers) continue;
                if (handler.AllowsRegeneration?.Invoke(origin) == false) return false;
            }
            return true;
        }
        public bool AllowsErasureObservers(Pawn pawn)
        {
            foreach (LifecycleHandler handler in handlers.Items)
                if (handler.IsInfrastructure && handler.AllowsErasureObservers?.Invoke(pawn) == false) return false;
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
            bool bypassConsumers = IsProtectedSubject(pawn)
                || OperationScope.HasInfrastructureKind(OperationKind.Transfer)
                || OperationScope.HasInfrastructureKind(OperationKind.Rebirth);
            foreach (LifecycleHandler handler in handlers.Items)
            {
                if (!handler.IsInfrastructure && bypassConsumers) continue;
                if (handler.AllowsLord?.Invoke(pawn, lord) == false) return false;
            }
            return true;
        }
        internal bool BeforeWorldDeparture(Pawn pawn)
        {
            if (DeveloperExecution.Allows(pawn)) return true;
            bool bypassConsumers = IsProtectedSubject(pawn)
                || OperationScope.HasInfrastructureKind(OperationKind.Transfer)
                || OperationScope.HasInfrastructureKind(OperationKind.Rebirth)
                || OperationScope.HasInfrastructureScope(OperationKind.TerminalDeath, pawn);
            foreach (LifecycleHandler handler in handlers.Items)
            {
                if (!handler.IsInfrastructure && bypassConsumers) continue;
                if (handler.BeforeWorldDeparture?.Invoke(pawn) == false) return false;
            }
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
