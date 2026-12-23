using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class RegistrationStorage
    {
        private sealed class TickListIndex
        {
            internal readonly object Gate = new();
            internal HashSet<List<Thing>> Lists;
            internal int NormalVersion = int.MinValue;
            internal int RareVersion = int.MinValue;
            internal int LongVersion = int.MinValue;
            internal long Generation;
            internal long BuiltGeneration = -1;
        }

        private static readonly AccessTools.FieldRef<Selector, List<object>> selected = AccessTools.FieldRefAccess<Selector, List<object>>("selected");
        private static readonly AccessTools.FieldRef<TickList, List<List<Thing>>> buckets = AccessTools.FieldRefAccess<TickList, List<List<Thing>>>("thingLists");
        private static readonly AccessTools.FieldRef<TickList, List<Thing>> registering = AccessTools.FieldRefAccess<TickList, List<Thing>>("thingsToRegister");
        private static readonly AccessTools.FieldRef<TickList, List<Thing>> deregistering = AccessTools.FieldRefAccess<TickList, List<Thing>>("thingsToDeregister");
        private static readonly AccessTools.FieldRef<TickManager, TickList> normalTicks = AccessTools.FieldRefAccess<TickManager, TickList>("tickListNormal");
        private static readonly AccessTools.FieldRef<TickManager, TickList> rareTicks = AccessTools.FieldRefAccess<TickManager, TickList>("tickListRare");
        private static readonly AccessTools.FieldRef<TickManager, TickList> longTicks = AccessTools.FieldRefAccess<TickManager, TickList>("tickListLong");
        private static readonly AccessTools.FieldRef<List<List<Thing>>, int> bucketListVersion = AccessTools.FieldRefAccess<List<List<Thing>>, int>("_version");
        private static readonly ConditionalWeakTable<TickManager, TickListIndex> tickIndexes = new();

        internal static bool List<T>(List<T> list, T target, bool remove) where T : class
            => remove ? ReferenceListStorage<T>.Remove(list, target) != 0 : ReferenceListStorage<T>.Contains(list, target);
        internal static bool Set<T>(HashSet<T> set, T target, bool remove) where T : class
            => remove ? ReferenceSetStorage<T>.Remove(set, target) : ReferenceSetStorage<T>.Contains(set, target);

        internal static bool Holder(ThingOwner holder, Thing target, bool remove)
            => ThingOwnerStorage.Process(holder, target, remove);

        internal static bool Process(Thing target, ThingOwner originalHolder, CellRect footprint, bool remove)
        {
            bool found = Holder(originalHolder, target, remove);
            foreach (Map map in Find.Maps) found |= MapRegistrationStorage.Process(map, target, footprint, remove);
            found |= Ticks(target, remove);
            found |= Signals(target, remove);
            if (target is Pawn pawn) found |= WorldRegistrationStorage.Process(Find.WorldPawns, pawn, remove);
            if (Find.Selector is Selector selector) found |= List(selected(selector), (object)target, remove);
            return found;
        }

        internal static bool Ticks(Thing target, bool remove)
        {
            TickManager manager = Find.TickManager;
            if (manager == null) return false;
            bool replacedBucket = false;
            bool found = ProcessTickList(normalTicks(manager), target, remove, ref replacedBucket);
            found |= ProcessTickList(rareTicks(manager), target, remove, ref replacedBucket);
            found |= ProcessTickList(longTicks(manager), target, remove, ref replacedBucket);
            if (replacedBucket && tickIndexes.TryGetValue(manager, out TickListIndex index))
                Interlocked.Increment(ref index.Generation);
            return found;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static bool ProcessTickList(TickList ticks, Thing target, bool remove, ref bool replacedBucket)
        {
            if (ticks == null) return false;
            bool found = List(registering(ticks), target, remove) | List(deregistering(ticks), target, remove);
            List<List<Thing>> lists = buckets(ticks);
            List<Thing>[] items = ReferenceListStorage<List<Thing>>.Items(lists);
            int count = ReferenceListStorage<List<Thing>>.Count(lists);
            for (int i = 0; i < count; i++)
            {
                List<Thing> bucket = items[i];
                foreach (Thing entry in CollectionsMarshal.AsSpan(bucket))
                {
                    if (!ReferenceEquals(entry, target)) continue;
                    found = true;
                    // An active Tick may still be traversing the original bucket.
                    if (remove)
                    {
                        items[i] = ReferenceListStorage<Thing>.Without(bucket, target);
                        replacedBucket = true;
                    }
                    break;
                }
            }
            return found;
        }

        private static bool HasTickResidue(Thing target)
        {
            TickManager manager = Find.TickManager;
            if (manager == null) return false;
            if (HasTickListResidue(normalTicks(manager), target, scanAllBuckets: true)) return true;
            if (HasTickListResidue(rareTicks(manager), target, scanAllBuckets: false)) return true;
            if (HasTickListResidue(longTicks(manager), target, scanAllBuckets: false)) return true;
            return false;
        }

        private static bool HasTickListResidue(TickList ticks, Thing target, bool scanAllBuckets)
        {
            if (ticks == null) return false;
            if (List(registering(ticks), target, false) || List(deregistering(ticks), target, false)) return true;
            List<List<Thing>> lists = buckets(ticks);
            List<Thing>[] items = ReferenceListStorage<List<Thing>>.Items(lists);
            int count = ReferenceListStorage<List<Thing>>.Count(lists);
            if (count <= 0) return false;
            if (scanAllBuckets || count == 1)
            {
                for (int i = 0; i < count; i++)
                    if (ReferenceListStorage<Thing>.Contains(items[i], target)) return true;
                return false;
            }
            int hash = target.GetHashCode();
            if (hash < 0) hash = hash == int.MinValue ? 0 : -hash;
            return ReferenceListStorage<Thing>.Contains(items[hash % count], target);
        }

        internal static bool Signals(Thing thing, bool remove) => thing is ISignalReceiver receiver
            && Find.SignalManager != null && List(Find.SignalManager.receivers, receiver, remove);

        internal static bool HasResidue(Pawn pawn)
        {
            if (pawn == null) return false;
            CellRect footprint = MapRegistrationStorage.Footprint(pawn);
            List<Map> maps = Find.Maps;
            if (maps != null)
                for (int i = 0; i < maps.Count; i++)
                    if (MapRegistrationStorage.HasResidue(maps[i], pawn, footprint)) return true;
            if (RenderDefenseRules.ProcessTemporaryDrawing(pawn, false)) return true;
            if (HasTickResidue(pawn)) return true;
            if (WorldRegistrationStorage.HasResidue(Find.WorldPawns, pawn)) return true;
            if (Find.Selector is Selector selector && List(selected(selector), (object)pawn, false)) return true;
            return false;
        }

        private static bool MatchesTickListEndpoints(TickList ticks, List<Thing> candidate)
            => ticks != null && (ReferenceEquals(registering(ticks), candidate) || ReferenceEquals(deregistering(ticks), candidate));

        private static int VersionOf(TickList ticks)
        {
            if (ticks == null) return 0;
            List<List<Thing>> lists = buckets(ticks);
            return lists != null ? bucketListVersion(lists) : 0;
        }

        private static void CollectTickBuckets(TickList ticks, HashSet<List<Thing>> target)
        {
            if (ticks == null) return;
            List<Thing> reg = registering(ticks);
            if (reg != null) target.Add(reg);
            List<Thing> dereg = deregistering(ticks);
            if (dereg != null) target.Add(dereg);
            List<List<Thing>> lists = buckets(ticks);
            if (lists == null) return;
            List<Thing>[] items = ReferenceListStorage<List<Thing>>.Items(lists);
            int count = ReferenceListStorage<List<Thing>>.Count(lists);
            for (int i = 0; i < count; i++)
                if (items[i] != null) target.Add(items[i]);
        }

        internal static bool OwnsTickThingList(List<Thing> candidate)
        {
            if (candidate == null) return false;
            TickManager manager = Find.TickManager;
            if (manager == null) return false;
            TickList normal = normalTicks(manager);
            TickList rare = rareTicks(manager);
            TickList @long = longTicks(manager);
            if (MatchesTickListEndpoints(normal, candidate)
                || MatchesTickListEndpoints(rare, candidate)
                || MatchesTickListEndpoints(@long, candidate))
                return true;

            TickListIndex index = tickIndexes.GetOrCreateValue(manager);
            int vNormal = VersionOf(normal);
            int vRare = VersionOf(rare);
            int vLong = VersionOf(@long);
            long gen = Interlocked.Read(ref index.Generation);
            HashSet<List<Thing>> snapshot = Volatile.Read(ref index.Lists);
            if (snapshot != null && Volatile.Read(ref index.BuiltGeneration) == gen
                && Volatile.Read(ref index.NormalVersion) == vNormal
                && Volatile.Read(ref index.RareVersion) == vRare
                && Volatile.Read(ref index.LongVersion) == vLong)
                return snapshot.Contains(candidate);

            lock (index.Gate)
            {
                vNormal = VersionOf(normal);
                vRare = VersionOf(rare);
                vLong = VersionOf(@long);
                gen = Interlocked.Read(ref index.Generation);
                if (index.Lists == null || index.BuiltGeneration != gen
                    || index.NormalVersion != vNormal || index.RareVersion != vRare || index.LongVersion != vLong)
                {
                    var rebuilt = new HashSet<List<Thing>>(2300, ReferenceEqualityComparer.Instance);
                    CollectTickBuckets(normal, rebuilt);
                    CollectTickBuckets(rare, rebuilt);
                    CollectTickBuckets(@long, rebuilt);
                    index.NormalVersion = vNormal;
                    index.RareVersion = vRare;
                    index.LongVersion = vLong;
                    index.BuiltGeneration = gen;
                    Volatile.Write(ref index.Lists, rebuilt);
                }
                return index.Lists.Contains(candidate);
            }
        }
    }
}
