using System;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class TypeMetadataQueries
    {
        internal static void Install()
        {
            MethodInfo query = AccessTools.Method(typeof(GenTypes), nameof(GenTypes.IsSealedWithCache));
            NativeIlGuards.RegisterTransform(query, typeof(TypeMetadataQueries).FullName, NativeIlGuards.BodyOrder,
                _ => ReadFlags(query));
        }

        private static DynamicMethod ReadFlags(MethodInfo query)
        {
            // CLR type flags are immutable; locking a second cache serializes component lookups.
            DynamicMethod method = IndependentIl.New(query);
            ILGenerator il = method.GetILGenerator();
            Label valid = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brtrue, valid);
            il.Emit(OpCodes.Ldstr, "key");
            il.Emit(OpCodes.Newobj, typeof(ArgumentNullException).GetConstructor(new[] { typeof(string) }));
            il.Emit(OpCodes.Throw);
            il.MarkLabel(valid);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, AccessTools.PropertyGetter(typeof(Type), nameof(Type.IsSealed)));
            il.Emit(OpCodes.Ret);
            return method;
        }
    }
}
