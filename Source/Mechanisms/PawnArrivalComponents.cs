using RimWorld;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class PawnArrivalComponents
    {
        internal static void Ensure(Pawn pawn, Map destination)
        {
            if (pawn.rotationTracker != null && pawn.natives != null && pawn.pather != null
                && pawn.stances != null && pawn.jobs != null && pawn.mindState != null && pawn.thinker != null) return;
            if (pawn.Dead || !pawn.Spawned || pawn.Map != destination) return;

            bool rotationMissing = pawn.rotationTracker == null;
            bool pathMissing = pawn.pather == null;
            PawnComponentsUtility.CreateInitialComponents(pawn);
            PawnComponentsUtility.AddComponentsForSpawn(pawn);
            if (rotationMissing) pawn.rotationTracker.Notify_Spawned();
            if (pathMissing) pawn.pather.ResetToCurrentPosition();
            pawn.Drawer.Notify_Spawned();
        }
    }
}
