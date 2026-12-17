using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Patches
{
    [DispatchTarget]
    [DispatchOrder(536)]
    internal static class PawnGenerationCallbackPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (string name in new[] { "Tick", "TickInterval", "TickRare", "TickLong", "PostApplyDamage", "Destroy" })
                yield return AccessTools.DeclaredMethod(typeof(ThingWithComps), name);
            yield return AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), "MakeDowned");
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            foreach (CodeInstruction line in instructions)
            {
                if ((line.opcode == OpCodes.Call || line.opcode == OpCodes.Callvirt) && line.operand is MethodInfo called
                    && PawnGenerationCallbacks.Replacement(called) is MethodInfo replacement)
                {
                    line.opcode = OpCodes.Call;
                    line.operand = replacement;
                    replaced++;
                }
                yield return line;
            }
            if (replaced != 1) throw new InvalidOperationException("Pawn generation callback dispatch changed.");
        }
    }
}
