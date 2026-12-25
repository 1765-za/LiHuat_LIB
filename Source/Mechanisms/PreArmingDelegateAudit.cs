using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Verse;

namespace LihuatLib.Mechanisms
{
    /// <summary>
    /// Audits external assemblies loaded before Stage 2 armed for pre-compiled DynamicMethod or
    /// generated delegates cached in already-initialized static fields (e.g., created by an earlier
    /// [ModuleInitializer] during the !DynamicWriteCatalogue.Ready window) and wraps them with
    /// DynamicWritePolicy in place. Uses RuntimeFieldHandle.GetStaticFieldAddress so uninitialized
    /// types and uninitialized &lt;Module&gt;..cctor() initializers are NEVER triggered prematurely.
    /// </summary>
    internal static class PreArmingDelegateAudit
    {
        private static int wrappedDelegates;
        private static readonly Type rtFieldInfoType = typeof(object).Assembly.GetType("System.Reflection.RtFieldInfo", false);
        private static readonly Func<FieldInfo, bool> isFastPathSupported = BindFastPathCheck();
        private static readonly Func<FieldInfo, nint> getStaticFieldAddress = BindStaticFieldAddress();
        internal static int WrappedDelegates => Volatile.Read(ref wrappedDelegates);

        private static Func<FieldInfo, bool> BindFastPathCheck()
        {
            if (rtFieldInfoType == null) return null;
            MethodInfo method = typeof(RuntimeFieldHandle).GetMethod("IsFastPathSupported",
                BindingFlags.Static | BindingFlags.NonPublic, null, new[] { rtFieldInfoType }, null);
            if (method == null) return null;
            try
            {
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                bool previous = DynamicWriteCatalogue.Building;
                DynamicWriteCatalogue.Building = true;
                try
                {
                    var dm = new DynamicMethod("Lihuat_IsFastPathSupported", typeof(bool),
                        new[] { typeof(FieldInfo) }, typeof(PreArmingDelegateAudit).Module, true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, rtFieldInfoType);
                    il.Emit(OpCodes.Call, method);
                    il.Emit(OpCodes.Ret);
                    return dm.CreateDelegate<Func<FieldInfo, bool>>();
                }
                finally { DynamicWriteCatalogue.Building = previous; }
            }
            catch { return null; }
        }

        private static Func<FieldInfo, nint> BindStaticFieldAddress()
        {
            if (rtFieldInfoType == null) return null;
            MethodInfo method = typeof(RuntimeFieldHandle).GetMethod("GetStaticFieldAddress",
                BindingFlags.Static | BindingFlags.NonPublic, null, new[] { rtFieldInfoType }, null);
            if (method == null) return null;
            try
            {
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                bool previous = DynamicWriteCatalogue.Building;
                DynamicWriteCatalogue.Building = true;
                try
                {
                    var dm = new DynamicMethod("Lihuat_GetStaticFieldAddress", typeof(nint),
                        new[] { typeof(FieldInfo) }, typeof(PreArmingDelegateAudit).Module, true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, rtFieldInfoType);
                    il.Emit(OpCodes.Call, method);
                    il.Emit(OpCodes.Ret);
                    return dm.CreateDelegate<Func<FieldInfo, nint>>();
                }
                finally { DynamicWriteCatalogue.Building = previous; }
            }
            catch { return null; }
        }

        /// <summary>
        /// Reads an already-initialized static reference field directly from CoreCLR's pinned GC statics
        /// block without triggering any type or module static constructor. Returns false when the declaring
        /// type has not yet initialized or when the current value is null.
        /// </summary>
        private static unsafe bool TryPeekInitializedStaticField(FieldInfo field, out object value)
        {
            value = null;
            if (field == null || !field.IsStatic || field.IsLiteral
                || (field.Attributes & FieldAttributes.HasFieldRVA) != 0)
                return false;
            Type ft = field.FieldType;
            if (ft.IsValueType || ft.IsPointer || ft.IsFunctionPointer) return false;
            if (rtFieldInfoType == null || isFastPathSupported == null || getStaticFieldAddress == null
                || !rtFieldInfoType.IsInstanceOfType(field))
                return false;
            try
            {
                if (!isFastPathSupported(field)) return false;
                nint addr = getStaticFieldAddress(field);
                if (addr == 0) return false;
                value = Volatile.Read(ref Unsafe.As<nint, object>(ref *(nint*)addr));
                return value != null;
            }
            catch { return false; }
        }

        internal static void AuditPreloadedAssemblies()
        {
            if (!Configuration.HighMechanismPolicy.NativeProtection || !DynamicWriteCatalogue.Ready) return;
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Assembly asm = assemblies[i];
                if (asm == null || asm.IsDynamic || !LifeRetirementGuard.IsExternalAssembly(asm)) continue;
                AuditAssembly(asm);
            }
        }

        internal static void AuditAssembly(Assembly assembly)
        {
            if (assembly == null || assembly.IsDynamic || !LifeRetirementGuard.IsExternalAssembly(assembly)) return;
            if (isFastPathSupported == null || getStaticFieldAddress == null) return;

            using var internalRead = ScannerSuppressionRegistry.EnterInternalRead();
            Type[] types;
            try { types = StartupMetadataIndex.Types(assembly); }
            catch { return; }

            for (int i = 0; i < types.Length; i++)
            {
                Type type = types[i];
                if (type == null || type.ContainsGenericParameters || type.IsInterface || type.IsEnum
                    || typeof(Delegate).IsAssignableFrom(type))
                    continue;
                if (type.IsDefined(typeof(StaticConstructorOnStartup), false)) continue;

                FieldInfo[] fields;
                try
                {
                    fields = type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                }
                catch { continue; }
                if (fields == null || fields.Length == 0) continue;

                for (int f = 0; f < fields.Length; f++)
                {
                    FieldInfo field = fields[f];
                    Type ft;
                    try { ft = field.FieldType; }
                    catch { continue; }
                    if (typeof(Delegate).IsAssignableFrom(ft))
                    {
                        if (!TryPeekInitializedStaticField(field, out object current)) continue;
                        if (current is Delegate del && TryWrapDelegate(del, out Delegate wrapped))
                        {
                            if (TryReplaceStaticField(field, wrapped))
                                Interlocked.Increment(ref wrappedDelegates);
                        }
                    }
                    else if (ft == typeof(Delegate[]))
                    {
                        if (!TryPeekInitializedStaticField(field, out object current)) continue;
                        if (current is Delegate[] arr)
                        {
                            for (int k = 0; k < arr.Length; k++)
                            {
                                if (arr[k] != null && TryWrapDelegate(arr[k], out Delegate wrapped))
                                {
                                    arr[k] = wrapped;
                                    Interlocked.Increment(ref wrappedDelegates);
                                }
                            }
                        }
                    }
                }
            }
        }

        private static bool TryWrapDelegate(Delegate candidate, out Delegate wrapped)
        {
            wrapped = null;
            if (candidate == null || candidate.Target is DynamicWritePolicy || !candidate.HasSingleTarget) return false;
            MethodInfo method = candidate.Method;
            if (method == null) return false;

            DynamicMethod dm = MethodInstructionSource.UnwrapDynamicMethod(method);
            if (dm != null)
            {
                if (DynamicWriteCatalogue.TryGet(dm, out var entry) && entry.Trusted) return false;
                if (!AnalyzeDynamicMethod(dm, out FieldInfo[] sensitiveFields, out bool authority)) return false;
                wrapped = DynamicWriteDelegate.Protect(candidate, sensitiveFields, authority);
                FieldReferenceReads.Record(wrapped, dm, candidate.Target);
                return !ReferenceEquals(wrapped, candidate);
            }

            if (method.Module.Assembly.IsDynamic && !NativeRuntime.OwnsPublication(method.Module)
                && !DynamicTypeGuard.OwnsModule(method.Module)
                && GeneratedMethodCatalogue.TryGet(method, out var policy, generated: true))
            {
                DynamicMethod body = GeneratedMethodBody.For(method);
                int args = candidate.GetType().GetMethod("Invoke").GetParameters().Length;
                Delegate guarded = args == body.GetParameters().Length
                    ? body.CreateDelegate(candidate.GetType())
                    : body.CreateDelegate(candidate.GetType(), candidate.Target);
                wrapped = policy.EntryRequired
                    ? DynamicWriteDelegate.Protect(guarded, policy.Fields, policy.Authority)
                    : guarded;
                FieldReferenceReads.Record(wrapped, method, candidate.Target);
                return !ReferenceEquals(wrapped, candidate);
            }

            return false;
        }

        private static bool AnalyzeDynamicMethod(DynamicMethod dm, out FieldInfo[] sensitiveFields, out bool authority)
        {
            sensitiveFields = Array.Empty<FieldInfo>();
            authority = false;
            List<CodeInstruction> code;
            try { code = MethodInstructionSource.Read(dm); }
            catch { return false; }
            if (code == null || code.Count == 0) return false;

            var fields = new HashSet<FieldInfo>();
            bool returnsRef = DynamicWriteCatalogue.AddressResult(dm.ReturnType);
            bool destructive = false;

            for (int i = 0; i < code.Count; i++)
            {
                CodeInstruction line = code[i];
                if (line.operand is FieldInfo field)
                {
                    bool store = line.opcode == OpCodes.Stfld || line.opcode == OpCodes.Stsfld;
                    bool address = line.opcode == OpCodes.Ldflda || line.opcode == OpCodes.Ldsflda;
                    if ((store || (address && (returnsRef || PublicApiFields.IsProtectedOwnedField(field))))
                        && (GeneratedMethodCatalogue.Sensitive(field) || DynamicRootMutation.Guards(field)))
                    {
                        fields.Add(field);
                    }
                    else if (line.opcode == OpCodes.Ldsfld && RuntimeDelegateBody.SourceOf(field) is MethodInfo orig
                        && ReverseLifecycle.Destructive(orig))
                    {
                        destructive = true;
                    }
                }
                else if (line.operand is MethodBase called && (line.opcode == OpCodes.Call || line.opcode == OpCodes.Callvirt
                    || line.opcode == OpCodes.Newobj || line.opcode == OpCodes.Ldftn))
                {
                    if (RuntimeAuthorityCalls.Changes(called)) authority = true;
                    if (called is MethodInfo mi)
                    {
                        if (ObjectAddressCalls.Replacement(mi) != null || MarshalAccessBoundary.Replacement(mi) != null)
                            destructive = true;
                        if (PawnCollectionCalls.Known(mi) || MapRegistryMutation.Replacement(mi) != null)
                            destructive = true;
                        if (ReverseLifecycle.Destructive(mi))
                            destructive = true;
                        FieldInfo unsafeField = UnsafeFieldMetadata.Resolve(mi);
                        if (unsafeField != null && GeneratedMethodCatalogue.Sensitive(unsafeField))
                            fields.Add(unsafeField);
                        else if (UnsafeFieldMetadata.SensitiveCall(mi))
                            authority = true;
                    }
                }
            }

            if (!destructive) destructive = IndirectFieldMutation.Writes(code, GeneratedMethodCatalogue.Sensitive);
            sensitiveFields = fields.Count == 0 ? Array.Empty<FieldInfo>() : new List<FieldInfo>(fields).ToArray();
            return destructive || authority || sensitiveFields.Length > 0;
        }

        private static bool TryReplaceStaticField(FieldInfo field, Delegate value)
        {
            try
            {
                if (!field.IsInitOnly)
                {
                    field.SetValue(null, value);
                    return true;
                }
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                bool previous = DynamicWriteCatalogue.Building;
                DynamicWriteCatalogue.Building = true;
                try
                {
                    var dm = new DynamicMethod(Guid.NewGuid().ToString("N"), typeof(void),
                        new[] { typeof(object) }, typeof(PreArmingDelegateAudit).Module, true);
                    ILGenerator il = dm.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    if (field.FieldType != typeof(object)) il.Emit(OpCodes.Castclass, field.FieldType);
                    il.Emit(OpCodes.Stsfld, field);
                    il.Emit(OpCodes.Ret);
                    dm.CreateDelegate<Action<object>>()(value);
                    return true;
                }
                finally { DynamicWriteCatalogue.Building = previous; }
            }
            catch { return false; }
        }
    }
}
