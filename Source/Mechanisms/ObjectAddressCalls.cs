using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace LihuatLib.Mechanisms
{
    internal static class ObjectAddressCalls
    {
        private static readonly ConcurrentDictionary<Type, bool> refContainingCache = new();

        internal static bool MayContainReferences(Type type)
        {
            if (type == null || type.IsPrimitive || type.IsEnum || type.IsPointer || type.IsFunctionPointer) return false;
            if (!type.IsValueType) return true;
            return refContainingCache.GetOrAdd(type, static t => InspectValueTypeReferences(t, new HashSet<Type>()));
        }

        private static bool InspectValueTypeReferences(Type type, HashSet<Type> visiting)
        {
            if (type == null || type.IsPrimitive || type.IsEnum || type.IsPointer || type.IsFunctionPointer) return false;
            if (!type.IsValueType) return true;
            if (!visiting.Add(type)) return false;
            try
            {
                if (type.IsGenericParameter) return true;
                foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    Type ft = field.FieldType;
                    if (ft.IsByRef)
                    {
                        if (InspectValueTypeReferences(ft.GetElementType(), visiting)) return true;
                        continue;
                    }
                    if (ft.IsPointer || ft.IsFunctionPointer || ft.IsPrimitive || ft.IsEnum) continue;
                    if (!ft.IsValueType || InspectValueTypeReferences(ft, visiting)) return true;
                }
                return false;
            }
            catch { return true; }
        }

        internal static MethodInfo Replacement(MethodInfo method)
        {
            if (method?.DeclaringType != typeof(Unsafe) || !method.IsGenericMethod) return null;
            Type[] types = method.GetGenericArguments();
            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != 1) return null;
            string name = method.Name switch
            {
                nameof(Unsafe.As) when types.Length == 1 && parameters[0].ParameterType == typeof(object)
                    => nameof(ObjectAddressBoundary.Cast),
                nameof(Unsafe.As) when types.Length == 2 && parameters[0].ParameterType.IsByRef
                    && (MayContainReferences(types[0]) || MayContainReferences(types[1]))
                    => nameof(ObjectAddressBoundary.Reinterpret),
                nameof(Unsafe.AsPointer) when types.Length == 1 && parameters[0].ParameterType.IsByRef
                    && MayContainReferences(types[0])
                    => nameof(ObjectAddressBoundary.Address),
                nameof(Unsafe.Unbox) when types.Length == 1 && parameters[0].ParameterType == typeof(object)
                    => nameof(ObjectAddressBoundary.Unbox),
                _ => null
            };
            return name == null ? null : typeof(ObjectAddressBoundary).GetMethod(name,
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).MakeGenericMethod(types);
        }

        internal static byte[] Rewrite(byte[] code, Func<int, MemberInfo> resolve, Func<MethodInfo, int> tokenFor)
        {
            var instructions = LifeIlReader.Decode(code, (_, token) => resolve(token));
            if (instructions == null) return code;
            byte[] rewritten = null;
            int offset = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Call && instruction.operand is MethodInfo called
                    && (Replacement(called) ?? MarshalAccessBoundary.Replacement(called)) is MethodInfo guarded)
                {
                    rewritten ??= (byte[])code.Clone();
                    Array.Copy(BitConverter.GetBytes(tokenFor(guarded)), 0, rewritten, offset + 1, 4);
                }
                offset += instruction.opcode.Size + DynamicRootMutation.OperandSize(instruction);
            }
            return rewritten ?? code;
        }
    }
}
