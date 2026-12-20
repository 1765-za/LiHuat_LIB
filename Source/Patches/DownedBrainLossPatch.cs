using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Dispatching;
using RimWorld;
using Verse;

namespace LihuatLib.Patches
{
    [DispatchTarget(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.CheckForStateChange))]
    [DispatchOrder(644)]
    internal static class DownedBrainLossPatch
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            MethodInfo getBrain = AccessTools.Method(typeof(HediffSet), nameof(HediffSet.GetBrain));
            MethodInfo chance = AccessTools.Method(typeof(Rand), nameof(Rand.Chance), new[] { typeof(float) });
            FieldInfo missing = AccessTools.Field(typeof(HediffDefOf), nameof(HediffDefOf.MissingBodyPart));
            MethodInfo add = AccessTools.Method(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.AddHediff),
                new[] { typeof(HediffDef), typeof(BodyPartRecord), typeof(DamageInfo?), typeof(DamageWorker.DamageResult) });
            int brain = code.FindIndex(line => line.Calls(getBrain));
            int roll = brain < 0 ? -1 : code.FindLastIndex(brain, line => line.Calls(chance));
            if (roll < 0 || brain < 5 || brain + 3 >= code.Count || !code[brain - 5].LoadsField(missing)
                || code[brain + 1].opcode != OpCodes.Ldarg_1 || code[brain + 2].opcode != OpCodes.Ldnull
                || !code[brain + 3].Calls(add)
                || (code[roll + 1].opcode != OpCodes.Brfalse && code[roll + 1].opcode != OpCodes.Brfalse_S)
                || code[roll + 1].operand is not Label downed || !code.Skip(brain + 4).Any(line => line.labels.Contains(downed)))
            {
                Log.Warning("[LihuatLib] Could not identify the death-on-downed brain loss branch.");
                return code;
            }

            // Losing the brain can re-enter the downing check before MakeDowned runs.
            // Drop the part, def and tracker already on the stack and take the ordinary downing path.
            Label present = generator.DefineLabel();
            code[brain + 1].labels.Add(present);
            code.InsertRange(brain + 1, new[]
            {
                new CodeInstruction(OpCodes.Dup),
                new CodeInstruction(OpCodes.Brtrue, present),
                new CodeInstruction(OpCodes.Pop),
                new CodeInstruction(OpCodes.Pop),
                new CodeInstruction(OpCodes.Pop),
                new CodeInstruction(OpCodes.Br, downed)
            });
            return code;
        }
    }
}
