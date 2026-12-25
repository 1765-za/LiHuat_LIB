using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Verse;

namespace LihuatLib.Mechanisms
{
    public static partial class PinnedHediffs
    {
        private sealed class Owner
        {
            public Pawn Pawn;
            public HediffSet Set;
            public int RepairAt;
            public readonly List<Entry> Entries = new List<Entry>();
        }
        private sealed class Entry
        {
            public Owner Owner;
            public Hediff Hediff;
            public HediffDef Def;
            public BodyPartRecord Part;
            public float Severity;
            public Dictionary<FieldInfo, object> Identity;
            public int Slot = -1;
            public int Until = -1;
            public Assembly OwnerAssembly;
            public bool IsInfrastructure;
        }
        private static readonly Core.RetainedState<RegistryStore> registryStore = new(new RegistryStore());
        private static readonly System.WeakReference<Registry> latestRegistry = new(null);
        private static readonly System.WeakReference<Game> emptyGameHint = new(null);
        private static readonly FieldInfo hediffList = AccessTools.Field(typeof(HediffSet), "hediffs");
        private static readonly Dictionary<Type, FieldInfo[]> identityFields = new Dictionary<Type, FieldInfo[]>();
        [ThreadStatic] private static bool writing;
        public static long BlockedRemovals { get; private set; }
        public static long BlockedWrites { get; private set; }
        public static long Restored { get; private set; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryCurrentRegistry(out Registry reg)
        {
            Game current = Current.Game;
            if (current == null)
            {
                reg = registryStore.Value.NullGame;
                return reg != null && Volatile.Read(ref reg.Snapshot).Length != 0;
            }
            if (latestRegistry.TryGetTarget(out reg) && ReferenceEquals(reg.Game, current))
                return Volatile.Read(ref reg.Snapshot).Length != 0;
            if (emptyGameHint.TryGetTarget(out Game empty) && ReferenceEquals(empty, current))
            {
                reg = null;
                return false;
            }
            RegistryStore store = registryStore.Value;
            if (store.ByGame.TryGetValue(current, out reg))
            {
                latestRegistry.SetTarget(reg);
                return Volatile.Read(ref reg.Snapshot).Length != 0;
            }
            emptyGameHint.SetTarget(current);
            reg = null;
            return false;
        }

        private static Registry GetOrCreateRegistry()
        {
            Game current = Current.Game;
            RegistryStore store = registryStore.Value;
            if (current == null)
            {
                lock (store.CreateLock)
                    return store.NullGame ??= new Registry(null);
            }
            if (latestRegistry.TryGetTarget(out Registry cached) && ReferenceEquals(cached.Game, current))
                return cached;
            lock (store.CreateLock)
            {
                if (!store.ByGame.TryGetValue(current, out Registry reg))
                {
                    reg = new Registry(current);
                    store.ByGame.Add(current, reg);
                }
                emptyGameHint.SetTarget(null);
                latestRegistry.SetTarget(reg);
                return reg;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryFindEntry(Registry reg, Hediff hediff, out Entry entry)
        {
            System.WeakReference<Entry>[] snapshot = Volatile.Read(ref reg.Snapshot);
            int len = snapshot.Length;
            if (len == 0) { entry = null; return false; }
            if (len <= 16)
            {
                for (int i = 0; i < len; i++)
                {
                    if (snapshot[i].TryGetTarget(out Entry candidate) && ReferenceEquals(candidate.Hediff, hediff))
                    {
                        entry = candidate;
                        return true;
                    }
                }
                entry = null;
                return false;
            }
            return reg.Entries.TryGetValue(hediff, out entry);
        }

        private static void AddToSnapshot(Registry reg, Entry entry)
        {
            lock (reg.SnapshotLock)
            {
                System.WeakReference<Entry>[] prev = reg.Snapshot;
                var next = new List<System.WeakReference<Entry>>(prev.Length + 1);
                for (int i = 0; i < prev.Length; i++)
                    if (prev[i].TryGetTarget(out Entry existing) && !ReferenceEquals(existing, entry))
                        next.Add(prev[i]);
                next.Add(new System.WeakReference<Entry>(entry));
                Volatile.Write(ref reg.Snapshot, next.ToArray());
            }
        }

        private static void RemoveFromSnapshot(Registry reg, Entry entry)
        {
            lock (reg.SnapshotLock)
            {
                System.WeakReference<Entry>[] prev = reg.Snapshot;
                var next = new List<System.WeakReference<Entry>>(prev.Length);
                for (int i = 0; i < prev.Length; i++)
                    if (prev[i].TryGetTarget(out Entry existing) && !ReferenceEquals(existing, entry))
                        next.Add(prev[i]);
                Volatile.Write(ref reg.Snapshot, next.Count == 0 ? Array.Empty<System.WeakReference<Entry>>() : next.ToArray());
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Pin(Pawn pawn, Hediff hediff) => PinCore(pawn, hediff, -1, Assembly.GetCallingAssembly(),
            Core.InfrastructureAssemblies.ResolveInfrastructureCaller(Assembly.GetCallingAssembly()));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Pin(Pawn pawn, Hediff hediff, int until) => PinCore(pawn, hediff, until, Assembly.GetCallingAssembly(),
            Core.InfrastructureAssemblies.ResolveInfrastructureCaller(Assembly.GetCallingAssembly()));

        private static void PinCore(Pawn pawn, Hediff hediff, int until, Assembly observedCaller, Assembly infrastructureOwner)
        {
            LibraryCapabilities.Require(LibraryCapability.HediffProtection);
            if (pawn?.health?.hediffSet == null || hediff?.def == null) return;
            bool isInfrastructure = infrastructureOwner != null;
            Assembly ownerAssembly = infrastructureOwner ?? observedCaller;
            if (!isInfrastructure)
            {
                if (ErasureObservers.Contains(pawn) || pawn.Discarded || pawn.markedForDiscard) return;
                StarBlood.StarBloodRules protectedRules = StarBlood.StarBloodRegistry.For(pawn);
                if (protectedRules != null && !ReferenceEquals(protectedRules.OwnerAssembly, ownerAssembly)) return;
            }
            Registry reg = GetOrCreateRegistry();
            if (reg.Entries.TryGetValue(hediff, out _)) return;
            if (!reg.Owners.TryGetValue(pawn, out Owner owner))
            {
                owner = new Owner { Pawn = pawn, Set = pawn.health.hediffSet };
                reg.Owners.Add(pawn, owner); reg.Sets.Add(owner.Set, owner);
                reg.Lists.Add(owner.Set.hediffs, owner);
                HediffMutationGuard.Discover();
            }
            var identity = new Dictionary<FieldInfo, object>();
            foreach (FieldInfo field in IdentityFields(hediff.GetType())) identity.Add(field, field.GetValue(hediff));
            var entry = new Entry { Owner = owner, Hediff = hediff, Def = hediff.def, Part = hediff.Part,
                Severity = Math.Max(.001f, Core.HediffSeverityAccess.Read(hediff)), Identity = identity, Until = until,
                OwnerAssembly = ownerAssembly, IsInfrastructure = isInfrastructure };
            owner.Entries.Add(entry); reg.Entries.Add(hediff, entry);
            AddToSnapshot(reg, entry);
            Reconcile(pawn, true);
        }

        private static bool ConsumerBypassed(Entry entry)
        {
            if (entry.IsInfrastructure) return false;
            Pawn pawn = entry.Owner.Pawn;
            if (pawn == null) return true;
            if (ErasureObservers.Contains(pawn) || pawn.Discarded || pawn.markedForDiscard) return true;
            return Core.OperationScope.HasInfrastructureScope(Core.OperationKind.TerminalDeath, pawn)
                || Core.OperationScope.HasInfrastructureScope(Core.OperationKind.Medical, pawn)
                || Core.OperationScope.HasInfrastructureScope(Core.OperationKind.ControlledDamage, pawn);
        }

        private static FieldInfo[] IdentityFields(Type type)
        {
            if (identityFields.TryGetValue(type, out FieldInfo[] cached)) return cached;
            var fields = new List<FieldInfo>();
            for (Type current = type; current != null && current.Assembly != typeof(Hediff).Assembly; current = current.BaseType)
                foreach (FieldInfo field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (field.FieldType == typeof(string)) fields.Add(field);
            return identityFields[type] = fields.ToArray();
        }

        private static bool Active(Entry entry) => entry.Until < 0 || (Find.TickManager?.TicksGame ?? 0) < entry.Until;
        public static bool Contains(Hediff hediff)
        {
            if (hediff == null || !TryCurrentRegistry(out Registry reg)) return false;
            return TryFindEntry(reg, hediff, out Entry entry) && Active(entry);
        }
        internal static HediffSet OwnerOf(List<Hediff> list)
        {
            if (list == null || !TryCurrentRegistry(out Registry reg)) return null;
            return reg.Lists.TryGetValue(list, out Owner owner)
                && ReferenceEquals(owner.Set.hediffs, list) ? owner.Set : null;
        }
        internal static bool OwnsBackingArray(Hediff[] array)
        {
            if (array == null || !TryCurrentRegistry(out Registry reg)) return false;
            foreach (KeyValuePair<List<Hediff>, Owner> pair in reg.Lists)
            {
                if (ReferenceEquals(pair.Value.Set.hediffs, pair.Key) && ReferenceEquals(MarshalAccessBoundary.ListItems(pair.Key), array))
                    return true;
            }
            return false;
        }
        internal static bool AliasesBackingArray(ref Hediff reference)
        {
            if (!TryCurrentRegistry(out Registry reg)) return false;
            foreach (KeyValuePair<List<Hediff>, Owner> pair in reg.Lists)
            {
                if (ReferenceEquals(pair.Value.Set.hediffs, pair.Key)
                    && MarshalAccessBoundary.PointsIntoArray(MarshalAccessBoundary.ListItems(pair.Key), ref reference))
                    return true;
            }
            return false;
        }
        internal static void BindHealth(Pawn pawn, HediffSet set)
        {
            if (pawn == null || !TryCurrentRegistry(out Registry reg)) return;
            if (!reg.Owners.TryGetValue(pawn, out Owner owner) || owner.Set == set) return;
            foreach (Entry entry in owner.Entries)
                if (Active(entry) && !set.hediffs.Contains(entry.Hediff)) set.hediffs.Add(entry.Hediff);
            reg.Sets.Remove(owner.Set);
            reg.Lists.Remove(owner.Set.hediffs);
            owner.Set = set;
            reg.Sets.Add(set, owner);
            reg.Lists.Add(set.hediffs, owner);
            foreach (Entry entry in owner.Entries) entry.Slot = -1;
        }
        private static void Unpin(Registry reg, Hediff hediff)
        {
            if (!ReferenceEquals(reg.Game, Current.Game) || hediff == null || !reg.Entries.TryGetValue(hediff, out Entry entry)) return;
            entry.Owner.Entries.Remove(entry);
            reg.Entries.Remove(hediff);
            RemoveFromSnapshot(reg, entry);
        }
        public static bool AllowRemoval(Hediff hediff)
        {
            if (!LihuatLib.Configuration.HighMechanismPolicy.Maintenance) return true;
            if (hediff == null || !TryCurrentRegistry(out Registry reg)) return true;
            if (!TryFindEntry(reg, hediff, out Entry entry) || !Active(entry)) return true;
            if (DeveloperExecution.Allows(entry.Owner.Pawn) || ConsumerBypassed(entry)) { Unpin(reg, hediff); return true; }
            BlockedRemovals++; return false;
        }
        public static bool AllowSeverity(Hediff hediff, float value)
        {
            if (!LihuatLib.Configuration.HighMechanismPolicy.Maintenance) return true;
            if (hediff == null || !TryCurrentRegistry(out Registry reg)) return true;
            if (!TryFindEntry(reg, hediff, out Entry entry) || !Active(entry)
                || value == entry.Severity || DeveloperExecution.Allows(entry.Owner.Pawn)
                || ConsumerBypassed(entry)) return true;
            BlockedWrites++; return false;
        }
        private static bool Protected(List<Hediff> list, Hediff hediff)
        {
            if (!Configuration.HighMechanismPolicy.Maintenance || list == null || hediff == null
                || !TryCurrentRegistry(out Registry reg)) return false;
            return TryFindEntry(reg, hediff, out Entry entry) && Active(entry)
                && reg.Lists.TryGetValue(list, out Owner owner) && ReferenceEquals(owner.Set.hediffs, list)
                && ReferenceEquals(entry.Owner, owner)
                && !DeveloperExecution.Allows(owner.Pawn)
                && !ConsumerBypassed(entry);
        }

        internal static void AcceptDeveloperChanges(Pawn pawn)
        {
            if (pawn == null || !DeveloperExecution.Allows(pawn) || !TryCurrentRegistry(out Registry reg)) return;
            if (!reg.Owners.TryGetValue(pawn, out Owner owner)) return;
            for (int i = owner.Entries.Count - 1; i >= 0; i--)
            {
                Entry entry = owner.Entries[i];
                if (!owner.Set.hediffs.Contains(entry.Hediff)) Unpin(reg, entry.Hediff);
                else entry.Severity = Math.Max(.001f, Core.HediffSeverityAccess.Read(entry.Hediff));
            }
        }

        public static void Reconcile(Pawn pawn) => Reconcile(pawn, false);
        private static void Reconcile(Pawn pawn, bool explicitPin)
        {
            if (!Configuration.HighMechanismPolicy.Maintenance && !explicitPin) return;
            if (pawn == null || writing || !TryCurrentRegistry(out Registry reg)) return;
            if (!reg.Owners.TryGetValue(pawn, out Owner owner) || DeveloperExecution.Allows(pawn)) return;
            writing = true;
            try
            {
                bool pawnErased = ErasureObservers.Contains(pawn) || pawn.Discarded || pawn.markedForDiscard;
                for (int i = owner.Entries.Count - 1; i >= 0; i--)
                    if (!Active(owner.Entries[i]) || (!owner.Entries[i].IsInfrastructure && pawnErased))
                        Unpin(reg, owner.Entries[i].Hediff);
                if (owner.Entries.Count == 0) return;
                if (pawn.health == null) return;
                if (pawn.health.hediffSet != owner.Set) { pawn.health.hediffSet = owner.Set; Restored++; }
                if (owner.Set.pawn != pawn) { owner.Set.pawn = pawn; Restored++; }
                if (owner.Set.hediffs == null) { owner.Set.hediffs = new List<Hediff>(); Restored++; }
                List<Hediff> list = owner.Set.hediffs;
                if (!reg.Lists.TryGetValue(list, out _)) reg.Lists.Add(list, owner);
                bool changed = false;
                foreach (Entry entry in owner.Entries)
                {
                    Hediff hediff = entry.Hediff;
                    if (hediff.pawn != pawn || hediff.def != entry.Def || hediff.Part != entry.Part
                        || Core.HediffSeverityAccess.Read(hediff) != entry.Severity)
                    {
                        hediff.pawn = pawn; hediff.def = entry.Def; hediff.Part = entry.Part;
                        Core.HediffSeverityAccess.Write(hediff, entry.Severity);
                        changed = true;
                    }
                    foreach (KeyValuePair<FieldInfo, object> field in entry.Identity)
                        if (!Equals(field.Key.GetValue(hediff), field.Value)) { field.Key.SetValue(hediff, field.Value); changed = true; }
                    if ((uint)entry.Slot >= (uint)list.Count || !ReferenceEquals(list[entry.Slot], hediff))
                        entry.Slot = list.IndexOf(hediff);
                    if (entry.Slot < 0) { entry.Slot = list.Count; list.Add(hediff); changed = true; }
                }
                if (changed) { owner.Set.DirtyCache(); Restored++; }
            }
            finally { writing = false; }
        }

        public static void Maintain(Pawn pawn)
        {
            if (!LihuatLib.Configuration.HighMechanismPolicy.Maintenance || pawn == null || !TryCurrentRegistry(out Registry reg)) return;
            if (!reg.Owners.TryGetValue(pawn, out Owner owner)) return;
            int now = Find.TickManager.TicksGame;
            if (now < owner.RepairAt) return;
            owner.RepairAt = now + 30;
            Reconcile(pawn);
        }

        public static bool BlocksWrite(FieldInfo field, object target, object value)
        {
            if (!LihuatLib.Configuration.HighMechanismPolicy.Maintenance || field == null || target == null) return false;
            if (target is not Hediff && target is not HediffSet) return false;
            if (writing || !TryCurrentRegistry(out Registry reg)) return false;
            bool blocked = false;
            if (target is Hediff hediff && TryFindEntry(reg, hediff, out Entry entry) && Active(entry) && !ConsumerBypassed(entry))
            {
                if (entry.Identity.TryGetValue(field, out object identity)) blocked = !Equals(identity, value);
                else if (field.Name == "pawn") blocked = !ReferenceEquals(value, entry.Owner.Pawn);
                else if (field.Name == "def") blocked = !ReferenceEquals(value, entry.Def);
                else if (field.Name == "part") blocked = !ReferenceEquals(value, entry.Part);
                else if (field.Name == "severityInt") blocked = !(value is float number) || number != entry.Severity;
            }
            else if (target is HediffSet set && reg.Sets.TryGetValue(set, out Owner owner) && owner.Entries.Any(e => Active(e) && !ConsumerBypassed(e)))
            {
                if (field.Name == "hediffs") blocked = !(value is List<Hediff> replacement)
                    || owner.Entries.Any(e => Active(e) && !ConsumerBypassed(e) && !replacement.Contains(e.Hediff));
                else if (field.Name == "pawn") blocked = !ReferenceEquals(value, owner.Pawn);
            }
            if (blocked) BlockedWrites++;
            return blocked;
        }

        public static bool Remove(List<Hediff> list, Hediff hediff)
        {
            if (Protected(list, hediff)) { BlockedRemovals++; return false; }
            return list.Remove(hediff);
        }
        public static void RemoveAt(List<Hediff> list, int index)
        {
            if (Protected(list, list[index])) { BlockedRemovals++; return; }
            list.RemoveAt(index);
        }
        private static bool HasPinnedEntries(List<Hediff> list)
        {
            if (list == null || !TryCurrentRegistry(out Registry reg)) return false;
            return reg.Lists.TryGetValue(list, out Owner owner) && ReferenceEquals(owner.Set.hediffs, list) && owner.Entries.Count != 0;
        }
        public static void Clear(List<Hediff> list)
        {
            if (!HasPinnedEntries(list)) { list.Clear(); return; }
            RemovePinned(list, _ => true);
        }
        public static int RemoveAll(List<Hediff> list, Predicate<Hediff> predicate)
        {
            if (predicate == null) throw new ArgumentNullException(nameof(predicate));
            return RemovePinned(list, predicate);
        }
        private static int RemovePinned(List<Hediff> list, Predicate<Hediff> predicate) =>
            list.RemoveAll(h => { if (Protected(list, h)) { BlockedRemovals++; return false; } return predicate(h); });
        public static void RemoveRange(List<Hediff> list, int index, int count)
        {
            if (index < 0 || count < 0 || index > list.Count - count) throw new ArgumentOutOfRangeException();
            for (int i = index + count - 1; i >= index; i--) RemoveAt(list, i);
        }
        public static void ReplaceItem(List<Hediff> list, int index, Hediff value)
        {
            if (!AllowReplacement(list, index, value)) return;
            list[index] = value;
        }
        internal static bool AllowReplacement(List<Hediff> list, int index, Hediff value)
        {
            if (!Protected(list, list[index]) || ReferenceEquals(list[index], value)) return true;
            BlockedRemovals++; return false;
        }
        public static void CollectionClear(ICollection<Hediff> values)
        { if (values is List<Hediff> list) Clear(list); else values.Clear(); }
        public static bool CollectionRemove(ICollection<Hediff> values, Hediff hediff)
            => values is List<Hediff> list ? Remove(list, hediff) : values.Remove(hediff);
        public static void ListRemoveAt(IList<Hediff> values, int index)
        { if (values is List<Hediff> list) RemoveAt(list, index); else values.RemoveAt(index); }
        public static void ReplaceList(HediffSet set, List<Hediff> value)
        {
            if (BlocksWrite(hediffList, set, value)) return;
            set.hediffs = value;
            Reconcile(set.pawn);
        }
    }
}
