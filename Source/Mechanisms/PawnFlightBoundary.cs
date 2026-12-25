using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Domains;
using RimWorld;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class PawnFlightBoundary
    {
        internal static void Install() => RegisterFlight(typeof(PawnFlyer));

        internal static void RegisterFlight(Type root)
        {
            var factories = new HashSet<MethodInfo>();
            var methods = new HashSet<MethodInfo>();
            RegisterFactory(root, factories);
            Register(root, root, methods);
            foreach (Type type in root.AllSubclassesNonAbstract())
            {
                RegisterFactory(type, factories);
                Register(root, type, methods);
            }
        }

        private static void RegisterFactory(Type type, HashSet<MethodInfo> factories)
        {
            foreach (MethodInfo factory in AccessTools.GetDeclaredMethods(type))
            {
                if (!factory.IsStatic || factory.Name != nameof(PawnFlyer.MakeFlyer)
                    || factory.ContainsGenericParameters || !typeof(Thing).IsAssignableFrom(factory.ReturnType)
                    || NuclearModeBoundary.IsNeutralized(factory.DeclaringType?.Assembly)
                    || !factories.Add(factory))
                    continue;
                ParameterInfo[] parameters = factory.GetParameters();
                if (parameters.Length < 3 || parameters[1].ParameterType != typeof(Pawn)
                    || parameters[2].ParameterType != typeof(IntVec3))
                    continue;
                NativeDispatcher.Register(factory, transpiler: new DispatchMethod(typeof(PawnFlightBoundary), nameof(Takeoff))
                    { order = 643, priority = Priority.First });
                MethodInfo begin;
                int[] beginArgs;
                if (parameters.Length > 7 && parameters[0].ParameterType == typeof(ThingDef) && parameters[7].ParameterType == typeof(Ability))
                {
                    begin = AccessTools.Method(typeof(PawnFlightRules), nameof(PawnFlightRules.BeginTakeoffWithAbility)).MakeGenericMethod(factory.ReturnType);
                    beginArgs = new[] { 0, 1, 2, 7 };
                }
                else if (parameters[0].ParameterType == typeof(ThingDef))
                {
                    begin = AccessTools.Method(typeof(PawnFlightRules), nameof(PawnFlightRules.BeginTakeoffWithDef)).MakeGenericMethod(factory.ReturnType);
                    beginArgs = new[] { 0, 1, 2 };
                }
                else
                {
                    begin = AccessTools.Method(typeof(PawnFlightRules), nameof(PawnFlightRules.BeginTakeoff)).MakeGenericMethod(factory.ReturnType);
                    beginArgs = new[] { 1, 2 };
                }
                NativeIlGuards.Scoped(factory, begin, beginArgs,
                    AccessTools.Method(typeof(PawnFlightRules), nameof(PawnFlightRules.End)), Array.Empty<int>());
            }
        }
        private static IEnumerable<CodeInstruction> Takeoff(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo depart = AccessTools.Method(typeof(PawnFlightRules), nameof(PawnFlightRules.Depart));
            foreach (CodeInstruction line in instructions)
            {
                if ((line.opcode == OpCodes.Call || line.opcode == OpCodes.Callvirt) && line.operand is MethodInfo method
                    && method.Name == nameof(Thing.DeSpawn) && typeof(Entity).IsAssignableFrom(method.DeclaringType))
                {
                    line.opcode = OpCodes.Call;
                    line.operand = depart;
                }
                yield return line;
            }
        }
        private static void Register(Type root, Type type, HashSet<MethodInfo> methods)
        {
            foreach (string name in new[] { "RespawnPawn", nameof(PawnFlyer.SpawnSetup), "Tick", "TickInterval", "get_DrawPos", "DrawAt", nameof(PawnFlyer.DynamicDrawPhaseAt) })
            {
                MethodInfo method = NativeIlGuards.Definition(AccessTools.Method(type, name));
                if (method?.GetMethodBody() == null || !root.IsAssignableFrom(method.DeclaringType)
                    || NuclearModeBoundary.IsNeutralized(method.DeclaringType?.Assembly) || !methods.Add(method)) continue;
                if (name == "RespawnPawn")
                    NativeIlGuards.Scoped(method, AccessTools.Method(typeof(PawnFlightRules), nameof(PawnFlightRules.BeginLanding)), new[] { 0 },
                        AccessTools.Method(typeof(PawnFlightRules), nameof(PawnFlightRules.End)), Array.Empty<int>());
                else NativeIlGuards.Guard(method, AccessTools.Method(typeof(PawnFlightRules),
                    name == "get_DrawPos" || name == "DrawAt" || name == nameof(PawnFlyer.DynamicDrawPhaseAt)
                        ? nameof(PawnFlightRules.HasPassenger) : nameof(PawnFlightRules.KeepValid)), 0);
            }
        }
    }
}
