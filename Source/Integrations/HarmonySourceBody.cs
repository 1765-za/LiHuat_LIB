using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Mechanisms;
using LihuatLib.Dispatching;

namespace LihuatLib.Integrations
{
    internal static class HarmonySourceBody
    {
        private static readonly MethodInfo getBody = AccessTools.Method(typeof(MethodBase), nameof(MethodBase.GetMethodBody));
        private static readonly MethodInfo sourceBody = AccessTools.Method(typeof(HarmonySourceBody), nameof(Read));
        [ThreadStatic] private static int originalReadDepth;
        private static bool installed;

        internal static void Install()
        {
            if (installed) return;
            Assembly harmony = typeof(Harmony).Assembly;
            Type reader = harmony.GetType("HarmonyLib.MethodBodyReader", true);
            Type copier = harmony.GetType("HarmonyLib.MethodCopier", false);
            MethodInfo copy = AccessTools.Method(harmony.GetType("MonoMod.Utils.DynamicMethodDefinition", true), "_CopyMethodToDefinition");
            NativeDispatcher.Register(HarmonyBodyPublication.SourceReader,
                prefix: new DispatchMethod(typeof(HarmonySourceBody), nameof(CapturedBody)));
            NativeDispatcher.Register(copy, transpiler: new DispatchMethod(typeof(HarmonySourceBody), nameof(Transpiler)));
            NativeDispatcher.Register(AccessTools.DeclaredMethod(reader, "FinalizeILCodes"),
                prefix: new DispatchMethod(typeof(HarmonySourceBody), nameof(IncludeTransforms)));
            MethodInfo getInstructions = copier == null ? null : AccessTools.DeclaredMethod(copier, "GetInstructions",
                new[] { typeof(ILGenerator), typeof(MethodBase), typeof(int) });
            if (getInstructions != null)
            {
                NativeIlGuards.Scoped(getInstructions,
                    AccessTools.Method(typeof(HarmonySourceBody), nameof(EnterOriginalRead)), new[] { 2 },
                    AccessTools.Method(typeof(HarmonySourceBody), nameof(ExitOriginalRead)), Array.Empty<int>());
            }
            if (Configuration.HighMechanismPolicy.NativeProtection)
            {
                Type creator = harmony.GetType("HarmonyLib.MethodCreator", false);
                MethodInfo createReplacement = creator == null ? null : AccessTools.DeclaredMethod(creator, "CreateReplacement", Type.EmptyTypes);
                if (createReplacement != null && createReplacement.ReturnType == typeof((MethodInfo, Dictionary<int, CodeInstruction>)))
                {
                    NativeIlGuards.Scoped(createReplacement,
                        AccessTools.Method(typeof(HarmonySourceBody), nameof(EnterHarmonyCompilation)), Array.Empty<int>(),
                        AccessTools.Method(typeof(HarmonySourceBody), nameof(ExitHarmonyCompilation)), Array.Empty<int>());
                }
                Type codeTranspiler = harmony.GetType("HarmonyLib.CodeTranspiler", false);
                MethodInfo getResult = codeTranspiler == null ? null : AccessTools.DeclaredMethod(codeTranspiler, "GetResult",
                    new[] { typeof(ILGenerator), typeof(MethodBase) });
                if (getResult != null && getResult.ReturnType == typeof(List<CodeInstruction>))
                {
                    NativeIlGuards.Scoped(getResult,
                        AccessTools.Method(typeof(HarmonySourceBody), nameof(EnterHarmonyTranspiler)), Array.Empty<int>(),
                        AccessTools.Method(typeof(HarmonySourceBody), nameof(ExitHarmonyTranspiler)), Array.Empty<int>());
                }
            }
            NativeIlGuards.OnScopeCommitted(() => installed = true);
        }

        private static bool EnterOriginalRead(int maxTranspilers, out bool entered, out List<CodeInstruction> result)
        {
            result = null;
            entered = maxTranspilers == 0;
            if (entered) originalReadDepth++;
            return true;
        }

        private static void ExitOriginalRead(bool entered)
        {
            if (entered) originalReadDepth--;
        }

        private static bool EnterHarmonyCompilation(out bool entered, out (MethodInfo, Dictionary<int, CodeInstruction>) result)
        {
            result = default;
            entered = true;
            ScannerSuppressionRegistry.EnterHarmonyCompilation();
            return true;
        }

        private static void ExitHarmonyCompilation(bool entered)
        {
            if (entered) ScannerSuppressionRegistry.ExitHarmonyCompilation();
        }

        private static bool EnterHarmonyTranspiler(out bool entered, out List<CodeInstruction> result)
        {
            result = null;
            entered = true;
            ScannerSuppressionRegistry.EnterHarmonyTranspiler();
            return true;
        }

        private static void ExitHarmonyTranspiler(bool entered)
        {
            if (entered) ScannerSuppressionRegistry.ExitHarmonyTranspiler();
        }

        private static void IncludeTransforms(MethodBase ___method, ref List<MethodInfo> transpilers)
        {
            // PatchProcessor.GetOriginalInstructions requests zero transpilers; do not leak DynamicMethod rewrites into read-only IL inspection.
            if (originalReadDepth > 0) return;
            NativeDispatcher.IncludeTransforms(___method, ref transpilers);
        }

        private static MethodBody Read(MethodBase method) => NativeRuntime.SourceBody(method);

        private static bool CapturedBody(MethodBase method, ref MethodBody __result)
        {
            if (ScannerSuppressionRegistry.IsActive && !ScannerSuppressionBoundary.AllowMethodBodyRead(method))
            {
                __result = null;
                return false;
            }
            MethodBody body = NativeRuntime.CapturedSourceBody(method);
            if (body == null) return true;
            __result = body;
            return false;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int reads = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.Calls(getBody))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = sourceBody;
                    reads++;
                }
                yield return instruction;
            }
            if (reads != 1) throw new InvalidOperationException("Harmony source-body reader changed.");
        }
    }
}
