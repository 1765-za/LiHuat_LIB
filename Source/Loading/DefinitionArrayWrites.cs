using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Mechanisms;

namespace LihuatLib.Loading
{
    internal static class DefinitionArrayWrites
    {
        private static readonly Dictionary<MethodInfo, MethodInfo> replacements = new();
        internal static bool Selected(MethodInfo method) => method.DeclaringType == typeof(Array)
            && method.Name is "Copy" or "ConstrainedCopy" or "Clear" or "SetValue";
        internal static MethodInfo Replacement(MethodInfo method)
        {
            if (!Selected(method)) return null;
            if (replacements.TryGetValue(method, out MethodInfo replacement)) return replacement;
            int argument = method.IsStatic ? Array.FindIndex(method.GetParameters(), parameter => parameter.ParameterType == typeof(Array)
                && parameter.Name is "destinationArray" or "array") : 0;
            if (argument < 0) return null;
            DynamicMethod call = IndependentIl.New(method);
            ILGenerator il = call.GetILGenerator();
            for (short i = 0; i < IndependentIl.Parameters(method).Length; i++) il.Emit(OpCodes.Ldarg, i);
            il.Emit(method.IsStatic ? OpCodes.Call : OpCodes.Callvirt, method);
            il.Emit(OpCodes.Ret);
            replacement = IndependentIl.Guard(method, call, AccessTools.Method(typeof(DefinitionArrayWrites), nameof(Allowed)), new[] { argument });
            replacements.Add(method, replacement);
            return replacement;
        }
        private static bool Allowed(Array array) => DefinitionLoadBoundary.Registry.AllowsCollection(array, false);
        internal static void SetReference(object[] array, int index, object value)
        {
            if (Allowed(array)) array[index] = value;
        }
    }
}
