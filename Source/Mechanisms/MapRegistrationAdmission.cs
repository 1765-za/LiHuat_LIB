using System.Collections.Generic;
using HarmonyLib;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class MapRegistrationAdmission
    {
        private static readonly AccessTools.FieldRef<MapPawns, Map> pawnMap =
            AccessTools.FieldRefAccess<MapPawns, Map>("map");
        private static readonly AccessTools.FieldRef<ThingGrid, Map> gridMap =
            AccessTools.FieldRefAccess<ThingGrid, Map>("map");
        private static readonly AccessTools.FieldRef<DynamicDrawManager, Map> drawMap =
            AccessTools.FieldRefAccess<DynamicDrawManager, Map>("map");
        private static readonly AccessTools.FieldRef<DynamicDrawManager, List<Thing>> drawThings =
            AccessTools.FieldRefAccess<DynamicDrawManager, List<Thing>>("drawThings");

        internal static bool Pawn(MapPawns registry, Pawn pawn)
        {
            Map destination = pawnMap(registry);
            if (!Allows(pawn, destination)) return false;
            PawnArrivalComponents.Ensure(pawn, destination);
            return true;
        }
        internal static bool Grid(ThingGrid registry, Thing thing) => Allows(thing, gridMap(registry));
        internal static bool Draw(DynamicDrawManager registry, Thing thing) => Allows(thing, drawMap(registry))
            && (thing is not Verse.Pawn || registry == null || !ReferenceListStorage<Thing>.Contains(drawThings(registry), thing));
        internal static bool Region(Thing thing, Map map) => thing?.def != null && map != null
            && thing.Spawned && !thing.Destroyed && thing.Map == map && thing.Position.InBounds(map) && Allows(thing, map);

        private static bool Allows(Thing thing, Map destination)
        {
            if (thing is not Pawn pawn) return true;
            LihuatGame game = LihuatGame.Current;
            return game == null || game.Lifecycle.AllowsRegistration(pawn) && game.Domains.AllowsSpawn(pawn, destination);
        }
    }
}
