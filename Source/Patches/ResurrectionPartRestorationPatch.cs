using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Core;
using LihuatLib.Dispatching;
using Verse;

namespace LihuatLib.Patches
{
    [DispatchTarget(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.Notify_Resurrected))]
    [DispatchOrder(645)]
    internal static class ResurrectionPartRestorationPatch
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            MethodInfo missing = AccessTools.Method(typeof(HediffSet), nameof(HediffSet.GetMissingPartsCommonAncestors));
            MethodInfo restore = AccessTools.Method(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.RestorePart));
            int missingCall = code.FindIndex(instruction => instruction.Calls(missing));
            int restoreCall = code.FindIndex(instruction => instruction.Calls(restore));
            int selection = missingCall < 0 ? -1 : code.FindIndex(missingCall + 1, instruction =>
                instruction.opcode == OpCodes.Call && instruction.operand is MethodInfo method
                && method.DeclaringType == typeof(GenCollection) && method.Name == nameof(GenCollection.FirstOrDefault)
                && method.ReturnType == typeof(Hediff_MissingPart)
                && method.GetParameters() is [var items, var predicate] && items.ParameterType == typeof(List<Hediff_MissingPart>)
                && predicate.ParameterType == typeof(Predicate<Hediff_MissingPart>));
            if (selection < 0 || selection >= restoreCall)
                throw new InvalidOperationException("Resurrection missing-part selection could not be identified.");

            LocalBuilder attempted = generator.DeclareLocal(typeof(HashSet<BodyPartRecord>));
            CodeInstruction select = code[selection];
            var loadAttempted = new CodeInstruction(OpCodes.Ldloca, attempted);
            loadAttempted.labels.AddRange(select.labels);
            loadAttempted.blocks.AddRange(select.blocks);
            select.labels.Clear();
            select.blocks.Clear();
            select.operand = AccessTools.Method(typeof(ResurrectionPartRestorationPatch), nameof(NextMissingPart));
            code.Insert(selection, loadAttempted);
            code.InsertRange(0, new[] { new CodeInstruction(OpCodes.Ldnull), new CodeInstruction(OpCodes.Stloc, attempted) });
            return code;
        }

        private static Hediff_MissingPart NextMissingPart(List<Hediff_MissingPart> missing,
            Predicate<Hediff_MissingPart> eligible, ref HashSet<BodyPartRecord> attempted)
        {
            foreach (Hediff_MissingPart candidate in missing)
                if (candidate?.Part is BodyPartRecord part && eligible(candidate)
                    && (attempted ??= new(ReferenceIdentity<BodyPartRecord>.Instance)).Add(part)) return candidate;
            return null;
        }
    }
}
