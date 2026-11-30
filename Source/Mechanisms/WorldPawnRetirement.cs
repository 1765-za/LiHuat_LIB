using HarmonyLib;
using LihuatLib.Core;
using RimWorld.Planet;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal sealed class WorldPawnRetirement
    {
        private static readonly AccessTools.FieldRef<Thing, sbyte> mapState = AccessTools.FieldRefAccess<Thing, sbyte>("mapIndexOrState");
        private readonly WorldRegistrationStorage.Snapshot source;
        internal Pawn Pawn => source.Pawn;
        internal bool Allowed;

        internal WorldPawnRetirement(WorldPawns world, Pawn pawn) => source = new WorldRegistrationStorage.Snapshot(world, pawn);

        internal void Finish()
        {
            int state = mapState(Pawn);
            if (!source.Present || state == -3) return;
            Pawn.markedForDiscard = false;
            if (state >= 0 || Pawn.holdingOwner != null || WorldRegistrationStorage.Process(source.World, Pawn, false)) return;
            WorldRegistrationStorage.Restore(source, state == -2 || PawnLife.Dead(Pawn));
        }

        internal static void DiscardDestroyed(Pawn pawn, bool silentlyRemoveReferences)
        {
            if (mapState(pawn) == -2) pawn.Discard(silentlyRemoveReferences);
        }
    }
}
