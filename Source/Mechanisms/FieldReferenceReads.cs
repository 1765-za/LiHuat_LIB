using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace LihuatLib.Mechanisms
{
    internal static class FieldReferenceReads
    {
        private sealed class Source(MethodInfo method, object target) { internal readonly MethodInfo Method = method; internal readonly object Target = target; }
        private sealed class Reader(Delegate value) { internal readonly Delegate Value = value; }
        private sealed class Origin(MethodInfo method) { internal readonly MethodInfo Method = method; }
        private static readonly ConditionalWeakTable<Delegate, Source> sources = new();
        private static readonly ConditionalWeakTable<MethodInfo, Origin> copies = new();
        private static readonly ConditionalWeakTable<Delegate, Reader> readers = new();
        private static readonly Dictionary<MethodInfo, DynamicMethod> adapters = new();
        private static DynamicMethod resolveAdapter;
        private static readonly Type[] funcDefinitions =
        {
            typeof(Func<>), typeof(Func<,>), typeof(Func<,,>), typeof(Func<,,,>),
            typeof(Func<,,,,>), typeof(Func<,,,,,>), typeof(Func<,,,,,,>), typeof(Func<,,,,,,,>),
            typeof(Func<,,,,,,,,>), typeof(Func<,,,,,,,,,>), typeof(Func<,,,,,,,,,,>), typeof(Func<,,,,,,,,,,,>),
            typeof(Func<,,,,,,,,,,,,>), typeof(Func<,,,,,,,,,,,,,>), typeof(Func<,,,,,,,,,,,,,,>), typeof(Func<,,,,,,,,,,,,,,,>),
            typeof(Func<,,,,,,,,,,,,,,,,>)
        };
        internal static void Record(Delegate result, MethodInfo source, object target)
        {
            if (result != null && source.ReturnType.IsByRef) sources.GetValue(result, _ => new Source(source, target));
        }
        internal static void Invalidate() => readers.Clear();
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void RecordCopy(MethodInfo copy, MethodInfo original)
        {
            CodePublicationAuthority.RequireCaller();
            if (copy.ReturnType.IsByRef) copies.GetValue(copy, _ => new Origin(original));
        }
        internal static MethodInfo Original(MethodInfo method)
        {
            while (copies.TryGetValue(method, out Origin origin)) method = origin.Method;
            return method;
        }

        internal static bool HasRead(List<CodeInstruction> code)
        {
            for (int i = 0; i + 1 < code.Count; i++) if (ReadAt(code, i)) return true;
            return false;
        }
        internal static void Rewrite(List<CodeInstruction> code, ILGenerator il = null)
        {
            for (int i = 0; i + 1 < code.Count; i++)
            {
                if (!ReadAt(code, i)) continue;
                MethodInfo invoke = (MethodInfo)code[i].operand;
                if (IsOpenGeneric(invoke))
                {
                    if (il == null) continue;
                    int inserted = RewriteOpenGenericInline(code, i, invoke, il);
                    i += inserted - 1;
                    continue;
                }
                code[i].opcode = OpCodes.Call;
                code[i].operand = Adapter(invoke);
                code[i + 1].opcode = OpCodes.Nop;
                code[i + 1].operand = null;
            }
        }
        private static bool IsOpenGeneric(MethodInfo invoke)
            => invoke.ContainsGenericParameters || invoke.DeclaringType?.ContainsGenericParameters == true;
        private static bool CanMakeGenericFunc(Type[] parameters, Type result)
        {
            if (parameters.Length >= funcDefinitions.Length) return false;
            if (result.IsByRef || result.IsByRefLike || result.IsPointer || result.IsFunctionPointer) return false;
            for (int i = 0; i < parameters.Length; i++)
            {
                Type p = parameters[i];
                if (p.IsByRef || p.IsByRefLike || p.IsPointer || p.IsFunctionPointer) return false;
            }
            return true;
        }
        private static Type MakeGenericFuncType(Type[] parameters, Type result)
        {
            var args = new Type[parameters.Length + 1];
            Array.Copy(parameters, args, parameters.Length);
            args[parameters.Length] = result;
            return funcDefinitions[parameters.Length].MakeGenericType(args);
        }
        private static DynamicMethod ResolveAdapter()
        {
            if (resolveAdapter != null) return resolveAdapter;
            var adapter = new DynamicMethod(Guid.NewGuid().ToString("N"), typeof(Delegate),
                new[] { typeof(Delegate) }, typeof(FieldReferenceReads).Module, true);
            ILGenerator il = adapter.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, AccessTools.Method(typeof(FieldReferenceReads), nameof(Resolve)));
            il.Emit(OpCodes.Ret);
            return resolveAdapter = adapter;
        }
        // Open-generic callers cannot call a DynamicMethod carrying unresolved type parameters; emit the check inline in the generic body instead.
        private static int RewriteOpenGenericInline(List<CodeInstruction> code, int at, MethodInfo invoke, ILGenerator il)
        {
            Type[] parameters = invoke.GetParameters().Select(p => p.ParameterType).ToArray();
            Type result = invoke.ReturnType.GetElementType();
            Type readerType = MakeGenericFuncType(parameters, result);
            MethodInfo readerInvoke = readerType.GetMethod("Invoke");

            LocalBuilder[] argLocals = new LocalBuilder[parameters.Length];
            for (int k = 0; k < parameters.Length; k++) argLocals[k] = il.DeclareLocal(parameters[k]);
            LocalBuilder delLocal = il.DeclareLocal(invoke.DeclaringType);
            Label originalLabel = il.DefineLabel();
            Label doneLabel = il.DefineLabel();

            CodeInstruction callInst = code[at];
            CodeInstruction derefInst = code[at + 1];
            var replacement = new List<CodeInstruction>(parameters.Length * 3 + 12);

            for (int k = parameters.Length - 1; k >= 0; k--)
                replacement.Add(new CodeInstruction(OpCodes.Stloc, argLocals[k]));
            replacement.Add(new CodeInstruction(OpCodes.Stloc, delLocal));
            replacement.Add(new CodeInstruction(OpCodes.Ldloc, delLocal));
            replacement.Add(new CodeInstruction(OpCodes.Call, ResolveAdapter()));
            replacement.Add(new CodeInstruction(OpCodes.Dup));
            replacement.Add(new CodeInstruction(OpCodes.Brfalse, originalLabel));
            replacement.Add(new CodeInstruction(OpCodes.Castclass, readerType));
            for (int k = 0; k < parameters.Length; k++)
                replacement.Add(new CodeInstruction(OpCodes.Ldloc, argLocals[k]));
            replacement.Add(new CodeInstruction(OpCodes.Callvirt, readerInvoke));
            replacement.Add(new CodeInstruction(OpCodes.Br, doneLabel));

            var fallbackStart = new CodeInstruction(OpCodes.Pop);
            fallbackStart.labels.Add(originalLabel);
            replacement.Add(fallbackStart);
            replacement.Add(new CodeInstruction(OpCodes.Ldloc, delLocal));
            for (int k = 0; k < parameters.Length; k++)
                replacement.Add(new CodeInstruction(OpCodes.Ldloc, argLocals[k]));
            replacement.Add(new CodeInstruction(OpCodes.Callvirt, invoke));
            replacement.Add(new CodeInstruction(derefInst.opcode, derefInst.operand));

            var done = new CodeInstruction(OpCodes.Nop);
            done.labels.Add(doneLabel);
            replacement.Add(done);

            replacement[0].labels.AddRange(callInst.labels);
            foreach (ExceptionBlock block in callInst.blocks)
            {
                if (block.blockType == ExceptionBlockType.EndExceptionBlock) done.blocks.Add(block);
                else replacement[0].blocks.Add(block);
            }

            code.RemoveRange(at, 2);
            code.InsertRange(at, replacement);
            return replacement.Count;
        }
        private static bool ReadAt(List<CodeInstruction> code, int at)
        {
            if (code[at].opcode != OpCodes.Callvirt || code[at].operand is not MethodInfo invoke
                || !invoke.ReturnType.IsByRef || invoke.Name != "Invoke" || !typeof(Delegate).IsAssignableFrom(invoke.DeclaringType)
                || code[at + 1].labels.Count != 0 || code[at + 1].blocks.Count != 0) return false;
            Type value = invoke.ReturnType.GetElementType();
            if (IsOpenGeneric(invoke) && !CanMakeGenericFunc(invoke.GetParameters().Select(p => p.ParameterType).ToArray(), value))
                return false;
            CodeInstruction read = code[at + 1];
            if (read.opcode == OpCodes.Ldobj) return Equals(read.operand, value);
            if (read.opcode == OpCodes.Ldind_Ref) return !value.IsValueType && !value.IsPointer && !value.IsFunctionPointer;
            if (value.IsEnum) value = Enum.GetUnderlyingType(value);
            if (read.opcode == OpCodes.Ldind_I) return value == typeof(nint) || value == typeof(nuint);
            return Type.GetTypeCode(value) switch
            {
                TypeCode.Boolean or TypeCode.Byte => read.opcode == OpCodes.Ldind_U1,
                TypeCode.SByte => read.opcode == OpCodes.Ldind_I1,
                TypeCode.Int16 => read.opcode == OpCodes.Ldind_I2,
                TypeCode.Char or TypeCode.UInt16 => read.opcode == OpCodes.Ldind_U2,
                TypeCode.Int32 or TypeCode.UInt32 => read.opcode == OpCodes.Ldind_I4 || read.opcode == OpCodes.Ldind_U4,
                TypeCode.Int64 or TypeCode.UInt64 => read.opcode == OpCodes.Ldind_I8,
                TypeCode.Single => read.opcode == OpCodes.Ldind_R4,
                TypeCode.Double => read.opcode == OpCodes.Ldind_R8,
                _ => false
            };
        }

        private static Delegate Resolve(Delegate reference) => readers.GetValue(reference, Create).Value;
        private static Reader Create(Delegate reference)
        {
            if (!reference.HasSingleTarget) return new Reader(null);
            Delegate leaf = reference;
            while (leaf.Target is DynamicWritePolicy policy) leaf = policy.Original;
            Source source = sources.TryGetValue(reference, out var known) ? known
                : sources.TryGetValue(leaf, out known) ? known : new Source(leaf.Method, leaf.Target);
            bool previous = DynamicWriteCatalogue.Building;
            DynamicWriteCatalogue.Building = true;
            try
            {
                DynamicMethod body = FieldValueReader.Build(Original(source.Method));
                if (body == null) return new Reader(null);
                Type[] parameters = reference.GetType().GetMethod("Invoke").GetParameters().Select(p => p.ParameterType).ToArray();
                Type type = Expression.GetDelegateType(parameters.Concat(new[] { body.ReturnType }).ToArray());
                return new Reader(parameters.Length == body.GetParameters().Length ? body.CreateDelegate(type) : body.CreateDelegate(type, source.Target));
            }
            finally { DynamicWriteCatalogue.Building = previous; }
        }
        private static DynamicMethod Adapter(MethodInfo invoke)
        {
            if (adapters.TryGetValue(invoke, out var known)) return known;
            Type[] parameters = invoke.GetParameters().Select(p => p.ParameterType).ToArray();
            Type result = invoke.ReturnType.GetElementType();
            Type readerType = Expression.GetDelegateType(parameters.Concat(new[] { result }).ToArray());
            var adapter = new DynamicMethod(Guid.NewGuid().ToString("N"), result, new[] { invoke.DeclaringType }.Concat(parameters).ToArray(), typeof(FieldReferenceReads).Module, true);
            ILGenerator il = adapter.GetILGenerator();
            Label original = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Call, AccessTools.Method(typeof(FieldReferenceReads), nameof(Resolve)));
            il.Emit(OpCodes.Dup); il.Emit(OpCodes.Brfalse, original); il.Emit(OpCodes.Castclass, readerType);
            for (int i = 0; i < parameters.Length; i++) il.Emit(OpCodes.Ldarg, (short)(i + 1));
            il.Emit(OpCodes.Callvirt, readerType.GetMethod("Invoke")); il.Emit(OpCodes.Ret);
            il.MarkLabel(original); il.Emit(OpCodes.Pop); il.Emit(OpCodes.Ldarg_0);
            for (int i = 0; i < parameters.Length; i++) il.Emit(OpCodes.Ldarg, (short)(i + 1));
            il.Emit(OpCodes.Callvirt, invoke); il.Emit(OpCodes.Ldobj, result); il.Emit(OpCodes.Ret);
            adapters.Add(invoke, adapter);
            return adapter;
        }
    }
}
