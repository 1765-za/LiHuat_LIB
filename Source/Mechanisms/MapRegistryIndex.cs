using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace LihuatLib.Mechanisms
{
    internal sealed class MapRegistryIndex
    {
        private static readonly ConditionalWeakTable<Map, MapRegistryIndex> byMap = new();
        private static readonly AccessTools.FieldRef<Dictionary<ThingDef, List<Thing>>, int> defDictVersion =
            AccessTools.FieldRefAccess<Dictionary<ThingDef, List<Thing>>, int>("_version");
        private static readonly AccessTools.FieldRef<Dictionary<Faction, List<Pawn>>, int> factionDictVersion =
            AccessTools.FieldRefAccess<Dictionary<Faction, List<Pawn>>, int>("_version");
        private static readonly AccessTools.FieldRef<Dictionary<Faction, HashSet<IAttackTarget>>, int> hostileDictVersion =
            AccessTools.FieldRefAccess<Dictionary<Faction, HashSet<IAttackTarget>>, int>("_version");

        private readonly object gate = new();

        private ListerThings cachedLister;
        private int cachedListerDictVersion = int.MinValue;
        private HashSet<List<Thing>> listerLists;

        private List<Thing>[] cachedGridArray;
        private HashSet<List<Thing>> gridLists;

        private MapPawns cachedMapPawns;
        private List<Pawn>[] directPawnLists;
        private Dictionary<Faction, List<Pawn>>[] factionPawnDicts;
        private int[] factionPawnDictVersions;
        private IDictionary[] fallbackPawnDicts;
        private HashSet<List<Pawn>> pawnLists;

        private AttackTargetsCache cachedAttackCache;
        private int cachedHostileDictVersion = int.MinValue;
        private HashSet<HashSet<IAttackTarget>> hostileSets;

        internal static MapRegistryIndex For(Map map) => byMap.GetOrCreateValue(map);

        internal static void Forget(Map map)
        {
            if (map != null) byMap.Remove(map);
        }

        internal bool OwnsListerThingList(ListerThings lister, List<Thing> candidate)
        {
            if (lister == null || candidate == null) return false;
            Dictionary<ThingDef, List<Thing>> byDef = ThingListerStorage.Definitions(lister);
            int version = byDef != null ? defDictVersion(byDef) : 0;
            HashSet<List<Thing>> snapshot = Volatile.Read(ref listerLists);
            if (snapshot != null && ReferenceEquals(Volatile.Read(ref cachedLister), lister)
                && Volatile.Read(ref cachedListerDictVersion) == version)
                return snapshot.Contains(candidate);

            lock (gate)
            {
                byDef = ThingListerStorage.Definitions(lister);
                version = byDef != null ? defDictVersion(byDef) : 0;
                if (listerLists == null || !ReferenceEquals(cachedLister, lister) || cachedListerDictVersion != version)
                {
                    List<Thing>[] groups = ThingListerStorage.Groups(lister);
                    int capacity = (byDef?.Count ?? 0) + (groups?.Length ?? 0);
                    var rebuilt = new HashSet<List<Thing>>(capacity, ReferenceEqualityComparer.Instance);
                    if (groups != null)
                        for (int i = 0; i < groups.Length; i++)
                            if (groups[i] != null) rebuilt.Add(groups[i]);
                    if (byDef != null)
                        foreach (List<Thing> list in byDef.Values)
                            if (list != null) rebuilt.Add(list);
                    cachedLister = lister;
                    cachedListerDictVersion = version;
                    Volatile.Write(ref listerLists, rebuilt);
                }
                return listerLists.Contains(candidate);
            }
        }

        internal bool OwnsGridThingList(List<Thing>[] cells, List<Thing> candidate)
        {
            if (cells == null || candidate == null) return false;
            HashSet<List<Thing>> snapshot = Volatile.Read(ref gridLists);
            if (snapshot != null && ReferenceEquals(Volatile.Read(ref cachedGridArray), cells))
                return snapshot.Contains(candidate);

            lock (gate)
            {
                if (gridLists == null || !ReferenceEquals(cachedGridArray, cells))
                {
                    var rebuilt = new HashSet<List<Thing>>(cells.Length, ReferenceEqualityComparer.Instance);
                    for (int i = 0; i < cells.Length; i++)
                        if (cells[i] != null) rebuilt.Add(cells[i]);
                    cachedGridArray = cells;
                    Volatile.Write(ref gridLists, rebuilt);
                }
                return gridLists.Contains(candidate);
            }
        }

        internal bool OwnsPawnList(MapPawns mapPawns, List<Pawn> candidate,
            FieldInfo[] pawnListFields, Func<Type, FieldInfo[]> nestedFieldLookup)
        {
            if (mapPawns == null || candidate == null) return false;
            HashSet<List<Pawn>> snapshot = Volatile.Read(ref pawnLists);
            if (snapshot != null && ReferenceEquals(Volatile.Read(ref cachedMapPawns), mapPawns)
                && !FactionDictionariesChanged())
            {
                if (snapshot.Contains(candidate)) return true;
                return ContainsInFallbackDictionaries(candidate);
            }

            lock (gate)
            {
                if (!ReferenceEquals(cachedMapPawns, mapPawns) || pawnLists == null)
                    DiscoverMapPawns(mapPawns, pawnListFields, nestedFieldLookup);
                if (pawnLists == null || FactionDictionariesChanged())
                    RebuildPawnListSet();
                if (pawnLists.Contains(candidate)) return true;
                return ContainsInFallbackDictionaries(candidate);
            }
        }

        private void DiscoverMapPawns(MapPawns mapPawns, FieldInfo[] pawnListFields, Func<Type, FieldInfo[]> nestedFieldLookup)
        {
            var direct = new List<List<Pawn>>();
            var typedDicts = new List<Dictionary<Faction, List<Pawn>>>();
            var fallback = new List<IDictionary>();

            foreach (FieldInfo field in pawnListFields)
            {
                object value = field.GetValue(mapPawns);
                if (value is List<Pawn> list)
                {
                    direct.Add(list);
                }
                else if (value != null && value is not List<Thing>)
                {
                    foreach (FieldInfo nested in nestedFieldLookup(value.GetType()))
                    {
                        object entry = nested.GetValue(value);
                        if (entry is List<Pawn> nestedList) direct.Add(nestedList);
                        else if (entry is Dictionary<Faction, List<Pawn>> factionDict) typedDicts.Add(factionDict);
                        else if (entry is IDictionary dict) fallback.Add(dict);
                    }
                }
            }

            directPawnLists = direct.ToArray();
            factionPawnDicts = typedDicts.ToArray();
            factionPawnDictVersions = new int[factionPawnDicts.Length];
            for (int i = 0; i < factionPawnDictVersions.Length; i++) factionPawnDictVersions[i] = int.MinValue;
            fallbackPawnDicts = fallback.Count == 0 ? Array.Empty<IDictionary>() : fallback.ToArray();
            cachedMapPawns = mapPawns;
            pawnLists = null;
        }

        private bool FactionDictionariesChanged()
        {
            Dictionary<Faction, List<Pawn>>[] dicts = Volatile.Read(ref factionPawnDicts);
            int[] versions = Volatile.Read(ref factionPawnDictVersions);
            if (dicts == null || versions == null) return true;
            for (int i = 0; i < dicts.Length; i++)
                if (factionDictVersion(dicts[i]) != versions[i]) return true;
            return false;
        }

        private void RebuildPawnListSet()
        {
            var rebuilt = new HashSet<List<Pawn>>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < directPawnLists.Length; i++)
                rebuilt.Add(directPawnLists[i]);
            for (int i = 0; i < factionPawnDicts.Length; i++)
            {
                Dictionary<Faction, List<Pawn>> dict = factionPawnDicts[i];
                int version = factionDictVersion(dict);
                foreach (List<Pawn> list in dict.Values)
                    if (list != null) rebuilt.Add(list);
                factionPawnDictVersions[i] = version;
            }
            Volatile.Write(ref pawnLists, rebuilt);
        }

        private bool ContainsInFallbackDictionaries(List<Pawn> candidate)
        {
            IDictionary[] fallback = Volatile.Read(ref fallbackPawnDicts);
            if (fallback == null || fallback.Length == 0) return false;
            for (int i = 0; i < fallback.Length; i++)
                foreach (object item in fallback[i].Values)
                    if (ReferenceEquals(item, candidate)) return true;
            return false;
        }

        internal bool OwnsHostileTargetSet(AttackTargetsCache cache, Dictionary<Faction, HashSet<IAttackTarget>> hostile, HashSet<IAttackTarget> candidate)
        {
            if (cache == null || hostile == null || candidate == null) return false;
            int version = hostileDictVersion(hostile);
            HashSet<HashSet<IAttackTarget>> snapshot = Volatile.Read(ref hostileSets);
            if (snapshot != null && ReferenceEquals(Volatile.Read(ref cachedAttackCache), cache)
                && Volatile.Read(ref cachedHostileDictVersion) == version)
                return snapshot.Contains(candidate);

            lock (gate)
            {
                version = hostileDictVersion(hostile);
                if (hostileSets == null || !ReferenceEquals(cachedAttackCache, cache) || cachedHostileDictVersion != version)
                {
                    var rebuilt = new HashSet<HashSet<IAttackTarget>>(hostile.Count, ReferenceEqualityComparer.Instance);
                    foreach (HashSet<IAttackTarget> set in hostile.Values)
                        if (set != null) rebuilt.Add(set);
                    cachedAttackCache = cache;
                    cachedHostileDictVersion = version;
                    Volatile.Write(ref hostileSets, rebuilt);
                }
                return hostileSets.Contains(candidate);
            }
        }
    }
}
