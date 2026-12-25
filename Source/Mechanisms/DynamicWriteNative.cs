using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace LihuatLib.Mechanisms
{
    internal static class DynamicWriteNative
    {
        private sealed class Publication
        {
            internal readonly Delegate Root;
            internal readonly IntPtr Address;
            internal Publication(Delegate root, IntPtr address) { Root = root; Address = address; }
        }

        private static readonly ConditionalWeakTable<MethodInfo, Publication> publications = new();
        private static readonly Func<RuntimeMethodHandle, MethodInfo> dynamicSource = CreateDynamicSource();

        internal static IntPtr PublishHandle(ref RuntimeMethodHandle handle, IntPtr result)
        {
            // Native entry snapshots require this method's CLR precode, not a published wrapper.
            if (!DynamicWriteCatalogue.Ready || DynamicWriteCatalogue.Building || result == IntPtr.Zero
                || CoreClrEntryAddress.ReadingPrecode(handle)) return result;
            MethodInfo method = dynamicSource(handle) ?? RuntimeBodyBoundary.Resolve(handle) as MethodInfo;
            return Publish(method, result);
        }

        private static Func<RuntimeMethodHandle, MethodInfo> CreateDynamicSource()
        {
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags statics = BindingFlags.Static | BindingFlags.NonPublic;
            Type handle = typeof(RuntimeMethodHandle);
            MethodInfo info = handle.GetMethod("GetMethodInfo", instance);
            MethodInfo value = info.ReturnType.GetProperty("Value", instance).GetGetMethod(true);
            Type internalHandle = value.ReturnType;
            MethodInfo isDynamic = handle.GetMethod("IsDynamicMethod", statics, null, new[] { internalHandle }, null);
            MethodInfo resolver = handle.GetMethod("GetResolver", statics, null, new[] { internalHandle }, null);
            MethodInfo source = resolver.ReturnType.GetMethod("GetDynamicMethod", instance);
            var method = new DynamicMethod("LihuatDynamicMethodSource", typeof(MethodInfo), new[] { handle }, typeof(DynamicWriteNative).Module, true);
            ILGenerator il = method.GetILGenerator();
            LocalBuilder key = il.DeclareLocal(internalHandle);
            Label dynamic = il.DefineLabel(), resolved = il.DefineLabel();
            il.Emit(OpCodes.Ldarga_S, (byte)0);
            il.Emit(OpCodes.Call, info);
            il.Emit(OpCodes.Callvirt, value);
            il.Emit(OpCodes.Stloc, key);
            il.Emit(OpCodes.Ldloc, key);
            il.Emit(OpCodes.Call, isDynamic);
            il.Emit(OpCodes.Brtrue, dynamic);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(dynamic);
            il.Emit(OpCodes.Ldloc, key);
            il.Emit(OpCodes.Call, resolver);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brtrue, resolved);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(resolved);
            il.Emit(OpCodes.Callvirt, source);
            il.Emit(OpCodes.Ret);
            return method.CreateDelegate<Func<RuntimeMethodHandle, MethodInfo>>();
        }
        internal static IntPtr Publish(MethodBase method, IntPtr result)
        {
            if (!DynamicWriteCatalogue.Ready || DynamicWriteCatalogue.Building || result == IntPtr.Zero || method is not MethodInfo info) return result;
            info = MethodIdentity.Declaration(info);
            FieldInfo[] fields;
            bool authority;
            if (info is DynamicMethod dynamicMethod)
            {
                if (!DynamicWriteCatalogue.TryPolicy(dynamicMethod, out fields, out authority)) return result;
            }
            else
            {
                if (!GeneratedMethodCatalogue.TryGet(info, out var policy)) return result;
                fields = policy.Fields; authority = policy.Authority;
            }
            return publications.GetValue(info, original => Build(original is DynamicMethod ? original : GeneratedMethodBody.For(original),
                authority || fields.Any(PublicApiFields.IsAlwaysProtectedOwnedField))).Address;
        }

        private static Publication Build(MethodInfo original, bool ownsFields)
        {
            bool previous = DynamicWriteCatalogue.Building;
            DynamicWriteCatalogue.Building = true;
            try
            {
                DynamicMethod gate = GeneratedWriteGate.Build(original, ownsFields);
                Delegate root = IndependentIl.Compile(gate);
                IntPtr address = RuntimeMethodAddress.Get(gate);
                return new Publication(root, address);
            }
            finally { DynamicWriteCatalogue.Building = previous; }
        }
    }
}
