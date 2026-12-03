using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class RegenerationFactorySites
    {
        internal static IEnumerable<(int Call, int KindRead)> Find(List<CodeInstruction> code, MethodInfo factory)
        {
            if (code == null) yield break;
            for (int i = 0; i < code.Count; i++)
            {
                if (code[i].opcode != OpCodes.Call || !Equals(code[i].operand, factory) || !HandlesMissingPawn(code, i)) continue;
                int input = AvailabilityIlPatterns.Input(code, i, factory, 0);
                int read = AvailabilityIlPatterns.Origin(code, input);
                if (read < 0 || !KindRead(code[read]) || !StraightLine(code, input + 1, i)) continue;
                if (read != input)
                {
                    // The Pawn follows the same assignment as its kind, even when the source local is reused.
                    int store = read + 1;
                    while (store < input && code[store].opcode == OpCodes.Nop) store++;
                    if (store >= input || !code[store].opcode.Name.StartsWith("stloc", StringComparison.Ordinal)
                        || !LoadsLocal(code[input]) || AvailabilityIlPatterns.Index(code[store]) != AvailabilityIlPatterns.Index(code[input])
                        || !StraightLine(code, read + 1, store)) continue;
                }
                yield return (i, read);
            }
        }

        private static bool KindRead(CodeInstruction line) => line.opcode == OpCodes.Ldfld && line.operand is FieldInfo field
            && field.DeclaringType == typeof(Pawn) && field.Name == nameof(Pawn.kindDef);

        private static bool StraightLine(List<CodeInstruction> code, int first, int last)
        {
            for (int i = first; i <= last; i++)
                if (code[i].labels.Count != 0 || code[i].blocks.Count != 0) return false;
            return true;
        }

        private static bool LoadsLocal(CodeInstruction line) => line.opcode.Name.StartsWith("ldloc", StringComparison.Ordinal)
            && line.opcode != OpCodes.Ldloca && line.opcode != OpCodes.Ldloca_S;

        private static bool HandlesMissingPawn(List<CodeInstruction> code, int call)
        {
            int next = call + 1;
            if (next >= code.Count || code[next].labels.Count != 0) return false;
            if (code[next].opcode == OpCodes.Dup) next++;
            else
            {
                if (next + 1 >= code.Count || !code[next].opcode.Name.StartsWith("stloc", StringComparison.Ordinal)
                    || !LoadsLocal(code[next + 1]) || AvailabilityIlPatterns.Index(code[next]) != AvailabilityIlPatterns.Index(code[next + 1])) return false;
                next += 2;
            }
            return next < code.Count && (code[next].opcode == OpCodes.Brfalse || code[next].opcode == OpCodes.Brfalse_S
                || code[next].opcode == OpCodes.Brtrue || code[next].opcode == OpCodes.Brtrue_S)
                && StraightLine(code, call + 1, next);
        }
    }
}
