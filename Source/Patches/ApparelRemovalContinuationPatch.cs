using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using RimWorld;
using Verse.AI;

namespace LihuatLib.Patches
{
    [DispatchTarget]
    [DispatchOrder(537)]
    internal static class ApparelRemovalContinuationPatch
    {
        private static readonly MethodInfo drop = AccessTools.Method(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.TryDrop),
            new[] { typeof(Apparel), typeof(Apparel).MakeByRefType() });

        private static MethodBase TargetMethod()
        {
            var reader = new LifeIlReader();
            return AccessTools.GetDeclaredMethods(typeof(JobDriver_RemoveApparel))
                .Single(method => method.ReturnType == typeof(void) && method.GetParameters().Length == 0
                    && reader.Read(method)?.Any(line => line.Calls(drop)) == true);
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            LocalBuilder job = generator.DeclareLocal(typeof(Job));
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(typeof(JobDriver), nameof(JobDriver.job)));
            yield return new CodeInstruction(OpCodes.Stloc, job);
            int replaced = 0;
            foreach (CodeInstruction line in instructions)
            {
                yield return line;
                if (!line.Calls(drop)) continue;
                Label current = generator.DefineLabel();
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldloc, job);
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(JobContinuation), nameof(JobContinuation.Owns)));
                yield return new CodeInstruction(OpCodes.Brtrue, current);
                yield return new CodeInstruction(OpCodes.Pop);
                yield return new CodeInstruction(OpCodes.Ret);
                var continuation = new CodeInstruction(OpCodes.Nop);
                continuation.labels.Add(current);
                yield return continuation;
                replaced++;
            }
            if (replaced != 1) throw new InvalidOperationException("Apparel removal continuation changed.");
        }
    }
}
