using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Core;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using RimWorld.Planet;
using Verse;

namespace LihuatLib.Patches
{
    [DispatchTarget(typeof(WorldPawns), nameof(WorldPawns.RemoveAndDiscardPawnViaGC))]
    [DispatchOrder(538)]
    internal static class WorldPawnRetirementPatch
    {
        private static bool Prefix(WorldPawns __instance, Pawn p, out WorldPawnRetirement __state)
        {
            __state = new WorldPawnRetirement(__instance, p);
            return __state.Allowed = LihuatGame.Current?.Lifecycle.Before(p, DestructiveEntry.WorldGC) != false;
        }

        private static Exception Finalizer(Exception __exception, WorldPawnRetirement __state)
        {
            if (__state == null) return __exception;
            __state.Finish();
            if (__exception == null && __state.Allowed) LihuatGame.Current?.Lifecycle.After(__state.Pawn, DestructiveEntry.WorldGC);
            return __exception;
        }
    }

    [DispatchTarget(typeof(WorldPawns), "DiscardPawn")]
    [DispatchOrder(539)]
    internal static class WorldPawnDiscardPatch
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo discard = AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.Discard));
            MethodInfo continuation = AccessTools.Method(typeof(WorldPawnRetirement), nameof(WorldPawnRetirement.DiscardDestroyed));
            int replaced = 0;
            foreach (CodeInstruction line in instructions)
            {
                if (line.Calls(discard))
                {
                    line.opcode = OpCodes.Call;
                    line.operand = continuation;
                    replaced++;
                }
                yield return line;
            }
            if (replaced != 1) throw new InvalidOperationException("World pawn discard continuation changed.");
        }
    }
}
