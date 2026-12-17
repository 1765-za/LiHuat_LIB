using System;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class PawnAdmissionWrites
    {
        private static readonly FieldInfo mapState = AccessTools.Field(typeof(Thing), "mapIndexOrState");
        private static readonly FieldInfo discarded = AccessTools.Field(typeof(Pawn), nameof(Pawn.markedForDiscard));
        private static readonly FieldInfo healthState = AccessTools.Field(typeof(Pawn_HealthTracker), "healthState");
        private static readonly FieldInfo healthTracker = AccessTools.Field(typeof(Pawn), nameof(Pawn.health));
        private static readonly FieldInfo holdingOwner = AccessTools.Field(typeof(Thing), nameof(Thing.holdingOwner));
        private static readonly FieldInfo position = AccessTools.Field(typeof(Thing), "positionInt");
        private static readonly FieldInfo thingId = AccessTools.Field(typeof(Thing), nameof(Thing.thingIDNumber));
        private static readonly AccessTools.FieldRef<Pawn_HealthTracker, Pawn> healthOwner =
            AccessTools.FieldRefAccess<Pawn_HealthTracker, Pawn>("pawn");

        private static bool IsProtectedField(FieldInfo field) => field == mapState || field == discarded
            || field == healthState || field == healthTracker
            || field == holdingOwner || field == position || field == thingId;

        private static Pawn ResolvePawn(object target) => target as Pawn
            ?? (target is Pawn_HealthTracker health ? healthOwner(health) : null);

        internal static bool Allows(FieldInfo field, object target, object value)
        {
            if (!IsProtectedField(field) || Scribe.mode == LoadSaveMode.LoadingVars) return true;
            LihuatGame game = LihuatGame.Current;
            if (game == null) return true;
            Pawn pawn = ResolvePawn(target);
            if (pawn == null || OperationScope.Terminates(pawn) || DeveloperExecution.Allows(pawn)) return true;
            if (ErasureObservers.Contains(pawn))
            {
                if (field == mapState) return value != null && Convert.ToInt32(value) == -3;
                if (field == discarded) return value is true;
                if (field == healthState) return value != null && Convert.ToInt32(value) == (int)PawnHealthState.Dead;
                if (field == holdingOwner) return value == null;
                return false;
            }
            if (field == mapState && value != null && Convert.ToInt32(value) >= 0)
                return game.Lifecycle.AllowsGeneration() || game.Lifecycle.AllowsRegistration(pawn);
            if ((field == healthState && value != null && Convert.ToInt32(value) != (int)PawnHealthState.Dead
                    || field == healthTracker) && PawnLife.Dead(pawn)
                || field == discarded && value is false && pawn.Discarded)
                return game.Regeneration.AllowsRestoration(pawn);
            if (field == holdingOwner && value != null && (PawnLife.Dead(pawn) || pawn.Discarded) && !game.Admission.AllowsRestore(pawn))
                return false;
            if (field == thingId && game.Lifecycle.DeniesDirectRegistration(pawn))
                return false;
            return true;
        }

        internal static bool AllowsAddress(FieldInfo field, object target)
        {
            if (!IsProtectedField(field) || target == null || Scribe.mode == LoadSaveMode.LoadingVars) return true;
            Pawn pawn = ResolvePawn(target);
            if (pawn == null || OperationScope.Terminates(pawn) || DeveloperExecution.Allows(pawn)) return true;
            if (ErasureObservers.Contains(pawn)) return false;
            LihuatGame game = LihuatGame.Current;
            if (game == null) return true;
            if (game.Lifecycle.DeniesDirectRegistration(pawn)) return false;
            if ((PawnLife.Dead(pawn) || pawn.Discarded) && !game.Admission.AllowsRestore(pawn)) return false;
            if (field == mapState && !pawn.Spawned && !game.Admission.AllowsArrival(pawn)) return false;
            return true;
        }
    }
}
