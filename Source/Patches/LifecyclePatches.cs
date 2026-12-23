using LihuatLib.Dispatching;
using System.Collections.Generic;
using System.Reflection;
using System;
using HarmonyLib;
using RimWorld;
using Verse;

namespace LihuatLib.Patches
{
    [DispatchTarget(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.ShouldBeDead))]
    [DispatchOrder(500)]
    internal static class ShouldDieEntryPatch
    {
        [DispatchPriority(int.MinValue)]
        static void Postfix(Pawn ___pawn, ref bool __result)
        {
            if (__result && LihuatGame.Current?.Lifecycle.Blocks(___pawn, DestructiveEntry.ShouldBeDead) == true) __result = false;
        }
    }
    [DispatchTarget]
    [DispatchOrder(509)]
    internal static class ProtectedPossessionsPatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.DestroyAllEquipment));
            yield return AccessTools.DeclaredMethod(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.DestroyAll));
            yield return AccessTools.DeclaredMethod(typeof(Pawn_InventoryTracker), nameof(Pawn_InventoryTracker.DestroyAll));
        }

        // ClearAndDestroyContents removes each item even if its Destroy call is rejected.
        static bool Prefix(Pawn ___pawn) => !StarBlood.PawnContinuity.Protects(___pawn);
    }

    [DispatchTarget]
    [DispatchOrder(510)]
    internal static class RuntimeComponentRemovalPatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(PawnComponentsUtility), nameof(PawnComponentsUtility.RemoveComponentsOnKilled));
            yield return AccessTools.Method(typeof(PawnComponentsUtility), nameof(PawnComponentsUtility.RemoveComponentsOnDespawned));
        }
        static bool Prefix(Pawn pawn, MethodBase __originalMethod) => Mechanisms.LifecycleComponentRelease.Allowed(pawn,
            __originalMethod.Name == nameof(PawnComponentsUtility.RemoveComponentsOnKilled))
            && LihuatGame.Current?.Lifecycle.AllowsComponentRemoval(pawn) != false;
    }
}
