using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Integrations
{
    internal static class MiliraFlightIntegration
    {
        internal static void Install()
        {
            var type = AccessTools.TypeByName("Milira.MiliraPawnFlyer");
            if (type == null) return;
            PawnFlightBoundary.RegisterFlight(type);
            var tick = AccessTools.DeclaredMethod(type, "Tick");
            if (tick != null)
                NativeDispatcher.Register(tick, transpiler: new DispatchMethod(typeof(MiliraFlightIntegration), nameof(SinglePassengerTick)));
        }

        private static IEnumerable<CodeInstruction> SinglePassengerTick(IEnumerable<CodeInstruction> instructions)
        {
            var tick = AccessTools.Method(typeof(ThingOwner), nameof(ThingOwner.DoTick), System.Type.EmptyTypes);
            bool inner = false;
            foreach (var line in instructions)
            {
                // In 1.7 Thing.DoTick already ticks the directly held contents after Tick.
                if (inner && tick != null && line.Calls(tick))
                    yield return new CodeInstruction(line) { opcode = OpCodes.Pop, operand = null };
                else
                    yield return line;
                inner = line.opcode == OpCodes.Ldfld && line.operand is FieldInfo field
                    && field.Name == "innerContainer" && field.DeclaringType?.FullName == "Milira.MiliraPawnFlyer";
            }
        }
    }
}
