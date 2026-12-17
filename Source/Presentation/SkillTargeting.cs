using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LihuatLib.Combat;
using LihuatLib.Mechanisms;
using RimWorld;
using UnityEngine;
using Verse;

namespace LihuatLib.Presentation
{
    public static class SkillTargeting
    {
        private sealed class Profile
        {
            internal readonly Pawn Caster;
            internal readonly Func<Pawn, bool> CanPerceivePawn;
            internal readonly bool IncludeVisualFootprint;
            internal Search Reusable = new();

            internal Profile(Pawn caster, Func<Pawn, bool> canPerceivePawn, bool includeVisualFootprint)
            {
                Caster = caster;
                CanPerceivePawn = canPerceivePawn;
                IncludeVisualFootprint = includeVisualFootprint;
            }
        }

        private readonly struct RankedCandidate
        {
            internal readonly Thing Thing;
            internal readonly int KindPriority;
            internal readonly int Tier;
            internal readonly float DistanceSq;

            internal RankedCandidate(Thing thing, int kindPriority, int tier, float distanceSq)
            {
                Thing = thing;
                KindPriority = kindPriority;
                Tier = tier;
                DistanceSq = distanceSq;
            }

            internal bool BetterThan(in RankedCandidate other)
            {
                if (KindPriority != other.KindPriority) return KindPriority < other.KindPriority;
                if (Tier != other.Tier) return Tier < other.Tier;
                if (Math.Abs(DistanceSq - other.DistanceSq) > 1e-4f) return DistanceSq < other.DistanceSq;
                return Thing.thingIDNumber < other.Thing.thingIDNumber;
            }
        }

        private const float DirectPawnRadius = 0.45f;
        private const float WidePawnRadius = 0.85f;
        private const float MaxPawnVisualRadius = 2.5f;
        private const float MinEntityVisualHalfExtent = 0.75f;
        private const float MaxEntityVisualHalfExtent = 3.0f;
        private const int GridSearchRadius = 4;

        private static readonly ConditionalWeakTable<TargetingParameters, Profile> tracked = new();
        private static readonly AccessTools.FieldRef<Targeter, TargetingParameters> targeterParams =
            AccessTools.FieldRefAccess<Targeter, TargetingParameters>("targetParams");
        private static readonly Func<TargetingParameters, TargetInfo, ITargetingSource, bool> originalCanTarget =
            OriginalMethods.Create<Func<TargetingParameters, TargetInfo, ITargetingSource, bool>>(
                AccessTools.Method(typeof(TargetingParameters), nameof(TargetingParameters.CanTarget)));
        private static readonly MethodInfo getTargetingVerbMethod =
            AccessTools.DeclaredMethod(typeof(Targeter), "GetTargetingVerb");

        private static ThingDef renderedTargetDefCache;
        private static readonly ConditionalWeakTable<DynamicDrawManager, VisualIndex> visuals = new();

        // The grid already covers the maximum sprite radius and normal pawn interpolation.
        // Only custom drawables may have a visual position unrelated to their map cell.
        private sealed class VisualIndex
        {
            internal readonly List<Thing> Remote = new();
            internal VisualIndex(DynamicDrawManager manager)
            {
                var things = manager.DrawThings;
                for (int i = 0; i < things.Count; i++) Add(things[i]);
            }

            internal void Add(Thing thing)
            {
                if (thing == null || thing is Mote or Filth or Gas or Projectile or RenderedCombatTarget
                    || thing.def.drawerType == DrawerType.None || thing.GetType().Assembly == typeof(Thing).Assembly) return;
                Remote.Add(thing);
            }
        }

        internal static void DrawableChanged(DynamicDrawManager manager, Thing thing, bool added)
        {
            if (!visuals.TryGetValue(manager, out var index)) return;
            if (added) index.Add(thing);
            else if (thing != null && thing.GetType().Assembly != typeof(Thing).Assembly) index.Remote.Remove(thing);
        }

        private sealed class Search
        {
            internal readonly HashSet<Thing> Seen = new();
            internal RankedCandidate Best;
            internal Map Map;
            internal Profile Profile;
            internal TargetingParameters Parameters;
            internal ITargetingSource Source;

            internal void Consider(Thing thing, int tier, float distanceSq)
            {
                if (thing == null || !Seen.Add(thing) || !CanTargetCandidate(thing, Map, Parameters, Profile, Source)) return;
                int priority = thing is Pawn || CombatProxyRegistry.Provider(thing) != null ? 0 : 1;
                var candidate = new RankedCandidate(thing, priority, tier, distanceSq);
                if (Best.Thing == null || candidate.BetterThan(in Best)) Best = candidate;
            }
        }

        public static TargetingParameters Register(TargetingParameters parameters, Pawn caster,
            Func<Pawn, bool> canPerceivePawn = null, bool includeVisualFootprint = true)
        {
            if (parameters == null) return null;
            tracked.Remove(parameters);
            tracked.Add(parameters, new Profile(caster, canPerceivePawn, includeVisualFootprint));
            return parameters;
        }

        public static bool IsTrackedParameters(TargetingParameters parameters)
            => parameters != null && tracked.TryGetValue(parameters, out _);

        public static bool CanTargetOriginal(TargetingParameters parameters, TargetInfo target, ITargetingSource source = null)
        {
            if (parameters == null) return false;
            return originalCanTarget(parameters, target, source);
        }

        internal static bool BeginTargeterResolve(Targeter targeter, bool mustBeHittableNowIfNotMelee,
            out int state, out LocalTargetInfo result)
        {
            state = 0;
            if (TryResolveForTargeter(targeter, mustBeHittableNowIfNotMelee, out result))
                return false;
            return true;
        }

        internal static void EndTargeterResolve(int state)
        {
        }

        internal static bool TryResolveForTargeter(Targeter targeter, bool mustBeHittableNowIfNotMelee, out LocalTargetInfo resolved)
        {
            resolved = LocalTargetInfo.Invalid;
            if (targeter == null || !targeter.IsTargeting) return false;
            TargetingParameters parameters = targeter.targetingSource != null
                ? targeter.targetingSource.targetParams
                : targeterParams(targeter);
            if (parameters == null || !tracked.TryGetValue(parameters, out Profile profile)) return false;

            Map map = Find.CurrentMap;
            if (map == null)
            {
                resolved = LocalTargetInfo.Invalid;
                return true;
            }

            resolved = ResolveInternal(
                map,
                UI.MouseMapPosition(),
                parameters,
                profile,
                targeter.targetingSource,
                targeter,
                mustBeHittableNowIfNotMelee,
                checkColonistBar: true);
            return true;
        }

        public static LocalTargetInfo ResolveAt(Map map, Vector3 clickPos, TargetingParameters parameters,
            ITargetingSource source = null)
        {
            if (map == null || parameters == null) return LocalTargetInfo.Invalid;
            tracked.TryGetValue(parameters, out Profile profile);
            return ResolveInternal(map, clickPos, parameters, profile, source, targeter: null,
                mustBeHittableNowIfNotMelee: false, checkColonistBar: false);
        }

        private static LocalTargetInfo ResolveInternal(
            Map map,
            Vector3 clickPos,
            TargetingParameters parameters,
            Profile profile,
            ITargetingSource source,
            Targeter targeter,
            bool mustBeHittableNowIfNotMelee,
            bool checkColonistBar)
        {
            LocalTargetInfo selected = LocalTargetInfo.Invalid;

            if (checkColonistBar && Find.ColonistBar != null
                && Find.ColonistBar.TryGetEntryAt(UI.MousePositionOnUIInverted, out ColonistBar.Entry entry)
                && entry.pawn != null
                && CanTargetCandidate(entry.pawn, map, parameters, profile, source))
            {
                selected = !entry.pawn.Dead ? (LocalTargetInfo)entry.pawn : (LocalTargetInfo)entry.pawn.Corpse;
            }
            else
            {
                selected = ResolveMapTarget(map, clickPos, parameters, profile, source);
            }

            if (selected.IsValid && source != null)
            {
                if (mustBeHittableNowIfNotMelee && selected.Thing is not Pawn && !source.IsMeleeAttack)
                {
                    List<Pawn> additional = targeter?.targetingSourceAdditionalPawns;
                    if (additional != null && additional.Count > 0 && getTargetingVerbMethod != null)
                    {
                        bool anyCanHit = false;
                        for (int i = 0; i < additional.Count; i++)
                        {
                            Verb verb = (Verb)getTargetingVerbMethod.Invoke(targeter, new object[] { additional[i] });
                            if (verb != null && verb.CanHitTarget(selected))
                            {
                                anyCanHit = true;
                                break;
                            }
                        }
                        if (!anyCanHit) selected = LocalTargetInfo.Invalid;
                    }
                    else if (!source.CanHitTarget(selected))
                    {
                        selected = LocalTargetInfo.Invalid;
                    }
                }
                if (selected == source.Caster && !parameters.canTargetSelf)
                    selected = LocalTargetInfo.Invalid;
            }

            return selected;
        }

        private static LocalTargetInfo ResolveMapTarget(Map map, Vector3 clickPos, TargetingParameters parameters,
            Profile profile, ITargetingSource source)
        {
            IntVec3 cell = IntVec3.FromVector3(clickPos);
            bool visualFootprint = profile?.IncludeVisualFootprint ?? true;
            if (parameters.canTargetPawns || parameters.canTargetItems || parameters.canTargetBuildings || parameters.canTargetPlants)
            {
                Search search = profile?.Reusable ?? new Search();
                if (profile != null) profile.Reusable = null;
                try
                {
                    search.Map = map;
                    search.Profile = profile;
                    search.Parameters = parameters;
                    search.Source = source;
                    FindCandidates(map, clickPos, cell, visualFootprint, parameters, search);
                    if (search.Best.Thing != null) return new LocalTargetInfo(search.Best.Thing);
                }
                finally
                {
                    search.Seen.Clear();
                    search.Best = default;
                    search.Map = null;
                    search.Profile = null;
                    search.Parameters = null;
                    search.Source = null;
                    if (profile != null) profile.Reusable = search;
                }
            }

            if (parameters.canTargetLocations && cell.InBounds(map, parameters.mapBoundsContractedBy))
            {
                var cellInfo = new TargetInfo(cell, map);
                if (originalCanTarget(parameters, cellInfo, source))
                    return new LocalTargetInfo(cell);
            }

            return LocalTargetInfo.Invalid;
        }

        private static void FindCandidates(Map map, Vector3 clickPos, IntVec3 cell, bool visualFootprint,
            TargetingParameters parameters, Search search)
        {
            ThingGrid grid = map.thingGrid;
            if (grid != null)
            {
                int searchRadius = visualFootprint ? GridSearchRadius : 0;
                int minX = Math.Max(0, cell.x - searchRadius);
                int maxX = Math.Min(map.Size.x - 1, cell.x + searchRadius);
                int minZ = Math.Max(0, cell.z - searchRadius);
                int maxZ = Math.Min(map.Size.z - 1, cell.z + searchRadius);
                for (int z = minZ; z <= maxZ; z++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        List<Thing> things = grid.ThingsListAtFast(new IntVec3(x, 0, z));
                        for (int k = 0; k < things.Count; k++)
                        {
                            Thing thing = things[k];
                            if (thing == null || thing.Destroyed || !thing.Spawned) continue;
                            if (thing is Pawn p)
                            {
                                EvaluatePawnHit(p, clickPos, cell, visualFootprint, search);
                                continue;
                            }
                            if (ShouldSkipAmbientNonTarget(thing, parameters)) continue;
                            EvaluateNonPawnHit(thing, clickPos, cell, visualFootprint, search);
                        }
                    }
                }
            }

            // Custom selection rectangles may extend beyond the grid neighborhood.
            List<Thing> customRects = map.listerThings?.ThingsInGroup(ThingRequestGroup.WithCustomRectForSelector);
            if (customRects != null)
            {
                for (int i = 0; i < customRects.Count; i++)
                {
                    Thing thing = customRects[i];
                    if (thing?.CustomRectForSelector is CellRect rect && rect.Contains(cell))
                    {
                        Vector3 drawPos = SafeDrawPos(thing);
                        search.Consider(thing, 0, HorizontalDistanceSq(drawPos, clickPos));
                    }
                }
            }

            // Rendered combat proxies need not share a cell with the rendered body.
            renderedTargetDefCache ??= DefDatabase<ThingDef>.GetNamedSilentFail("Lihuat_RenderedCombatTarget");
            if (renderedTargetDefCache != null)
            {
                List<Thing> rendered = map.listerThings?.ThingsOfDef(renderedTargetDefCache);
                if (rendered != null)
                {
                    for (int i = 0; i < rendered.Count; i++)
                    {
                        Thing proxy = rendered[i];
                        if (proxy == null || proxy.Destroyed || !proxy.Spawned) continue;
                        Vector3 drawPos = SafeDrawPos(proxy);
                        float distSq = HorizontalDistanceSq(drawPos, clickPos);
                        if (proxy.Position == cell || distSq <= WidePawnRadius * WidePawnRadius)
                            search.Consider(proxy, proxy.Position == cell || distSq <= DirectPawnRadius * DirectPawnRadius ? 0 : 1, distSq);
                    }
                }
            }

            if (visualFootprint && map.dynamicDrawManager is DynamicDrawManager manager)
            {
                var remote = visuals.GetValue(manager, static m => new VisualIndex(m)).Remote;
                for (int i = remote.Count - 1; i >= 0; i--)
                {
                    if (i >= remote.Count) continue;
                    Thing thing = remote[i];
                    if (!thing.Spawned || thing.Destroyed || search.Seen.Contains(thing)) continue;
                    if (thing is Pawn pawn) EvaluatePawnHit(pawn, clickPos, cell, true, search);
                    else if (!ShouldSkipAmbientNonTarget(thing, parameters))
                        EvaluateNonPawnHit(thing, clickPos, cell, true, search);
                }
            }
        }

        private static bool ShouldSkipAmbientNonTarget(Thing thing, TargetingParameters parameters)
        {
            ThingCategory cat = thing.def?.category ?? ThingCategory.None;
            if (cat == ThingCategory.Filth || cat == ThingCategory.Gas || cat == ThingCategory.Mote || cat == ThingCategory.Projectile)
                return true;
            if (cat == ThingCategory.Plant && !parameters.canTargetPlants)
                return true;
            return false;
        }

        private static void EvaluatePawnHit(Pawn pawn, Vector3 clickPos, IntVec3 cell, bool visualFootprint,
            Search search)
        {
            if (!search.Parameters.canTargetPawns) return;
            Vector3 drawPos = SafeDrawPos(pawn);
            Vector3 cellCenter = pawn.Position.ToVector3Shifted();
            float distSq = Math.Min(HorizontalDistanceSq(drawPos, clickPos), HorizontalDistanceSq(cellCenter, clickPos));
            bool exactCell = pawn.Position == cell || pawn.OccupiedRect().Contains(cell);
            if (exactCell || distSq <= DirectPawnRadius * DirectPawnRadius)
            {
                search.Consider(pawn, 0, distSq);
                return;
            }
            float radius = WidePawnRadius;
            if (visualFootprint)
            {
                Vector2 drawSize = pawn.RaceProps?.Humanlike == true
                    ? Vector2.one
                    : pawn.ageTracker?.CurKindLifeStage?.bodyGraphicData?.drawSize ?? Vector2.one;
                float sizeExtent = Math.Max(Math.Max(drawSize.x, drawSize.y), Math.Max(pawn.def.size.x, pawn.def.size.z));
                radius = Mathf.Clamp(sizeExtent * 0.45f, WidePawnRadius, MaxPawnVisualRadius);
            }
            if (distSq <= radius * radius)
                search.Consider(pawn, 1, distSq);
        }

        private static void EvaluateNonPawnHit(Thing thing, Vector3 clickPos, IntVec3 cell, bool visualFootprint,
            Search search)
        {
            Vector3 drawPos = SafeDrawPos(thing);
            float distSq = HorizontalDistanceSq(drawPos, clickPos);
            bool exactCell = thing.Position == cell || thing.OccupiedRect().Contains(cell);
            if (exactCell)
            {
                search.Consider(thing, 0, distSq);
                return;
            }
            if (!visualFootprint || distSq > 2f * MaxEntityVisualHalfExtent * MaxEntityVisualHalfExtent) return;

            bool isCombatProxy = CombatProxyRegistry.Provider(thing) != null;
            if (!isCombatProxy && thing.def?.category != ThingCategory.Ethereal && thing.def?.category != ThingCategory.Item)
                return;

            Vector2 drawSize = thing.def?.graphicData?.drawSize ?? Vector2.one;
            IntVec2 size = thing.def?.size ?? IntVec2.One;
            float hx = Mathf.Clamp(Math.Max(drawSize.x, size.x) * 0.48f, isCombatProxy ? MinEntityVisualHalfExtent : 0.5f, MaxEntityVisualHalfExtent);
            float hz = Mathf.Clamp(Math.Max(drawSize.y, size.z) * 0.48f, isCombatProxy ? MinEntityVisualHalfExtent : 0.5f, MaxEntityVisualHalfExtent);
            float dx = Math.Abs(clickPos.x - drawPos.x);
            float dz = Math.Abs(clickPos.z - drawPos.z);
            if (dx <= hx && dz <= hz)
                search.Consider(thing, 1, distSq);
        }

        private static bool CanTargetCandidate(Thing thing, Map map, TargetingParameters parameters,
            Profile profile, ITargetingSource source)
        {
            if (thing == null || thing.Destroyed || !thing.Spawned || thing.Map != map) return false;
            if (Domains.DomainShellRules.Conceals(thing) || !originalCanTarget(parameters, new TargetInfo(thing), source)) return false;

            if (thing is Pawn pawn)
            {
                bool perceived = profile?.CanPerceivePawn?.Invoke(pawn) == true;
                if (!perceived)
                {
                    if (pawn.IsHiddenFromPlayer()) return false;
                    Thing caster = source?.Caster ?? profile?.Caster;
                    if (pawn.IsPsychologicallyInvisible() && caster != null && caster.Faction != pawn.Faction)
                        return false;
                }
            }
            return true;
        }

        private static Vector3 SafeDrawPos(Thing thing)
        {
            try { return thing.DrawPos; }
            catch { return thing.Position.ToVector3Shifted(); }
        }

        private static float HorizontalDistanceSq(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dz = a.z - b.z;
            return dx * dx + dz * dz;
        }
    }
}
