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
        private static bool installed;

        internal static void Install()
        {
            if (installed) return;
            Assembly harmony = typeof(Harmony).Assembly;
            Type reader = harmony.GetType("HarmonyLib.MethodBodyReader", true);
            MethodInfo copy = AccessTools.Method(harmony.GetType("MonoMod.Utils.DynamicMethodDefinition", true), "_CopyMethodToDefinition");
            NativeDispatcher.Register(HarmonyBodyPublication.SourceReader,
                prefix: new DispatchMethod(typeof(HarmonySourceBody), nameof(CapturedBody)));
            NativeDispatcher.Register(copy, transpiler: new DispatchMethod(typeof(HarmonySourceBody), nameof(Transpiler)));
            NativeDispatcher.Register(AccessTools.DeclaredMethod(reader, "FinalizeILCodes"),
                prefix: new DispatchMethod(typeof(HarmonySourceBody), nameof(IncludeTransforms)));
            NativeIlGuards.OnScopeCommitted(() => installed = true);
        }

        private static void IncludeTransforms(MethodBase ___method, ref List<MethodInfo> transpilers) =>
            NativeDispatcher.IncludeTransforms(___method, ref transpilers);

        private static MethodBody Read(MethodBase method) => NativeRuntime.SourceBody(method);

        private static bool CapturedBody(MethodBase method, ref MethodBody __result)
        {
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
