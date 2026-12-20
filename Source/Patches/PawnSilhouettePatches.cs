using LihuatLib.Dispatching;
using Verse;

namespace LihuatLib.Patches
{
    [DispatchTarget(typeof(SilhouetteUtility), nameof(SilhouetteUtility.ShouldDrawSilhouette))]
    [DispatchOrder(425)]
    internal static class PawnSilhouettePatch
    {
        static void Postfix(Thing thing, ref bool __result)
        {
            // Highlight eligibility is cached per tick, but the graphic can become ready between frames.
            if (__result && thing is Pawn pawn && pawn.Drawer?.renderer?.SilhouetteGraphic == null)
                __result = false;
        }
    }

    [DispatchTarget(typeof(Graphic_PawnBodySilhouette), nameof(Graphic_PawnBodySilhouette.DrawWorker))]
    [DispatchOrder(426)]
    internal static class PawnBodySilhouettePatch
    {
        static bool Prefix(Thing thing, Pawn ___lastPawn)
        {
            if (thing is not Mote mote) return true;
            Thing target = mote.link1.Target.Thing;
            Pawn pawn = (target as Corpse)?.InnerPawn ?? target as Pawn ?? ___lastPawn;
            PawnRenderTree tree = pawn?.Drawer?.renderer?.renderTree;
            // A resolved tree need not contain a body graphic. Leave unresolved trees to the renderer.
            return tree?.Resolved != true || tree.BodyGraphic != null;
        }
    }
}
