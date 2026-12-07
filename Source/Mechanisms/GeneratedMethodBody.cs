using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace LihuatLib.Mechanisms
{
    internal static class GeneratedMethodBody
    {
        private sealed class Body
        {
            internal readonly DynamicMethod Method;
            internal Body(MethodInfo source)
            {
                bool previous = DynamicWriteCatalogue.Building;
                DynamicWriteCatalogue.Building = true;
                try { Method = Clone(source, source.Module.Assembly, new Dictionary<MethodInfo, DynamicMethod>()); }
                finally { DynamicWriteCatalogue.Building = previous; }
            }
        }
        private static readonly ConditionalWeakTable<MethodInfo, Body> bodies = new();
        private static readonly Type intrinsic = typeof(object).Assembly.GetType("System.Runtime.CompilerServices.IntrinsicAttribute", true);
        internal static DynamicMethod For(MethodInfo source) => bodies.GetValue(MethodIdentity.Declaration(source), method => new Body(method)).Method;
        internal static void Invalidate() => bodies.Clear();

        private static DynamicMethod Clone(MethodInfo source, Assembly assembly, Dictionary<MethodInfo, DynamicMethod> methods)
        {
            source = MethodIdentity.Declaration(source);
            if (methods.TryGetValue(source, out var existing)) return existing;
            if (source.Module.Assembly == typeof(object).Assembly && source.IsDefined(intrinsic, false))
            {
                DynamicMethod call = IntrinsicCall(source);
                methods.Add(source, call);
                return call;
            }
            MethodBody body = NativeRuntime.SourceBody(source);
            if (body == null && UnsafeFieldMetadata.Resolve(source) is FieldInfo field)
            {
                DynamicMethod accessor = IndependentIl.New(source);
                ILGenerator il = accessor.GetILGenerator();
                if (source.ReturnType == field.FieldType.MakeByRefType())
                {
                    if (!field.IsStatic)
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        Type paramType = source.GetParameters()[0].ParameterType;
                        if (paramType != field.DeclaringType && !field.DeclaringType.IsAssignableFrom(paramType)
                            && !field.DeclaringType.IsValueType)
                            il.Emit(OpCodes.Castclass, field.DeclaringType);
                    }
                    il.Emit(OpCodes.Call, GeneratedFieldWrites.Reference(field));
                    il.Emit(OpCodes.Ret);
                }
                else
                {
                    il.Emit(OpCodes.Ldstr, field.DeclaringType.FullName + "." + field.Name);
                    il.Emit(OpCodes.Call, HarmonyLib.AccessTools.Method(typeof(GeneratedFieldWrites), nameof(GeneratedFieldWrites.DenyAccessor)));
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Throw);
                }
                methods.Add(source, accessor);
                return accessor;
            }
            if (body == null && UnsafeFieldMetadata.SensitiveCall(source))
            {
                DynamicMethod denied = IndependentIl.New(source);
                ILGenerator il = denied.GetILGenerator();
                il.Emit(OpCodes.Ldstr, source.DeclaringType.FullName + "." + source.Name);
                il.Emit(OpCodes.Call, HarmonyLib.AccessTools.Method(typeof(GeneratedFieldWrites), nameof(GeneratedFieldWrites.DenyAccessor)));
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Throw);
                methods.Add(source, denied);
                return denied;
            }
            if (body == null) throw new InvalidOperationException("Missing generated body: " + source);
            DynamicMethod result = IndependentIl.New(source);
            result.InitLocals = body.InitLocals;
            int offset = source.IsStatic ? 0 : 1;
            ParameterInfo[] parameters = source.GetParameters();
            for (int i = 0; i < parameters.Length; i++) result.DefineParameter(i + offset + 1, parameters[i].Attributes, parameters[i].Name);
            methods.Add(source, result);
            if (!PortableIlEmitter.TryEmit(source, body, CilRewrite.ReadSource(source, body), result.GetILGenerator(), out string reason,
                (called, virtualCall) => !virtualCall && called.Module.Assembly == assembly && !called.IsAbstract
                    && !called.ContainsGenericParameters && (called.GetMethodBody() != null
                        || UnsafeFieldMetadata.Resolve(called) != null || UnsafeFieldMetadata.SensitiveCall(called))
                        ? Clone(called, assembly, methods) : called,
                GeneratedFieldWrites.Rewrite)) throw new InvalidOperationException("Generated body protection failed: " + reason);
            return result;
        }

        private static DynamicMethod IntrinsicCall(MethodInfo source)
        {
            // Intrinsic IL may be a throwing placeholder; only the declared call retains the JIT semantics.
            DynamicMethod result = IndependentIl.New(source);
            ILGenerator il = result.GetILGenerator();
            for (short i = 0; i < IndependentIl.Parameters(source).Length; i++) il.Emit(OpCodes.Ldarg, i);
            if (!GeneratedFieldWrites.Rewrite(il, OpCodes.Call, source)) il.Emit(OpCodes.Call, source);
            il.Emit(OpCodes.Ret);
            return result;
        }
    }
}
