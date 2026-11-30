using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Mechanisms;

namespace LihuatLib.Integrations
{
    internal static class HarmonyForwarder
    {
        private static readonly FieldInfo info = AccessTools.Field(typeof(DynamicMethod), "_dynamicILInfo");
        private static readonly FieldInfo generator = AccessTools.Field(typeof(DynamicMethod), "_ilGenerator");
        private static readonly FieldInfo code = AccessTools.Field(typeof(DynamicILInfo), "m_code");
        private static readonly FieldInfo scope = AccessTools.Field(typeof(DynamicILInfo), "m_scope");
        private static readonly FieldInfo generatorScope = AccessTools.Field(DynamicWriteCatalogue.GeneratorType, "m_scope");
        private static readonly MethodInfo item = AccessTools.PropertyGetter(scope.FieldType, "Item");
        private static readonly MethodInfo bake = AccessTools.Method(DynamicWriteCatalogue.GeneratorType.BaseType, "BakeByteArray");
        private static readonly Type generic = typeof(DynamicMethod).Assembly.GetType("System.Reflection.Emit.GenericMethodInfo", true);
        private static readonly FieldInfo handle = AccessTools.GetDeclaredFields(generic).Single(f => f.FieldType == typeof(RuntimeMethodHandle));

        internal static bool ReturnsTo(MethodInfo replacement, MethodBase original)
        {
            if (Equals(replacement, original)) return true;
            if (replacement is not DynamicMethod dynamic) return false;
            int count = original.GetParameters().Length + (original.IsStatic ? 0 : 1);
            byte[] bytes;
            object tokens;
            if (info.GetValue(dynamic) is DynamicILInfo writer)
            {
                bytes = (byte[])code.GetValue(writer);
                tokens = scope.GetValue(writer);
            }
            else if (generator.GetValue(dynamic) is ILGenerator il && il.ILOffset <= 4 * count + 6)
            {
                bytes = (byte[])bake.Invoke(il, null);
                tokens = generatorScope.GetValue(il);
            }
            else return false;
            if (bytes == null || bytes.Length < count + 6 || bytes.Length > count * 4 + 6) return false;
            int index = 0, end = bytes.Length - 6;
            for (int arg = 0; arg < count; arg++)
            {
                if (index >= end) return false;
                int op = bytes[index++];
                if (arg < 4 && op == 2 + arg) continue;
                if (op == 0x0e && index < end && bytes[index++] == arg) continue;
                if (op != 0xfe || index + 3 > end || bytes[index++] != 9 || BitConverter.ToUInt16(bytes, index) != arg) return false;
                index += 2;
            }
            if (index != end || bytes[end] != 0x28 || bytes[^1] != 0x2a) return false;
            object token = item.Invoke(tokens, new object[] { BitConverter.ToInt32(bytes, end + 1) });
            return token switch
            {
                MethodInfo method => Equals(MethodIdentity.Declaration(method), MethodIdentity.Declaration(original)),
                RuntimeMethodHandle h => h.Equals(original.MethodHandle),
                _ when generic.IsInstanceOfType(token) => ((RuntimeMethodHandle)handle.GetValue(token)).Equals(original.MethodHandle),
                _ => false
            };
        }
    }
}
