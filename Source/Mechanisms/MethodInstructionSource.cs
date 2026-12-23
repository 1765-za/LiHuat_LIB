using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace LihuatLib.Mechanisms
{
    internal static class MethodInstructionSource
    {
        private static readonly MethodInfo bake = AccessTools.Method(typeof(ILGenerator).Assembly.GetType("System.Reflection.Emit.RuntimeILGenerator", true), "BakeByteArray");
        private static readonly FieldInfo generator = AccessTools.Field(typeof(DynamicMethod), "_ilGenerator");
        private static readonly FieldInfo resolverField = AccessTools.Field(typeof(DynamicMethod), "_resolver");
        private static readonly Type resolverType = typeof(ILGenerator).Assembly.GetType("System.Reflection.Emit.DynamicResolver", false);
        private static readonly FieldInfo resolverCode = resolverType == null ? null : AccessTools.Field(resolverType, "m_code");
        private static readonly FieldInfo resolverScope = resolverType == null ? null : AccessTools.Field(resolverType, "m_scope");
        private static readonly Type rtDynamicMethodType = typeof(DynamicMethod).GetNestedType("RTDynamicMethod", BindingFlags.NonPublic);
        private static readonly FieldInfo rtDynamicOwner = rtDynamicMethodType == null ? null : AccessTools.Field(rtDynamicMethodType, "m_owner");
        private static readonly FieldInfo scope = AccessTools.Field(DynamicWriteCatalogue.GeneratorType, "m_scope");
        private static readonly MethodInfo item = AccessTools.PropertyGetter(scope.FieldType, "Item");
        private static readonly Type genericFieldInfoType = typeof(ILGenerator).Assembly.GetType("System.Reflection.Emit.GenericFieldInfo", false);
        private static readonly FieldInfo genericFieldHandle = genericFieldInfoType == null ? null : AccessTools.Field(genericFieldInfoType, "m_fieldHandle");
        private static readonly FieldInfo genericFieldContext = genericFieldInfoType == null ? null : AccessTools.Field(genericFieldInfoType, "m_context");
        private static readonly Type genericMethodInfoType = typeof(ILGenerator).Assembly.GetType("System.Reflection.Emit.GenericMethodInfo", false);
        private static readonly FieldInfo genericMethodHandle = genericMethodInfoType == null ? null : AccessTools.Field(genericMethodInfoType, "m_methodHandle");
        private static readonly FieldInfo genericMethodContext = genericMethodInfoType == null ? null : AccessTools.Field(genericMethodInfoType, "m_context");
        private static readonly Type varArgMethodType = typeof(ILGenerator).Assembly.GetType("System.Reflection.Emit.VarArgMethod", false);
        private static readonly FieldInfo varArgMethod = varArgMethodType == null ? null : AccessTools.Field(varArgMethodType, "m_method");
        private static readonly FieldInfo varArgDynamic = varArgMethodType == null ? null : AccessTools.Field(varArgMethodType, "m_dynamicMethod");

        internal static DynamicMethod UnwrapDynamicMethod(MethodBase method)
        {
            if (method is DynamicMethod dm) return dm;
            if (method != null && rtDynamicOwner != null && rtDynamicMethodType.IsInstanceOfType(method))
                return rtDynamicOwner.GetValue(method) as DynamicMethod;
            return null;
        }

        internal static List<CodeInstruction> Read(MethodInfo source)
        {
            if (UnwrapDynamicMethod(source) is DynamicMethod dynamic)
            {
                if (generator.GetValue(dynamic) is ILGenerator il)
                {
                    object tokens = scope.GetValue(il);
                    return LifeIlReader.Decode((byte[])bake.Invoke(il, null), (_, key) => ResolveToken(tokens, key));
                }
                List<CodeInstruction> tracked = DynamicIlCatalogue.Read(dynamic);
                if (tracked != null) return tracked;
                if (resolverField != null && resolverCode != null && resolverScope != null
                    && resolverField.GetValue(dynamic) is object resolver
                    && resolverCode.GetValue(resolver) is byte[] code
                    && resolverScope.GetValue(resolver) is object tokens2)
                {
                    return LifeIlReader.Decode(code, (_, key) => ResolveToken(tokens2, key));
                }
                return null;
            }
            if (source.DeclaringType == null) return null;
            MethodBody body = NativeRuntime.SourceBody(source);
            return body == null ? null : LifeIlReader.Decode(source, CilRewrite.ReadSource(source, body));
        }

        internal static object ResolveToken(object tokens, int key)
        {
            object raw = item.Invoke(tokens, new object[] { key });
            if (raw == null) return null;
            switch (raw)
            {
                case DynamicMethod method: return method;
                case RuntimeFieldHandle field: return FieldInfo.GetFieldFromHandle(field);
                case RuntimeMethodHandle method: return MethodBase.GetMethodFromHandle(method);
                case RuntimeTypeHandle type: return Type.GetTypeFromHandle(type);
            }
            if (genericFieldInfoType != null && genericFieldInfoType.IsInstanceOfType(raw))
            {
                var fh = (RuntimeFieldHandle)genericFieldHandle.GetValue(raw);
                var ctx = (RuntimeTypeHandle)genericFieldContext.GetValue(raw);
                return ctx.Value != IntPtr.Zero ? FieldInfo.GetFieldFromHandle(fh, ctx) : FieldInfo.GetFieldFromHandle(fh);
            }
            if (genericMethodInfoType != null && genericMethodInfoType.IsInstanceOfType(raw))
            {
                var mh = (RuntimeMethodHandle)genericMethodHandle.GetValue(raw);
                var ctx = (RuntimeTypeHandle)genericMethodContext.GetValue(raw);
                return ctx.Value != IntPtr.Zero ? MethodBase.GetMethodFromHandle(mh, ctx) : MethodBase.GetMethodFromHandle(mh);
            }
            if (varArgMethodType != null && varArgMethodType.IsInstanceOfType(raw))
                return varArgDynamic?.GetValue(raw) ?? varArgMethod?.GetValue(raw);
            return null;
        }
    }
}
