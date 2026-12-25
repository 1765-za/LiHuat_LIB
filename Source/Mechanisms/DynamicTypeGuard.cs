using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using LihuatLib.StarBlood;
using Verse;

namespace LihuatLib.Mechanisms
{
    /// <summary>
    /// Public runtime gate entrypoints emitted by DynamicTypeBoundary when rewriting untrusted
    /// AssemblyBuilder / TypeBuilder (RuntimeILGenerator) IL. All methods enforce full security
    /// policies before executing any underlying mutation or address operation.
    /// </summary>
    public static class DynamicTypeGuard
    {
        private delegate ref TValue RefGetter<TValue>(object target);

        private sealed class FieldSlot
        {
            internal readonly FieldInfo Field;
            internal Action<object, object> InstanceWriter;
            internal Action<object> StaticWriter;
            internal Func<object, object> InstanceReader;
            internal Delegate TypedInstanceRefGetter;

            internal FieldSlot(FieldInfo field) => Field = field;
        }

        private static readonly object sync = new();
        private static readonly Dictionary<FieldInfo, int> fieldIndices = new();
        private static readonly Dictionary<(MethodInfo, OpCode), MethodInfo> lifecycleBridges = new();
        private static FieldSlot[] slots = new FieldSlot[32];
        private static int slotCount;
        private static ModuleBuilder bridgeModule;
        private static int bridgeCounter;

        internal static readonly MethodInfo WriteInstanceMethod =
            AccessTools.Method(typeof(DynamicTypeGuard), nameof(WriteInstance));
        internal static readonly MethodInfo WriteStaticMethod =
            AccessTools.Method(typeof(DynamicTypeGuard), nameof(WriteStatic));
        internal static readonly MethodInfo RequireInstanceAddressMethod =
            AccessTools.Method(typeof(DynamicTypeGuard), nameof(RequireInstanceAddress));
        internal static readonly MethodInfo RequireStaticAddressMethod =
            AccessTools.Method(typeof(DynamicTypeGuard), nameof(RequireStaticAddress));
        internal static readonly MethodInfo InstanceAddressSafeDefinition =
            AccessTools.Method(typeof(DynamicTypeGuard), nameof(InstanceAddressSafe));
        internal static readonly MethodInfo DenyOperationMethod =
            AccessTools.Method(typeof(DynamicTypeGuard), nameof(DenyOperation));
        internal static readonly MethodInfo RequireLifecycleMethod =
            AccessTools.Method(typeof(DynamicTypeGuard), nameof(RequireLifecycle));
        internal static readonly MethodInfo AllowsLifecycleMethod =
            AccessTools.Method(typeof(DynamicTypeGuard), nameof(AllowsLifecycle));
        internal static readonly MethodInfo RecordDeniedMethod =
            AccessTools.Method(typeof(DynamicTypeGuard), nameof(RecordDenied));
        internal static readonly MethodInfo RequireReceiverMethod =
            AccessTools.Method(typeof(DynamicTypeGuard), nameof(RequireReceiver));

        internal static bool OwnsModule(Module module)
            => module != null && bridgeModule != null && module.ModuleVersionId == bridgeModule.ModuleVersionId;

        internal static int RegisterField(FieldInfo field)
        {
            field = OriginalGameMetadata.Definition(field);
            lock (sync)
            {
                if (fieldIndices.TryGetValue(field, out int existing)) return existing;
                int index = slotCount;
                var slot = new FieldSlot(field);
                FieldSlot[] table = slots;
                if (index == table.Length)
                {
                    var expanded = new FieldSlot[table.Length * 2];
                    Array.Copy(table, expanded, table.Length);
                    expanded[index] = slot;
                    Volatile.Write(ref slots, expanded);
                }
                else Volatile.Write(ref table[index], slot);
                slotCount++;
                fieldIndices.Add(field, index);
                return index;
            }
        }

        private static FieldSlot GetSlot(int index)
        {
            FieldSlot[] table = Volatile.Read(ref slots);
            if ((uint)index >= (uint)table.Length) throw new UnauthorizedAccessException("Invalid dynamic field guard slot.");
            return Volatile.Read(ref table[index]) ?? throw new UnauthorizedAccessException("Uninitialized dynamic field guard slot.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteInstance(object target, object value, int slotIndex)
        {
            FieldSlot slot = GetSlot(slotIndex);
            FieldInfo field = slot.Field;
            if (value != null && field.FieldType.IsEnum && value.GetType() != field.FieldType)
                value = Enum.ToObject(field.FieldType, value);
            if (!DynamicRootMutation.AllowsField(field, target, value)
                || PawnContinuity.BlocksWrite(field, target, value)
                || !FieldWriteProtection.Allows(field, target, value))
            {
                DeniedField(field);
            }
            if (target == null) throw new NullReferenceException();
            Action<object, object> writer = Volatile.Read(ref slot.InstanceWriter) ?? BuildInstanceWriter(slot);
            writer(target, value);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void WriteStatic(object value, int slotIndex)
        {
            FieldSlot slot = GetSlot(slotIndex);
            FieldInfo field = slot.Field;
            if (value != null && field.FieldType.IsEnum && value.GetType() != field.FieldType)
                value = Enum.ToObject(field.FieldType, value);
            if (PawnContinuity.BlocksWrite(field, null, value)
                || !FieldWriteProtection.Allows(field, null, value))
            {
                DeniedField(field);
            }
            Action<object> writer = Volatile.Read(ref slot.StaticWriter) ?? BuildStaticWriter(slot);
            writer(value);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void RequireInstanceAddress(object target, int slotIndex)
        {
            FieldSlot slot = GetSlot(slotIndex);
            FieldInfo field = slot.Field;
            if (!DynamicWritePolicy.AllowsNativeFields(PublicApiFields.IsAlwaysProtectedOwnedField(field))
                || !DynamicWritePolicy.AllowsNativeTarget(target)
                || !FieldWriteProtection.AllowsAddress(field, target))
            {
                DeniedField(field);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void RequireStaticAddress(int slotIndex)
        {
            FieldSlot slot = GetSlot(slotIndex);
            FieldInfo field = slot.Field;
            if (!DynamicWritePolicy.AllowsNativeFields(PublicApiFields.IsAlwaysProtectedOwnedField(field))
                || !FieldWriteProtection.AllowsAddress(field, null))
            {
                DeniedField(field);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static ref TValue InstanceAddressSafe<TValue>(object target, int slotIndex)
        {
            FieldSlot slot = GetSlot(slotIndex);
            FieldInfo field = slot.Field;
            if (PublicApiFields.IsAlwaysProtectedOwnedField(field)) DeniedField(field);
            if (target == null) throw new NullReferenceException();
            bool targetBlocked = !DynamicWritePolicy.AllowsNativeTarget(target);
            FieldWriteProtection.FieldAddressDecision decision = FieldWriteProtection.EvaluateAddress(field, target);
            if (targetBlocked || decision != FieldWriteProtection.FieldAddressDecision.Allow)
            {
                // Return an isolated copy so read-only value-type operations (e.g., ToString/IntVec3) do not break
                // while any stind/stobj/initobj mutation only touches the discarded copy and leaves live state intact.
                DynamicWritePolicy.Denied();
                Func<object, object> reader = Volatile.Read(ref slot.InstanceReader) ?? BuildInstanceReader(slot);
                TValue current = (TValue)reader(target);
                return ref new StrongBox<TValue>(current).Value;
            }
            var getter = (RefGetter<TValue>)(Volatile.Read(ref slot.TypedInstanceRefGetter) ?? BuildInstanceRefGetter<TValue>(slot));
            return ref getter(target);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void DenyOperation(string description)
        {
            DynamicWritePolicy.Denied();
            ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.DynamicEmissionTamper, detail: description);
            throw new UnauthorizedAccessException("Dynamic type access to protected member was rejected: " + description);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void RequireLifecycle(object receiver, bool departure)
        {
            if (DynamicLifecycleCalls.AllowsReceiver(receiver, departure)) return;
            DynamicWritePolicy.Denied();
            throw new UnauthorizedAccessException("Dynamic type lifecycle mutation of protected target was rejected.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool AllowsLifecycle(object receiver, bool departure)
            => DynamicLifecycleCalls.AllowsReceiver(receiver, departure);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void RecordDenied() => DynamicWritePolicy.Denied();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void RequireReceiver(object value)
        {
            if (value == null) throw new NullReferenceException();
        }

        internal static MethodInfo TryGetLifecycleBridge(MethodInfo method, OpCode opcode)
        {
            if (method == null || method.IsStatic || !method.IsPublic || method.DeclaringType == null || !method.DeclaringType.IsVisible)
                return null;
            ParameterInfo[] parameters = method.GetParameters();
            for (int i = 0; i < parameters.Length; i++)
            {
                Type pt = parameters[i].ParameterType;
                if (pt.IsPointer || pt.IsByRefLike || !IsAccessibleType(pt)) return null;
            }
            if (method.ReturnType != typeof(void) && method.ReturnType != typeof(bool)) return null;

            lock (sync)
            {
                var key = (method, opcode);
                if (lifecycleBridges.TryGetValue(key, out MethodInfo existing)) return existing;
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                bool previous = DynamicWriteCatalogue.Building;
                DynamicWriteCatalogue.Building = true;
                try
                {
                    bridgeModule ??= AssemblyBuilder.DefineDynamicAssembly(
                        new AssemblyName("LihuatTypeGuardBridges_" + Guid.NewGuid().ToString("N")),
                        AssemblyBuilderAccess.Run).DefineDynamicModule("Bridges");
                    TypeBuilder tb = bridgeModule.DefineType(
                        "Bridge_" + Interlocked.Increment(ref bridgeCounter),
                        TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class);
                    Type[] sig = new[] { method.DeclaringType }.Concat(parameters.Select(p => p.ParameterType)).ToArray();
                    MethodBuilder mb = tb.DefineMethod("Invoke", MethodAttributes.Public | MethodAttributes.Static, method.ReturnType, sig);
                    ILGenerator il = mb.GetILGenerator();
                    Label denied = il.DefineLabel();
                    bool departure = method.Name == nameof(Thing.DeSpawn) || method.Name == nameof(Thing.ForceSetStateToUnspawned);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(departure ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Call, AllowsLifecycleMethod);
                    il.Emit(OpCodes.Brfalse, denied);
                    for (int i = 0; i < sig.Length; i++) il.Emit(OpCodes.Ldarg, (short)i);
                    il.Emit(opcode, method);
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(denied);
                    il.Emit(OpCodes.Call, RecordDeniedMethod);
                    if (method.ReturnType == typeof(bool)) il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);
                    Type baked = tb.CreateTypeInfo().AsType();
                    MethodInfo invoke = baked.GetMethod("Invoke", BindingFlags.Public | BindingFlags.Static);
                    lifecycleBridges.Add(key, invoke);
                    return invoke;
                }
                finally { DynamicWriteCatalogue.Building = previous; }
            }
        }

        private static bool IsAccessibleType(Type type)
        {
            if (type.IsByRef || type.IsArray) return IsAccessibleType(type.GetElementType());
            if (!type.IsVisible) return false;
            if (type.IsGenericType)
            {
                Type[] args = type.GetGenericArguments();
                for (int i = 0; i < args.Length; i++)
                    if (!IsAccessibleType(args[i])) return false;
            }
            return true;
        }

        private static void DeniedField(FieldInfo field)
        {
            DynamicWritePolicy.Denied();
            if (PublicApiFields.IsProtectedOwnedField(field))
                ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.DynamicEmissionTamper, field);
            throw new UnauthorizedAccessException("Dynamic type mutation of protected state was rejected: "
                + (field.DeclaringType?.FullName ?? "<global>") + "." + field.Name);
        }

        private static Action<object, object> BuildInstanceWriter(FieldSlot slot)
        {
            lock (slot)
            {
                if (slot.InstanceWriter != null) return slot.InstanceWriter;
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                bool previous = DynamicWriteCatalogue.Building;
                DynamicWriteCatalogue.Building = true;
                try
                {
                    FieldInfo field = slot.Field;
                    var dm = new DynamicMethod(Guid.NewGuid().ToString("N"), typeof(void),
                        new[] { typeof(object), typeof(object) }, typeof(DynamicTypeGuard).Module, true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, field.DeclaringType);
                    il.Emit(OpCodes.Ldarg_1);
                    if (field.FieldType.IsValueType) il.Emit(OpCodes.Unbox_Any, field.FieldType);
                    else if (field.FieldType != typeof(object)) il.Emit(OpCodes.Castclass, field.FieldType);
                    il.Emit(OpCodes.Stfld, field);
                    il.Emit(OpCodes.Ret);
                    var writer = dm.CreateDelegate<Action<object, object>>();
                    Volatile.Write(ref slot.InstanceWriter, writer);
                    return writer;
                }
                finally { DynamicWriteCatalogue.Building = previous; }
            }
        }

        private static Action<object> BuildStaticWriter(FieldSlot slot)
        {
            lock (slot)
            {
                if (slot.StaticWriter != null) return slot.StaticWriter;
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                bool previous = DynamicWriteCatalogue.Building;
                DynamicWriteCatalogue.Building = true;
                try
                {
                    FieldInfo field = slot.Field;
                    var dm = new DynamicMethod(Guid.NewGuid().ToString("N"), typeof(void),
                        new[] { typeof(object) }, typeof(DynamicTypeGuard).Module, true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    if (field.FieldType.IsValueType) il.Emit(OpCodes.Unbox_Any, field.FieldType);
                    else if (field.FieldType != typeof(object)) il.Emit(OpCodes.Castclass, field.FieldType);
                    il.Emit(OpCodes.Stsfld, field);
                    il.Emit(OpCodes.Ret);
                    var writer = dm.CreateDelegate<Action<object>>();
                    Volatile.Write(ref slot.StaticWriter, writer);
                    return writer;
                }
                finally { DynamicWriteCatalogue.Building = previous; }
            }
        }

        private static Func<object, object> BuildInstanceReader(FieldSlot slot)
        {
            lock (slot)
            {
                if (slot.InstanceReader != null) return slot.InstanceReader;
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                bool previous = DynamicWriteCatalogue.Building;
                DynamicWriteCatalogue.Building = true;
                try
                {
                    FieldInfo field = slot.Field;
                    var dm = new DynamicMethod(Guid.NewGuid().ToString("N"), typeof(object),
                        new[] { typeof(object) }, typeof(DynamicTypeGuard).Module, true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, field.DeclaringType);
                    il.Emit(OpCodes.Ldfld, field);
                    if (field.FieldType.IsValueType) il.Emit(OpCodes.Box, field.FieldType);
                    il.Emit(OpCodes.Ret);
                    var reader = dm.CreateDelegate<Func<object, object>>();
                    Volatile.Write(ref slot.InstanceReader, reader);
                    return reader;
                }
                finally { DynamicWriteCatalogue.Building = previous; }
            }
        }

        private static Delegate BuildInstanceRefGetter<TValue>(FieldSlot slot)
        {
            lock (slot)
            {
                if (slot.TypedInstanceRefGetter != null) return slot.TypedInstanceRefGetter;
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                bool previous = DynamicWriteCatalogue.Building;
                DynamicWriteCatalogue.Building = true;
                try
                {
                    FieldInfo field = slot.Field;
                    var dm = new DynamicMethod(Guid.NewGuid().ToString("N"), typeof(TValue).MakeByRefType(),
                        new[] { typeof(object) }, typeof(DynamicTypeGuard).Module, true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, field.DeclaringType);
                    il.Emit(OpCodes.Ldflda, field);
                    il.Emit(OpCodes.Ret);
                    Delegate getter = dm.CreateDelegate(typeof(RefGetter<TValue>));
                    Volatile.Write(ref slot.TypedInstanceRefGetter, getter);
                    return getter;
                }
                finally { DynamicWriteCatalogue.Building = previous; }
            }
        }
    }
}
