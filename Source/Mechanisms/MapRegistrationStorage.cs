using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace LihuatLib.Mechanisms
{
    internal static class MapRegistrationStorage
    {
        private static readonly AccessTools.FieldRef<Thing, IntVec3> position = AccessTools.FieldRefAccess<Thing, IntVec3>("positionInt");
        private static readonly AccessTools.FieldRef<Thing, sbyte> mapIndex = AccessTools.FieldRefAccess<Thing, sbyte>("mapIndexOrState");
        private static readonly AccessTools.FieldRef<Thing, Rot4> rotation = AccessTools.FieldRefAccess<Thing, Rot4>("rotationInt");
        private static readonly AccessTools.FieldRef<ThingGrid, List<Thing>[]> grid = AccessTools.FieldRefAccess<ThingGrid, List<Thing>[]>("thingGrid");
        private static readonly AccessTools.FieldRef<RegionGrid, Region[]> regions = AccessTools.FieldRefAccess<RegionGrid, Region[]>("regionGrid");
        private static readonly AccessTools.FieldRef<Region, ListerThings> regionLister = AccessTools.FieldRefAccess<Region, ListerThings>("listerThings");
        private static readonly AccessTools.FieldRef<TooltipGiverList, List<Thing>> tooltips = AccessTools.FieldRefAccess<TooltipGiverList, List<Thing>>("givers");
        private static readonly AccessTools.FieldRef<DynamicDrawManager, List<Thing>> drawing = AccessTools.FieldRefAccess<DynamicDrawManager, List<Thing>>("drawThings");
        private static readonly AccessTools.FieldRef<MapPawns, List<Pawn>> spawnedPawns = AccessTools.FieldRefAccess<MapPawns, List<Pawn>>("pawnsSpawned");
        private static readonly AccessTools.FieldRef<AttackTargetsCache, HashSet<IAttackTarget>> all = AccessTools.FieldRefAccess<AttackTargetsCache, HashSet<IAttackTarget>>("allTargets");
        private static readonly AccessTools.FieldRef<AttackTargetsCache, Dictionary<Faction, HashSet<IAttackTarget>>> hostile = AccessTools.FieldRefAccess<AttackTargetsCache, Dictionary<Faction, HashSet<IAttackTarget>>>("targetsHostileToFaction");
        private static readonly AccessTools.FieldRef<AttackTargetsCache, HashSet<Pawn>> aggressive = AccessTools.FieldRefAccess<AttackTargetsCache, HashSet<Pawn>>("pawnsInAggroMentalState");
        private static readonly AccessTools.FieldRef<AttackTargetsCache, HashSet<Pawn>> factionless = AccessTools.FieldRefAccess<AttackTargetsCache, HashSet<Pawn>>("factionlessHumanlikes");
        private static readonly FieldInfo[] pawnLists = typeof(MapPawns).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(f => f.FieldType == typeof(List<Pawn>) || f.FieldType == typeof(List<Thing>) || f.FieldType.DeclaringType == typeof(MapPawns)).ToArray();
        private static readonly Dictionary<Type, FieldInfo[]> nestedLists = new Dictionary<Type, FieldInfo[]>();
        [ThreadStatic] private static HashSet<Region> spareRegions;

        internal static IntVec3 PositionOf(Thing thing) => position(thing);
        internal static CellRect Footprint(Thing thing) => GenAdj.OccupiedRect(position(thing), rotation(thing), thing.def.size);

        internal static void Forget(Map map) => MapRegistryIndex.Forget(map);

        internal static bool HasResidue(Map map, Thing thing, CellRect footprint)
        {
            if (map == null || map.Disposed || thing == null) return false;
            List<Thing>[] cells = grid(map.thingGrid);
            int width = map.Size.x, height = map.Size.z;
            for (int z = Math.Max(0, footprint.minZ); z <= Math.Min(height - 1, footprint.maxZ); z++)
                for (int x = Math.Max(0, footprint.minX); x <= Math.Min(width - 1, footprint.maxX); x++)
                    if (ReferenceListStorage<Thing>.Contains(cells[z * width + x], thing)) return true;
            if (thing is Pawn pawn && ReferenceListStorage<Pawn>.Contains(spawnedPawns(map.mapPawns), pawn)) return true;
            if (ThingListerStorage.ContainsByDefinition(map.listerThings, thing)
                || MapTargetRegistration.ContainsFast(map, thing)
                || RegistrationStorage.List(tooltips(map.tooltipGiverList), thing, false)
                || RegistrationStorage.List(drawing(map.dynamicDrawManager), thing, false)
                || RegistrationStorage.Holder(map.spawnedThings, thing, false)) return true;
            return false;
        }

        internal static bool HasPawnBody(Map map, Pawn pawn, CellRect footprint)
        {
            if (map == null || map.Disposed) return false;
            if (RegistrationStorage.Holder(map.spawnedThings, pawn, false)
                || ThingListerStorage.ContainsByDefinition(map.listerThings, pawn)
                || map.mapPawns.AllPawnsSpawned.Contains(pawn)
                || RegistrationStorage.List(drawing(map.dynamicDrawManager), pawn, false)
                || RegistrationStorage.List(tooltips(map.tooltipGiverList), pawn, false)
                || all(map.attackTargetsCache).Contains(pawn)) return true;
            foreach (IntVec3 cell in footprint.ClipInsideMap(map))
                if (cell.GetThingList(map).Contains(pawn)) return true;
            return false;
        }

        internal static bool Placed(Map map, Thing thing)
        {
            if (map == null || thing == null || mapIndex(thing) < 0 || mapIndex(thing) >= Find.Maps.Count
                || Find.Maps[mapIndex(thing)] != map || thing.holdingOwner != map.spawnedThings
                || !RegistrationStorage.Holder(map.spawnedThings, thing, false)
                || !ThingListerStorage.Registered(map.listerThings, thing)) return false;
            CellRect footprint = Footprint(thing);
            List<Thing>[] cells = grid(map.thingGrid);
            int width = map.Size.x, height = map.Size.z;
            if (footprint.minX < 0 || footprint.minZ < 0 || footprint.maxX >= width || footprint.maxZ >= height) return false;
            for (int z = footprint.minZ; z <= footprint.maxZ; z++)
                for (int x = footprint.minX; x <= footprint.maxX; x++)
                    if (!ReferenceListStorage<Thing>.Contains(cells[z * width + x], thing)) return false;
            return MapTargetRegistration.Registered(map, thing);
        }

        internal static bool Process(Map map, Thing target, CellRect footprint, bool remove)
        {
            bool found = RegistrationStorage.Holder(map.spawnedThings, target, remove);
            if (!remove && found) return true;
            found |= ThingListerStorage.Process(map.listerThings, target, remove);
            if (!remove && found) return true;
            found |= RegistrationStorage.List(tooltips(map.tooltipGiverList), target, remove);
            found |= RegistrationStorage.List(drawing(map.dynamicDrawManager), target, remove);
            if (target is Pawn pawn) found |= Pawns(map.mapPawns, pawn, remove) | LordRegistrationStorage.Process(map.lordManager, pawn, remove);
            found |= Targets(map.attackTargetsCache, target, remove);

            List<Thing>[] cells = grid(map.thingGrid);
            int width = map.Size.x, height = map.Size.z;
            for (int z = Math.Max(0, footprint.minZ); z <= Math.Min(height - 1, footprint.maxZ); z++)
                for (int x = Math.Max(0, footprint.minX); x <= Math.Min(width - 1, footprint.maxX); x++)
                    found |= RegistrationStorage.List(cells[z * width + x], target, remove);

            if (!remove && found) return true;
            return ProcessRegions(regions(map.regionGrid), target, remove) || found;
        }

        private static bool ProcessRegions(Region[] regionCells, Thing target, bool remove)
        {
            // A nested transfer must visit its own regions, including invalid ones awaiting regeneration.
            HashSet<Region> visited = spareRegions ?? new HashSet<Region>();
            spareRegions = null;
            visited.Clear();
            try
            {
                bool found = false;
                Region previous = null;
                foreach (Region region in regionCells)
                {
                    if (ReferenceEquals(region, previous)) continue;
                    previous = region;
                    if (region == null || !visited.Add(region)) continue;
                    ListerThings lister = regionLister(region);
                    if (!ThingListerStorage.ContainsByDefinition(lister, target)) continue;
                    if (!remove) return true;
                    found |= ThingListerStorage.Process(lister, target, true);
                }
                return found;
            }
            finally
            {
                visited.Clear();
                spareRegions ??= visited;
            }
        }

        private static bool Pawns(MapPawns map, Pawn target, bool remove)
        {
            bool found = false;
            foreach (FieldInfo field in pawnLists)
            {
                object value = field.GetValue(map);
                if (value is List<Pawn> list) found |= RegistrationStorage.List(list, target, remove);
                else if (value is List<Thing> things) found |= RegistrationStorage.List(things, (Thing)target, remove);
                else if (value != null)
                {
                    Type type = value.GetType();
                    if (!nestedLists.TryGetValue(type, out FieldInfo[] fields))
                        nestedLists[type] = fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    foreach (FieldInfo nested in fields)
                    {
                        object entry = nested.GetValue(value);
                        if (entry is List<Pawn> pawns) found |= RegistrationStorage.List(pawns, target, remove);
                        else if (entry is IDictionary dictionary)
                            foreach (object item in dictionary.Values)
                                if (item is List<Pawn> members) found |= RegistrationStorage.List(members, target, remove);
                    }
                }
            }
            return found;
        }

        private static bool Targets(AttackTargetsCache cache, Thing thing, bool remove)
        {
            if (!(thing is IAttackTarget target)) return false;
            bool found = RegistrationStorage.Set(all(cache), target, remove);
            foreach (HashSet<IAttackTarget> set in hostile(cache).Values) found |= RegistrationStorage.Set(set, target, remove);
            if (thing is Pawn pawn) found |= RegistrationStorage.Set(aggressive(cache), pawn, remove) | RegistrationStorage.Set(factionless(cache), pawn, remove);
            return found;
        }

        private static FieldInfo[] NestedFields(Type type)
        {
            lock (nestedLists)
            {
                if (!nestedLists.TryGetValue(type, out FieldInfo[] fields))
                    nestedLists[type] = fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return fields;
            }
        }

        internal static bool OwnsThingListFast(Map map, List<Thing> candidate, ThingDef hint, IntVec3 cellHint)
        {
            if (map == null || map.Disposed || candidate == null) return false;
            if (ThingOwnerStorage.OwnsList(map.spawnedThings, candidate)) return true;
            if (ReferenceEquals(drawing(map.dynamicDrawManager), candidate)) return true;
            if (ReferenceEquals(tooltips(map.tooltipGiverList), candidate)) return true;
            if (ThingListerStorage.TryMatchHint(map.listerThings, candidate, hint)) return true;
            List<Thing>[] cells = grid(map.thingGrid);
            if (cells != null)
            {
                int width = map.Size.x, height = map.Size.z;
                if ((uint)cellHint.x < (uint)width && (uint)cellHint.z < (uint)height
                    && ReferenceEquals(cells[cellHint.z * width + cellHint.x], candidate))
                    return true;
            }
            return MapRegistryIndex.For(map).OwnsListerThingList(map.listerThings, candidate);
        }

        internal static bool OwnsThingGridList(Map map, List<Thing> candidate)
        {
            if (map == null || map.Disposed || candidate == null) return false;
            List<Thing>[] cells = grid(map.thingGrid);
            return cells != null && MapRegistryIndex.For(map).OwnsGridThingList(cells, candidate);
        }

        internal static bool OwnsThingList(Map map, List<Thing> candidate, ThingDef hint = null)
            => OwnsThingListFast(map, candidate, hint, IntVec3.Invalid) || OwnsThingGridList(map, candidate);

        internal static bool OwnsPawnList(Map map, List<Pawn> candidate)
        {
            if (map == null || map.Disposed || candidate == null || map.mapPawns == null) return false;
            if (ReferenceEquals(spawnedPawns(map.mapPawns), candidate)) return true;
            return MapRegistryIndex.For(map).OwnsPawnList(map.mapPawns, candidate, pawnLists, NestedFields);
        }

        internal static bool OwnsAttackTargetSet(Map map, HashSet<IAttackTarget> candidate)
        {
            if (map == null || map.Disposed || candidate == null || map.attackTargetsCache == null) return false;
            if (ReferenceEquals(all(map.attackTargetsCache), candidate)) return true;
            return MapRegistryIndex.For(map).OwnsHostileTargetSet(map.attackTargetsCache, hostile(map.attackTargetsCache), candidate);
        }

        internal static bool OwnsPawnTargetSet(Map map, HashSet<Pawn> candidate)
        {
            if (map == null || map.Disposed || candidate == null || map.attackTargetsCache == null) return false;
            return ReferenceEquals(aggressive(map.attackTargetsCache), candidate)
                || ReferenceEquals(factionless(map.attackTargetsCache), candidate);
        }
    }
}
