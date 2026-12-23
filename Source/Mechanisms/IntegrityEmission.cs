using System;
using System.Reflection;
using System.Reflection.Emit;

namespace LihuatLib.Mechanisms
{
    internal static class IntegrityEmission
    {
        internal static DynamicMethod Registration(MethodInfo source, MethodInfo install, MethodInfo gate,
            MethodInfo prepare, MethodInfo commit, MethodInfo published) => Build(source, install, gate, prepare, commit, published);
        internal static DynamicMethod Reverse(MethodInfo source, MethodInfo install, MethodInfo gate, MethodInfo commit) =>
            Build(source, install, gate, typeof(ProtectedReverseCopy).GetMethod(nameof(ProtectedReverseCopy.Wrap)), commit, null);

        private static DynamicMethod Build(MethodInfo source, MethodInfo install, MethodInfo gate,
            MethodInfo prepare, MethodInfo commit, MethodInfo published)
        {
            using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
            bool reverse = published == null;
            int commits = 0, replacements = 0;
            LocalBuilder raw = null, release = null;
            bool readReplacementStore = false;
            short replacementLocal = -1;
            DynamicMethod commitCopy = GeneratedIntegrity.Create(commit);
            DynamicMethod prepareCopy = GeneratedIntegrity.Create(prepare);
            DynamicMethod body = IndependentIl.Clone(source, rewrite: (il, opcode, operand) =>
            {
                if (readReplacementStore)
                {
                    if (opcode != OpCodes.Stloc_S && opcode != OpCodes.Stloc)
                        throw new InvalidOperationException("Harmony replacement is no longer stored in a local.");
                    replacementLocal = Convert.ToInt16(operand);
                    readReplacementStore = false;
                }
                if (opcode == OpCodes.Call && Equals(operand, install))
                {
                    if (raw == null || !reverse && replacementLocal < 0)
                        throw new InvalidOperationException("Harmony installed a replacement before generating it.");
                    il.Emit(OpCodes.Ldloc, raw);
                    if (!reverse) il.Emit(OpCodes.Ldloc, release);
                    il.Emit(OpCodes.Call, commitCopy);
                    if (!reverse) il.Emit(OpCodes.Stloc, replacementLocal);
                    commits++;
                    return true;
                }
                if (opcode != OpCodes.Ldfld || !(operand is FieldInfo field)
                    || field.Name != "Item1" || field.FieldType != typeof(MethodInfo)) return false;
                raw = il.DeclareLocal(typeof(MethodInfo));
                il.Emit(opcode, field);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Stloc, raw);
                il.Emit(reverse ? OpCodes.Ldarg_1 : OpCodes.Ldarg_0);
                if (!reverse)
                {
                    release = il.DeclareLocal(typeof(bool));
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldloca, release);
                    readReplacementStore = true;
                }
                il.Emit(OpCodes.Call, prepareCopy);
                replacements++;
                return true;
            });
            if (commits != 1 || replacements != 1)
                throw new InvalidOperationException("Registration metadata IL shape changed: " + source);
            DynamicMethod wrapper = IndependentIl.New(source);
            ILGenerator generator = wrapper.GetILGenerator();
            LocalBuilder result = generator.DeclareLocal(typeof(MethodInfo));
            Label allowed = generator.DefineLabel();
            generator.Emit(OpCodes.Ldarg_0); generator.Emit(OpCodes.Ldarg_1); generator.Emit(OpCodes.Ldloca, result);
            generator.Emit(OpCodes.Call, GeneratedIntegrity.Create(gate));
            generator.Emit(OpCodes.Brtrue, allowed);
            generator.Emit(OpCodes.Ldloc, result); generator.Emit(OpCodes.Ret);
            generator.MarkLabel(allowed);
            for (int i = 0; i < source.GetParameters().Length; i++) generator.Emit(OpCodes.Ldarg, (short)i);
            generator.Emit(OpCodes.Call, body);
            if (!reverse)
            {
                generator.Emit(OpCodes.Stloc, result);
                generator.Emit(OpCodes.Ldarg_0); generator.Emit(OpCodes.Ldarg_1);
                generator.Emit(OpCodes.Ldloc, result);
                generator.Emit(OpCodes.Call, GeneratedIntegrity.Create(published));
                generator.Emit(OpCodes.Ldloc, result);
            }
            generator.Emit(OpCodes.Ret);
            return wrapper;
        }
    }
}
