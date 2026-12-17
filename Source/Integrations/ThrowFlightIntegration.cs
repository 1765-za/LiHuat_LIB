using System;
using HarmonyLib;
using LihuatLib.Core;
using LihuatLib.Mechanisms;
using LihuatLib.StarBlood;
using Verse;
using Verse.AI;

namespace LihuatLib.Integrations
{
    internal static class ThrowFlightIntegration
    {
        private sealed class Release
        {
            internal Pawn Passenger;
            internal Pawn Carrier;
            internal Map Map;
            internal Release Previous;
        }

        [ThreadStatic] private static Release current;
        private static Type thrownPawn;

        internal static void Install()
        {
            var warning = AccessTools.TypeByName("CarnifexAbility.Thing_OldOneEyeImpaleThrowWarning");
            if (warning != null && AccessTools.DeclaredMethod(warning, "ExecuteThrow", new[] { typeof(Pawn), typeof(IntVec3) }) is { } execute)
                NativeIlGuards.Guard(execute, AccessTools.Method(typeof(ThrowFlightIntegration), nameof(AllowThrow)), 1, 2);

            var driver = AccessTools.TypeByName("StrangeTales.Hachishaku.JobDriver_HachishakuGrabThrow");
            if (driver == null) return;
            thrownPawn = AccessTools.TypeByName("StrangeTales.Hachishaku.HachishakuThrownPawn");
            if (AccessTools.DeclaredMethod(driver, "PickUpVictim", Type.EmptyTypes) is { } pickup)
                NativeIlGuards.Guard(pickup, AccessTools.Method(typeof(ThrowFlightIntegration), nameof(AllowPickup)), 0);
            if (thrownPawn != null && AccessTools.DeclaredMethod(driver, "ThrowVictim", Type.EmptyTypes) is { } release)
                NativeIlGuards.Scoped(release, AccessTools.Method(typeof(ThrowFlightIntegration), nameof(Begin)), new[] { 0 },
                    AccessTools.Method(typeof(ThrowFlightIntegration), nameof(End)), Array.Empty<int>());
        }

        private static bool AllowThrow(Pawn pawn, IntVec3 destination)
        {
            if (pawn == null || pawn.Destroyed || pawn.Discarded || PawnLife.Dead(pawn)) return false;
            var game = LihuatGame.Current;
            return !PawnContinuity.Protects(pawn) && game?.Lifecycle.AllowsForcedUnspawn(pawn) != false
                && game?.Lifecycle.AllowsRegistration(pawn) != false && game?.Domains.AllowsDeparture(pawn) != false
                && game?.Lifecycle.AllowsFlight(pawn, null, destination, null) != false;
        }

        private static bool AllowPickup(JobDriver driver)
        {
            Pawn passenger = driver.job?.targetA.Pawn;
            if (passenger == null || AllowThrow(passenger, driver.pawn.Position)) return true;
            if (driver.pawn.jobs?.curDriver == driver) driver.pawn.jobs.EndCurrentJob(JobCondition.Incompletable);
            return false;
        }

        private static bool Begin(JobDriver driver, out Release state)
        {
            state = null;
            Pawn carrier = driver.pawn, passenger = driver.job?.targetA.Pawn;
            if (carrier?.Map == null || passenger == null || passenger.Spawned || carrier.carryTracker?.CarriedThing != passenger
                || passenger.holdingOwner != carrier.carryTracker.innerContainer) return true;
            if (!AllowPickup(driver)) return false;
            current = state = new Release { Passenger = passenger, Carrier = carrier, Map = carrier.Map, Previous = current };
            return true;
        }

        private static void End(Release state)
        {
            if (state != null) current = state.Previous;
        }

        internal static Map ReleaseMap(Pawn pawn, ThingDef def)
            => current != null && current.Passenger == pawn && def?.thingClass == thrownPawn
                && pawn.holdingOwner == null && !pawn.Spawned && current.Carrier.Map == current.Map
                && Find.WorldPawns?.Contains(pawn) != true ? current.Map : null;

        internal static IntVec3 ReleaseCell(IntVec3 fallback) => current?.Carrier?.Position ?? fallback;
    }
}
