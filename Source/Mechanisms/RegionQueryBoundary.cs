using HarmonyLib;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class RegionQueryBoundary
    {
        internal static void Install()
        {
            NativeIlGuards.Guard(AccessTools.DeclaredMethod(typeof(RegionProcessorClosestThingReachable), "ProcessThing"),
                AccessTools.Method(typeof(RegionQueryBoundary), nameof(Allows)), 1, 2);
        }

        private static bool Allows(Region region, Thing thing)
        {
            if (region == null || !region.valid || thing?.def == null || thing.Destroyed) return false;
            Map map = region.Map;
            if (thing.Spawned)
                return ReferenceEquals(thing.Map, map) && thing.Position.InBounds(map);
            Thing parent = thing.SpawnedParentOrMe;
            return parent?.def != null && parent.Spawned && !parent.Destroyed && ReferenceEquals(parent.Map, map)
                && parent.Position.InBounds(map);
        }
    }
}
