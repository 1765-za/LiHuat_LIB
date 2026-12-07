using System;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using RimWorld;
using Verse;

namespace LihuatLib.Patches
{
    [DispatchTarget(typeof(GenPlace), "SplitAndSpawnOneStackOnCell")]
    [DispatchOrder(642)]
    internal static class PlacementCompletionPatch
    {
        private static bool Prefix(Thing thing, IntVec3 loc, Rot4 rot, Map map, ref Thing resultingThing,
            Action<Thing, int> placedAction, ref bool __result)
        {
            __result = PlacementCompletion.Place(thing, loc, rot, map, out resultingThing, placedAction);
            return false;
        }
    }

    [DispatchTarget(typeof(ForbidUtility), nameof(ForbidUtility.SetForbiddenIfOutsideHomeArea))]
    [DispatchOrder(642)]
    internal static class PlacementHomeAreaPatch
    {
        private static bool Prefix(Thing t) => t?.Spawned == true && t.Map?.areaManager?.Home != null;
    }
}
