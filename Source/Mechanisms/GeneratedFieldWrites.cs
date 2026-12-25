using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using LihuatLib.StarBlood;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class GeneratedFieldWrites
    {
        private sealed class SaveValue<T>(T value) { internal T Value = value; }
        private static ref T SaveReference<T>(T value) => ref new SaveValue<T>(value).Value;
        private static readonly object sync = new();
        private static FieldInfo[] fields = new FieldInfo[32];
        private static int fieldCount;
        private static readonly Dictionary<(FieldInfo, bool), DynamicMethod> accessors = new();
        internal static DynamicMethod Reference(FieldInfo field) => Accessor(field, true);
        internal static DynamicMethod Write(FieldInfo field) => Accessor(field, false);
        internal static FieldInfo ReferenceField(MethodInfo method)
        {
            lock (sync)
                foreach (var pair in accessors)
                    if (pair.Key.Item2 && pair.Value == method) return pair.Key.Item1;
            return null;
        }

        internal static bool Rewrite(ILGenerator il, OpCode opcode, object operand)
        {
            if ((opcode == OpCodes.Call || opcode == OpCodes.Ldftn) && operand is MethodInfo raw
                && (ObjectAddressCalls.Replacement(raw) ?? MarshalAccessBoundary.Replacement(raw)) is MethodInfo guarded)
            { il.Emit(opcode == OpCodes.Ldftn ? OpCodes.Ldftn : OpCodes.Call, guarded); return true; }
            if ((opcode == OpCodes.Call || opcode == OpCodes.Callvirt) && operand is MethodInfo method
                && (PawnCollectionCalls.Replacement(method) ?? MapRegistryMutation.Replacement(method)) is MethodInfo insertion)
            { il.Emit(OpCodes.Call, insertion); return true; }
            if (operand is not FieldInfo field || !GeneratedMethodCatalogue.Sensitive(field)) return false;
            bool address = opcode == OpCodes.Ldflda || opcode == OpCodes.Ldsflda;
            if (!address && opcode != OpCodes.Stfld && opcode != OpCodes.Stsfld) return false;
            il.Emit(OpCodes.Call, Accessor(field, address));
            return true;
        }

        private static DynamicMethod Accessor(FieldInfo field, bool address)
        {
            lock (sync)
            {
                if (accessors.TryGetValue((field, address), out DynamicMethod existing)) return existing;
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                int slot = fieldCount;
                Type receiverType = field.DeclaringType.IsValueType ? field.DeclaringType.MakeByRefType() : field.DeclaringType;
                Type[] receiver = field.IsStatic ? Type.EmptyTypes : new[] { receiverType };
                Type[] parameters = address ? receiver : field.IsStatic ? new[] { field.FieldType } : new[] { receiverType, field.FieldType };
                var method = new DynamicMethod(Guid.NewGuid().ToString("N"), address ? field.FieldType.MakeByRefType() : typeof(void),
                    parameters, typeof(GeneratedFieldWrites).Module, true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldc_I4, slot);
                il.Emit(field.IsStatic ? OpCodes.Ldnull : OpCodes.Ldarg_0);
                if (!field.IsStatic && field.DeclaringType.IsValueType)
                {
                    il.Emit(OpCodes.Ldobj, field.DeclaringType);
                    il.Emit(OpCodes.Box, field.DeclaringType);
                }
                if (address)
                {
                    if (!field.FieldType.IsByRefLike && !field.FieldType.IsPointer && !field.FieldType.IsFunctionPointer)
                    {
                        Label actual = il.DefineLabel();
                        il.Emit(OpCodes.Call, AccessTools.Method(typeof(GeneratedFieldWrites), nameof(NeedsSaveCopy)));
                        il.Emit(OpCodes.Brfalse, actual);
                        if (!field.IsStatic) il.Emit(OpCodes.Ldarg_0);
                        il.Emit(field.IsStatic ? OpCodes.Ldsfld : OpCodes.Ldfld, field);
                        il.Emit(OpCodes.Call, AccessTools.Method(typeof(GeneratedFieldWrites), nameof(SaveReference)).MakeGenericMethod(field.FieldType));
                        il.Emit(OpCodes.Ret);
                        il.MarkLabel(actual);
                    }
                    else il.Emit(OpCodes.Call, AccessTools.Method(typeof(GeneratedFieldWrites), nameof(RequireAddress)));
                    if (!field.IsStatic) il.Emit(OpCodes.Ldarg_0);
                    il.Emit(field.IsStatic ? OpCodes.Ldsflda : OpCodes.Ldflda, field);
                }
                else
                {
                    il.Emit(field.IsStatic ? OpCodes.Ldarg_0 : OpCodes.Ldarg_1);
                    if (field.FieldType.IsValueType) il.Emit(OpCodes.Box, field.FieldType);
                    il.Emit(OpCodes.Call, AccessTools.Method(typeof(GeneratedFieldWrites), nameof(RequireWrite)));
                    if (!field.IsStatic) il.Emit(OpCodes.Ldarg_0);
                    il.Emit(field.IsStatic ? OpCodes.Ldarg_0 : OpCodes.Ldarg_1);
                    il.Emit(field.IsStatic ? OpCodes.Stsfld : OpCodes.Stfld, field);
                }
                il.Emit(OpCodes.Ret);
                PublishField(slot, field);
                accessors.Add((field, address), method);
                return method;
            }
        }

        private static void PublishField(int slot, FieldInfo field)
        {
            // A published accessor keeps its slot across table growth.
            FieldInfo[] table = fields;
            if (slot == table.Length)
            {
                var expanded = new FieldInfo[table.Length * 2];
                Array.Copy(table, expanded, table.Length);
                expanded[slot] = field;
                Volatile.Write(ref fields, expanded);
            }
            else Volatile.Write(ref table[slot], field);
            fieldCount++;
        }

        private static FieldInfo Field(int slot)
        {
            FieldInfo[] table = Volatile.Read(ref fields);
            return Volatile.Read(ref table[slot]);
        }
        private static void RequireWrite(int slot, object target, object value)
        {
            FieldInfo field = OriginalGameMetadata.Definition(Field(slot));
            if (value != null && field.FieldType.IsEnum && value.GetType() != field.FieldType)
                value = Enum.ToObject(field.FieldType, value);
            if (!PawnContinuity.BlocksWrite(field, target, value) && FieldWriteProtection.Allows(field, target, value)) return;
            Denied(field);
        }
        private static void RequireAddress(int slot, object target)
        {
            FieldInfo field = OriginalGameMetadata.Definition(Field(slot));
            if (DynamicWritePolicy.AllowsNativeFields(PublicApiFields.IsAlwaysProtectedOwnedField(field)) && DynamicWritePolicy.AllowsNativeTarget(target)
                && FieldWriteProtection.AllowsAddress(field, target)) return;
            Denied(field);
        }
        private static bool NeedsSaveCopy(int slot, object target)
        {
            FieldInfo field = OriginalGameMetadata.Definition(Field(slot));
            if (!DynamicWritePolicy.AllowsNativeFields(PublicApiFields.IsAlwaysProtectedOwnedField(field))
                || !DynamicWritePolicy.AllowsNativeTarget(target))
            {
                if (Scribe.mode == LoadSaveMode.Saving) return true;
                Denied(field);
                return false;
            }
            FieldWriteProtection.FieldAddressDecision decision = FieldWriteProtection.EvaluateAddress(field, target);
            if (decision == FieldWriteProtection.FieldAddressDecision.Allow) return false;
            if (decision == FieldWriteProtection.FieldAddressDecision.Absorb)
            {
                DynamicWritePolicy.Denied();
                return true;
            }
            if (Scribe.mode == LoadSaveMode.Saving) return true;
            Denied(field);
            return false;
        }
        internal static void DenyAccessor(string description)
        {
            DynamicWritePolicy.Denied();
            throw new UnauthorizedAccessException("Unsafe accessor invocation of protected member was rejected: " + description);
        }
        private static void Denied(FieldInfo field)
        {
            DynamicWritePolicy.Denied();
            throw new UnauthorizedAccessException("Generated mutation of protected state was rejected: " + field.DeclaringType.FullName + "." + field.Name);
        }
    }
}
