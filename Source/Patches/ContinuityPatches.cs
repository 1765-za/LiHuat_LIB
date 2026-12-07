using LihuatLib.Dispatching;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Core;
using LihuatLib.StarBlood;
using Verse;

namespace LihuatLib.Patches
{
    [DispatchTarget(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.SetDead))]
    [DispatchOrder(184)]
    internal static class PawnDeathCommitPatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            FieldInfo state = AccessTools.Field(typeof(Pawn_HealthTracker), "healthState");
            MethodInfo commit = AccessTools.Method(typeof(PawnHealthStateAccess), nameof(PawnHealthStateAccess.Write));
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.StoresField(state))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = commit;
                }
                yield return instruction;
            }
        }
    }

    [DispatchTarget(typeof(Corpse), nameof(Corpse.ExposeData))]
    [DispatchOrder(185)]
    internal static class CorpseSaveOwnershipPatch
    {
        static void Prefix(ThingOwner<Pawn> ___innerContainer, out LookMode? __state)
        {
            __state = null;
            if (Scribe.mode != LoadSaveMode.Saving || ___innerContainer?.Count != 1
                || Find.WorldPawns is not { } world) return;
            Pawn pawn = ___innerContainer[0];
            if (pawn == null || pawn.holdingOwner != ___innerContainer) return;
            LookMode ownership = world.Contains(pawn) ? LookMode.Reference : LookMode.Deep;
            if (___innerContainer.contentsLookMode == ownership) return;
            __state = ___innerContainer.contentsLookMode;
            ___innerContainer.contentsLookMode = ownership;
        }

        static void Finalizer(ThingOwner<Pawn> ___innerContainer, LookMode? __state)
        {
            if (__state.HasValue) ___innerContainer.contentsLookMode = __state.Value;
        }
    }

    [DispatchTarget]
    [DispatchOrder(140)]
    internal static class RegistrationRemovalPatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(MapPawns), nameof(MapPawns.DeRegisterPawn));
            yield return AccessTools.Method(typeof(TickManager), nameof(TickManager.DeRegisterAllTickabilityFor));
        }
        static bool Prefix(Thing __0) => LihuatGame.Current?.Domains.AllowsRegistrationRemoval(__0) != false && !PawnContinuity.BlocksRemoval(__0);
    }
    [DispatchTarget(typeof(ListerThings), nameof(ListerThings.Remove))]
    [DispatchOrder(150)]
    internal static class ListedPawnRemovalPatch
    {
        static bool Prefix(ListerThings __instance, Thing t)
        {
            if (LihuatGame.Current?.Domains.AllowsRegistrationRemoval(t) == false) return false;
            if (!(t is Pawn pawn) || PawnContinuity.Find(pawn)?.Map?.listerThings != __instance) return true;
            return !PawnContinuity.BlocksRemoval(t);
        }
    }
    [DispatchTarget(typeof(ThingGrid), nameof(ThingGrid.Deregister))]
    [DispatchOrder(160)]
    internal static class GriddedPawnRemovalPatch
    {
        static bool Prefix(Thing t) => LihuatGame.Current?.Domains.AllowsRegistrationRemoval(t, true) != false
            && !PawnContinuity.BlocksRemoval(t, movementAllowed: true);
    }
    [DispatchTarget(typeof(ThingGrid), "DeregisterInCell")]
    [DispatchOrder(162)]
    internal static class CellPawnRemovalPatch
    {
        static bool Prefix(ThingGrid __instance, Thing t)
        {
            if (t is not Pawn pawn || PawnContinuity.Find(pawn)?.Map?.thingGrid != __instance) return true;
            return !PawnContinuity.BlocksRemoval(t, movementAllowed: true);
        }
    }
    [DispatchTarget]
    [DispatchOrder(170)]
    internal static class LivingCorpsePatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (MethodInfo method in AccessTools.GetDeclaredMethods(typeof(Pawn)))
                if (method.Name == nameof(Pawn.MakeCorpse)) yield return method;
        }
        static bool Prefix(Pawn __instance, ref Corpse __result)
        {
            if (!PawnContinuity.Protects(__instance)) return true;
            __result = null;
            return false;
        }
    }
    [DispatchTarget(typeof(Corpse), nameof(Corpse.InnerPawn), DispatchMember.Setter)]
    [DispatchOrder(180)]
    internal static class CorpseOccupantPatch
    {
        static bool Prefix(Pawn value) => !PawnContinuity.Protects(value);
    }
}
