using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LihuatLib.Core;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace LihuatLib.Mechanisms
{
    internal static class SubmapVisibilityRules
    {
        internal readonly struct JumpRecoveryToken
        {
            internal readonly bool Active;
            internal readonly Map TargetMap;
            internal readonly IntVec3 TargetCell;
            internal readonly Thing SelectableThing;

            internal JumpRecoveryToken(bool active, Map targetMap, IntVec3 targetCell, Thing selectableThing)
            {
                Active = active;
                TargetMap = targetMap;
                TargetCell = targetCell;
                SelectableThing = selectableThing;
            }
        }

        internal readonly struct SelectRecoveryToken
        {
            internal readonly bool Active;
            internal readonly Selector Selector;
            internal readonly Thing TargetThing;
            internal readonly Map TargetMap;
            internal readonly Map MapBefore;
            internal readonly bool PlaySound;
            internal readonly bool ForceDesignatorDeselect;

            internal SelectRecoveryToken(bool active, Selector selector, Thing targetThing, Map targetMap,
                Map mapBefore, bool playSound, bool forceDesignatorDeselect)
            {
                Active = active;
                Selector = selector;
                TargetThing = targetThing;
                TargetMap = targetMap;
                MapBefore = mapBefore;
                PlaySound = playSound;
                ForceDesignatorDeselect = forceDesignatorDeselect;
            }
        }

        private static readonly ConditionalWeakTable<PocketMapParent, Map> recordedPocketSources = new();
        private static readonly AccessTools.FieldRef<ColonistBar, bool> barEntriesDirty =
            AccessTools.FieldRefAccess<ColonistBar, bool>("entriesDirty");
        private static readonly AccessTools.FieldRef<ColonistBar, List<ColonistBar.Entry>> barCachedEntries =
            AccessTools.FieldRefAccess<ColonistBar, List<ColonistBar.Entry>>("cachedEntries");
        private static readonly AccessTools.FieldRef<ColonistBar, List<Vector2>> barCachedDrawLocs =
            AccessTools.FieldRefAccess<ColonistBar, List<Vector2>>("cachedDrawLocs");
        private static readonly AccessTools.FieldRef<ColonistBar, List<int>> barCachedReorderableGroups =
            AccessTools.FieldRefAccess<ColonistBar, List<int>>("cachedReorderableGroups");
        private static readonly AccessTools.FieldRef<ColonistBar, float> barCachedScale =
            AccessTools.FieldRefAccess<ColonistBar, float>("cachedScale");
        private static readonly AccessTools.FieldRef<ColonistBar, ColonistBarDrawLocsFinder> barDrawLocsFinder =
            AccessTools.FieldRefAccess<ColonistBar, ColonistBarDrawLocsFinder>("drawLocsFinder");

        private static readonly Action<Selector, object, bool, bool> cleanSelectInternal =
            OriginalMethods.Create<Action<Selector, object, bool, bool>>(
                AccessTools.DeclaredMethod(typeof(Selector), "SelectInternal", new[] { typeof(object), typeof(bool), typeof(bool) }));
        private static readonly Action<Game, Map> cleanSetCurrentMap =
            OriginalMethods.Create<Action<Game, Map>>(
                AccessTools.PropertySetter(typeof(Game), nameof(Game.CurrentMap)));

        [ThreadStatic] private static bool repairingColonistBar;
        [ThreadStatic] private static int recacheDepth;
        [ThreadStatic] private static bool inAntiHideRecovery;

        internal static bool BeginColonistBarRecache(ColonistBar bar, out bool wasDirty)
        {
            if (repairingColonistBar)
            {
                wasDirty = false;
                return false;
            }
            wasDirty = bar != null && barEntriesDirty(bar);
            recacheDepth++;
            return true;
        }

        internal static void EndColonistBarRecache(ColonistBar bar, bool wasDirty)
        {
            if (repairingColonistBar) return;
            if (recacheDepth > 0) recacheDepth--;
            if (recacheDepth != 0) return;
            VerifyColonistBarAfterRecache(bar, wasDirty);
        }

        internal static void OnMapAdded(Map map)
        {
            if (map == null || !map.IsPocketMap) return;
            if (map.Parent is PocketMapParent pocketParent)
            {
                Map source = pocketParent.sourceMap ?? Find.AnyPlayerHomeMap ?? Find.CurrentMap;
                if (source != null && !ReferenceEquals(source, map))
                {
                    recordedPocketSources.Remove(pocketParent);
                    recordedPocketSources.Add(pocketParent, source);
                }
            }
            Find.ColonistBar?.MarkColonistsDirty();
        }

        internal static void EnsurePocketMapLinks()
        {
            List<Map> maps = Find.Maps;
            if (maps == null || maps.Count <= 1) return;
            List<PocketMapParent> worldPocketMaps = Find.World?.pocketMaps;

            for (int i = 0; i < maps.Count; i++)
            {
                Map map = maps[i];
                if (map == null || !map.IsPocketMap) continue;
                if (map.Parent is not PocketMapParent pocketParent) continue;

                bool repaired = false;
                if (worldPocketMaps != null && !worldPocketMaps.Contains(pocketParent))
                {
                    worldPocketMaps.Add(pocketParent);
                    repaired = true;
                }

                if (pocketParent.sourceMap == null || !maps.Contains(pocketParent.sourceMap) || ReferenceEquals(pocketParent.sourceMap, map))
                {
                    Map resolved = null;
                    if (recordedPocketSources.TryGetValue(pocketParent, out Map remembered)
                        && remembered != null && !ReferenceEquals(remembered, map) && maps.Contains(remembered))
                    {
                        resolved = remembered;
                    }
                    else
                    {
                        Map home = Find.AnyPlayerHomeMap;
                        if (home != null && !ReferenceEquals(home, map) && maps.Contains(home))
                        {
                            resolved = home;
                        }
                        else
                        {
                            for (int j = 0; j < maps.Count; j++)
                            {
                                Map candidate = maps[j];
                                if (candidate != null && !ReferenceEquals(candidate, map) && !candidate.IsPocketMap)
                                {
                                    resolved = candidate;
                                    break;
                                }
                            }
                        }
                    }

                    if (resolved != null && !ReferenceEquals(pocketParent.sourceMap, resolved))
                    {
                        pocketParent.sourceMap = resolved;
                        recordedPocketSources.Remove(pocketParent);
                        recordedPocketSources.Add(pocketParent, resolved);
                        repaired = true;
                    }
                }
                else
                {
                    if (!recordedPocketSources.TryGetValue(pocketParent, out Map existing) || !ReferenceEquals(existing, pocketParent.sourceMap))
                    {
                        recordedPocketSources.Remove(pocketParent);
                        recordedPocketSources.Add(pocketParent, pocketParent.sourceMap);
                    }
                }

                if (repaired) RenderDefenseRegistry.RecordRestoredPocketMapLink();
            }
        }

        internal static void VerifyColonistBarAfterRecache(ColonistBar bar, bool wasDirty)
        {
            if (repairingColonistBar || bar == null || Find.PlaySettings?.showColonistBar != true) return;
            List<Map> maps = Find.Maps;
            if (maps == null || maps.Count <= 1) return;

            if (wasDirty) EnsurePocketMapLinks();

            List<ColonistBar.Entry> entries = barCachedEntries(bar);
            if (entries == null) return;
            if (!NeedsColonistBarRepair(entries, maps)) return;

            repairingColonistBar = true;
            try
            {
                EnsurePocketMapLinks();
                RebuildColonistBar(bar, entries, maps);
                RenderDefenseRegistry.RecordRestoredSubmapBarEntry();
            }
            finally
            {
                repairingColonistBar = false;
            }
        }

        private static bool ContainsMap(List<Map> maps, Map target)
        {
            for (int i = 0; i < maps.Count; i++)
                if (ReferenceEquals(maps[i], target)) return true;
            return false;
        }

        private static bool NeedsColonistBarRepair(List<ColonistBar.Entry> entries, List<Map> maps)
        {
            int mapCount = maps.Count;
            int entryCount = entries.Count;

            for (int i = 0; i < entryCount; i++)
            {
                ColonistBar.Entry entry = entries[i];
                if (entry.pawn != null)
                {
                    Map realMap = entry.pawn.MapHeld;
                    if (realMap != null && !ReferenceEquals(entry.map, realMap) && ContainsMap(maps, realMap))
                        return true;
                }
                if (entry.map != null)
                {
                    // Ensure two distinct live maps are never merged into the same ColonistBar group.
                    int grp = entry.group;
                    for (int j = i + 1; j < entryCount; j++)
                    {
                        ColonistBar.Entry other = entries[j];
                        if (other.group == grp && other.map != null && !ReferenceEquals(other.map, entry.map)
                            && ContainsMap(maps, entry.map) && ContainsMap(maps, other.map))
                            return true;
                    }
                }
            }

            for (int m = 0; m < mapCount; m++)
            {
                Map map = maps[m];
                if (map == null) continue;
                bool found = false;
                for (int i = 0; i < entryCount; i++)
                {
                    if (ReferenceEquals(entries[i].map, map)) { found = true; break; }
                }
                if (!found) return true;
            }

            return false;
        }

        private static void RebuildColonistBar(ColonistBar bar, List<ColonistBar.Entry> entries, List<Map> maps)
        {
            var liveMaps = new HashSet<Map>(maps);
            var sortedMaps = new List<Map>(maps.Count);
            for (int i = 0; i < maps.Count; i++)
                if (maps[i] != null) sortedMaps.Add(maps[i]);
            sortedMaps.Sort((a, b) =>
            {
                int homeCmp = (!a.IsPlayerHome).CompareTo(!b.IsPlayerHome);
                return homeCmp != 0 ? homeCmp : a.uniqueID.CompareTo(b.uniqueID);
            });

            var mapPawns = new Dictionary<Map, List<Pawn>>(sortedMaps.Count);
            var mapPawnSet = new Dictionary<Map, HashSet<Pawn>>(sortedMaps.Count);
            for (int i = 0; i < sortedMaps.Count; i++)
            {
                mapPawns[sortedMaps[i]] = new List<Pawn>();
                mapPawnSet[sortedMaps[i]] = new HashSet<Pawn>();
            }

            var caravanGroups = new List<List<Pawn>>();
            var caravanGroupIndex = new Dictionary<int, int>();

            for (int i = 0; i < entries.Count; i++)
            {
                ColonistBar.Entry entry = entries[i];
                if (entry.pawn == null) continue;
                Map targetMap = entry.pawn.MapHeld;
                if (targetMap == null || !liveMaps.Contains(targetMap))
                    targetMap = entry.map != null && liveMaps.Contains(entry.map) ? entry.map : null;

                if (targetMap != null)
                {
                    if (mapPawnSet[targetMap].Add(entry.pawn))
                        mapPawns[targetMap].Add(entry.pawn);
                }
                else
                {
                    if (!caravanGroupIndex.TryGetValue(entry.group, out int idx))
                    {
                        idx = caravanGroups.Count;
                        caravanGroupIndex.Add(entry.group, idx);
                        caravanGroups.Add(new List<Pawn>());
                    }
                    caravanGroups[idx].Add(entry.pawn);
                }
            }

            // Ensure pawns on pocket maps that were stripped completely from the bar are also exposed.
            for (int i = 0; i < sortedMaps.Count; i++)
            {
                Map map = sortedMaps[i];
                if (!map.IsPocketMap || map.mapPawns == null) continue;
                List<Pawn> list = mapPawns[map];
                HashSet<Pawn> set = mapPawnSet[map];
                List<Pawn> free = map.mapPawns.FreeColonists;
                if (free != null)
                {
                    for (int j = 0; j < free.Count; j++)
                        if (free[j] != null && set.Add(free[j])) list.Add(free[j]);
                }
                List<Pawn> subhumans = map.mapPawns.ColonySubhumansControllable;
                if (subhumans != null)
                {
                    for (int j = 0; j < subhumans.Count; j++)
                        if (subhumans[j] != null && set.Add(subhumans[j])) list.Add(subhumans[j]);
                }
            }

            entries.Clear();
            int group = 0;
            for (int i = 0; i < sortedMaps.Count; i++)
            {
                Map map = sortedMaps[i];
                List<Pawn> list = mapPawns[map];
                if (list.Count > 0)
                {
                    for (int j = 0; j < list.Count; j++)
                        entries.Add(new ColonistBar.Entry(list[j], map, group));
                }
                else
                {
                    entries.Add(new ColonistBar.Entry(null, map, group));
                }
                group++;
            }

            for (int i = 0; i < caravanGroups.Count; i++)
            {
                List<Pawn> caravanPawns = caravanGroups[i];
                if (caravanPawns.Count == 0) continue;
                for (int j = 0; j < caravanPawns.Count; j++)
                    entries.Add(new ColonistBar.Entry(caravanPawns[j], null, group));
                group++;
            }

            List<int> reorder = barCachedReorderableGroups(bar);
            if (reorder != null)
            {
                reorder.Clear();
                for (int i = 0; i < entries.Count; i++) reorder.Add(-1);
            }

            bar.drawer?.Notify_RecachedEntries();
            ColonistBarDrawLocsFinder finder = barDrawLocsFinder(bar);
            List<Vector2> drawLocs = barCachedDrawLocs(bar);
            if (finder != null && drawLocs != null && UI.screenWidth > 560)
            {
                finder.CalculateDrawLocs(drawLocs, out float scale, group);
                barCachedScale(bar) = scale;
            }
        }

        internal static JumpRecoveryToken BeginJump(GlobalTargetInfo target, bool requireSelect)
        {
            if (inAntiHideRecovery || Current.ProgramState != ProgramState.Playing) return default;
            if (!TryResolveRealMapTarget(target, out Map realMap, out IntVec3 cell, out Thing selectable))
                return default;
            if (requireSelect && selectable == null) return default;
            return new JumpRecoveryToken(true, realMap, cell, requireSelect ? selectable : null);
        }

        internal static void EndJump(JumpRecoveryToken token, bool enforceSelect)
        {
            if (!token.Active || inAntiHideRecovery || Current.ProgramState != ProgramState.Playing) return;
            Map targetMap = token.TargetMap;
            if (targetMap == null || Find.Maps == null || !Find.Maps.Contains(targetMap)) return;

            bool wrongMap = !ReferenceEquals(Find.CurrentMap, targetMap) || WorldRendererUtility.WorldSelected;
            bool missingSelection = enforceSelect && token.SelectableThing != null
                && !token.SelectableThing.Destroyed && token.SelectableThing.Spawned
                && Find.Selector != null && !Find.Selector.IsSelected(token.SelectableThing);

            if (!wrongMap && !missingSelection) return;

            inAntiHideRecovery = true;
            try
            {
                if (wrongMap)
                {
                    SwitchToMapClean(targetMap, token.TargetCell);
                    RenderDefenseRegistry.RecordRestoredSubmapJump();
                }
                if (missingSelection && token.SelectableThing != null && Find.Selector != null)
                {
                    Find.Selector.ClearSelection();
                    cleanSelectInternal(Find.Selector, token.SelectableThing, true, true);
                    RenderDefenseRegistry.RecordRestoredSubmapSelection();
                }
            }
            finally
            {
                inAntiHideRecovery = false;
            }
        }

        internal static SelectRecoveryToken BeginSelect(Selector selector, object obj, bool playSound, bool forceDesignatorDeselect)
        {
            if (inAntiHideRecovery || Current.ProgramState != ProgramState.Playing || selector == null || obj is not Thing thing)
                return default;
            if (thing.Destroyed || !thing.Spawned || !thing.def.selectable) return default;
            if (thing is Pawn pawn && RenderDefenseRules.IsHardSuppressedPawn(pawn)) return default;
            if (RenderDefenseRegistry.IsThingSuppressed(thing)) return default;
            if (thing is ThingWithComps twc && twc.GetComp<CompSelectProxy>()?.thingToSelect != null) return default;

            Map realMap = thing.MapHeld;
            if (realMap == null || Find.Maps == null || !Find.Maps.Contains(realMap)) return default;
            return new SelectRecoveryToken(true, selector, thing, realMap, Find.CurrentMap, playSound, forceDesignatorDeselect);
        }

        internal static void EndSelect(SelectRecoveryToken token)
        {
            if (!token.Active || inAntiHideRecovery || Current.ProgramState != ProgramState.Playing) return;
            Map targetMap = token.TargetMap;
            Thing thing = token.TargetThing;
            if (targetMap == null || thing == null || thing.Destroyed || !thing.Spawned
                || Find.Maps == null || !Find.Maps.Contains(targetMap)) return;

            Map currentMap = Find.CurrentMap;
            bool isSelected = token.Selector.IsSelected(thing);
            bool kickedOffTargetMap = ReferenceEquals(token.MapBefore, targetMap) && !ReferenceEquals(currentMap, targetMap);
            bool blockedCrossMapEntry = !ReferenceEquals(token.MapBefore, targetMap) && !ReferenceEquals(currentMap, targetMap);
            bool blockedOnPocketMap = targetMap.IsPocketMap && (!isSelected || !ReferenceEquals(currentMap, targetMap));

            if (!kickedOffTargetMap && !blockedCrossMapEntry && !blockedOnPocketMap) return;

            inAntiHideRecovery = true;
            try
            {
                if (!ReferenceEquals(Find.CurrentMap, targetMap) || WorldRendererUtility.WorldSelected)
                    SwitchToMapClean(targetMap, thing.PositionHeld);
                if (!token.Selector.IsSelected(thing))
                    cleanSelectInternal(token.Selector, thing, token.PlaySound, token.ForceDesignatorDeselect);
                RenderDefenseRegistry.RecordRestoredSubmapSelection();
            }
            finally
            {
                inAntiHideRecovery = false;
            }
        }

        internal static void EndSetCurrentMap(Game game, Map requested)
        {
            if (inAntiHideRecovery || game == null || requested == null || !ReferenceEquals(game, Current.Game)) return;
            if (game.Maps == null || !game.Maps.Contains(requested)) return;
            if (ReferenceEquals(game.CurrentMap, requested)) return;
            if (!requested.IsPocketMap) return;

            inAntiHideRecovery = true;
            try
            {
                cleanSetCurrentMap(game, requested);
                RenderDefenseRegistry.RecordRestoredSubmapJump();
            }
            finally
            {
                inAntiHideRecovery = false;
            }
        }

        private static void SwitchToMapClean(Map targetMap, IntVec3 cell)
        {
            bool hidWorld = CameraJumper.TryHideWorld();
            if (Current.Game != null && !ReferenceEquals(Current.Game.CurrentMap, targetMap))
            {
                cleanSetCurrentMap(Current.Game, targetMap);
                if (!hidWorld) SoundDefOf.MapSelected?.PlayOneShotOnCamera();
            }
            if (cell.IsValid && cell.InBounds(targetMap))
                Find.CameraDriver?.JumpToCurrentMapLoc(cell);
        }

        private static bool TryResolveRealMapTarget(GlobalTargetInfo target, out Map realMap, out IntVec3 cell, out Thing selectableThing)
        {
            realMap = null;
            cell = IntVec3.Invalid;
            selectableThing = null;
            if (!target.IsValid || Find.Maps == null) return false;

            if (target.HasThing && target.Thing != null)
            {
                Thing thing = target.Thing;
                if (thing.Destroyed || !thing.Spawned) return false;
                if (thing is Pawn pawn && RenderDefenseRules.IsHardSuppressedPawn(pawn)) return false;
                if (RenderDefenseRegistry.IsThingSuppressed(thing)) return false;
                if (thing is ThingWithComps twc && twc.GetComp<CompSelectProxy>()?.thingToSelect != null) return false;
                Map map = thing.MapHeld;
                if (map == null || !Find.Maps.Contains(map)) return false;
                IntVec3 pos = thing.PositionHeld;
                if (!pos.IsValid || !pos.InBounds(map)) return false;
                realMap = map;
                cell = pos;
                selectableThing = thing.def.selectable ? thing : null;
                return true;
            }

            if (!target.HasWorldObject && target.Cell.IsValid && target.Map != null
                && Find.Maps.Contains(target.Map) && target.Cell.InBounds(target.Map))
            {
                realMap = target.Map;
                cell = target.Cell;
                return true;
            }

            return false;
        }
    }
}
