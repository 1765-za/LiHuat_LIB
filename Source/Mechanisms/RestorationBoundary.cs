using HarmonyLib;
using LihuatLib.Core;
using RimWorld;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class RestorationBoundary
    {
        private static readonly AccessTools.FieldRef<Pawn_HealthTracker, Pawn> owner =
            AccessTools.FieldRefAccess<Pawn_HealthTracker, Pawn>("pawn");
        internal static void Install()
        {
            var resurrect = AccessTools.Method(typeof(ResurrectionUtility), nameof(ResurrectionUtility.TryResurrect));
            NativeIlGuards.Guard(resurrect, AccessTools.Method(typeof(RestorationBoundary), nameof(AllowsResurrection)), 0);
            NativeIlGuards.Guard(AccessTools.Method(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.Notify_Resurrected)),
                AccessTools.Method(typeof(RestorationBoundary), nameof(AllowsState)), 0);
            NativeIlGuards.FilterArguments(resurrect, AccessTools.Method(typeof(RestorationBoundary), nameof(Completed)), 0);
        }
        private static bool Allows(Pawn pawn) => DeveloperExecution.Allows(pawn)
            || LihuatGame.Current?.Regeneration.AllowsRestoration(pawn) != false;
        private static bool AllowsResurrection(Pawn pawn) => pawn?.health != null && Allows(pawn);
        private static bool AllowsState(Pawn_HealthTracker health) => Allows(owner(health));
        private static bool Completed(Pawn pawn, bool result)
        {
            if (!result || pawn?.health == null || PawnLife.Dead(pawn) || pawn.Discarded) return false;
            LihuatGame game = LihuatGame.Current;
            if (game == null) return true;
            game.Lifecycle.Restored(pawn);
            if (PawnLife.Dead(pawn) || pawn.Discarded) return false;
            if (pawn.Spawned || Find.WorldPawns?.Contains(pawn) == true) game.Admission.Remember(pawn);
            return true;
        }
    }
}
