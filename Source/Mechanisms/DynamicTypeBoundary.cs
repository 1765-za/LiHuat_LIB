using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    /// <summary>
    /// Guards RuntimeILGenerator emission used by AssemblyBuilder / TypeBuilder / MethodBuilder /
    /// ConstructorBuilder, closing the dynamic-type interface callvirt blind spot without breaking
    /// LihuatPublications or benign dynamic proxy/serializer types.
    /// </summary>
    internal static class DynamicTypeBoundary
    {
        private sealed class AssemblyTrust
        {
            internal readonly bool Trusted;
            internal readonly bool Owned;
            internal readonly bool NuclearBlocked;
            internal AssemblyTrust(bool trusted, bool owned, bool nuclearBlocked)
            { Trusted = trusted; Owned = owned; NuclearBlocked = nuclearBlocked; }
        }

        private static readonly FieldInfo methodBuilderField = DynamicWriteCatalogue.RuntimeGeneratorType == null
            ? null : AccessTools.Field(DynamicWriteCatalogue.RuntimeGeneratorType, "m_methodBuilder");
        private static readonly ConditionalWeakTable<Assembly, AssemblyTrust> trustCache = new();

        internal static void Install()
        {
            Type runtimeGen = DynamicWriteCatalogue.RuntimeGeneratorType;
            if (runtimeGen == null || methodBuilderField == null) return;

            MethodInfo emitField = runtimeGen.GetMethod(nameof(ILGenerator.Emit),
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null,
                new[] { typeof(OpCode), typeof(FieldInfo) }, null);
            if (emitField != null)
                NativeIlGuards.Guard(emitField, AccessTools.Method(typeof(DynamicTypeBoundary), nameof(EmitField)), 0, 1, 2);

            MethodInfo emitMethod = runtimeGen.GetMethod(nameof(ILGenerator.Emit),
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null,
                new[] { typeof(OpCode), typeof(MethodInfo) }, null);
            if (emitMethod != null)
                NativeIlGuards.Guard(emitMethod, AccessTools.Method(typeof(DynamicTypeBoundary), nameof(EmitCall)), 0, 1, 2);

            MethodInfo emitCtor = runtimeGen.GetMethod(nameof(ILGenerator.Emit),
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null,
                new[] { typeof(OpCode), typeof(ConstructorInfo) }, null);
            if (emitCtor != null)
                NativeIlGuards.Guard(emitCtor, AccessTools.Method(typeof(DynamicTypeBoundary), nameof(EmitConstructor)), 0, 1, 2);

            MethodInfo emitType = runtimeGen.GetMethod(nameof(ILGenerator.Emit),
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null,
                new[] { typeof(OpCode), typeof(Type) }, null);
            if (emitType != null)
                NativeIlGuards.Guard(emitType, AccessTools.Method(typeof(DynamicTypeBoundary), nameof(EmitType)), 0, 1, 2);

            MethodInfo emitCallSig = runtimeGen.GetMethod(nameof(ILGenerator.EmitCall),
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null,
                new[] { typeof(OpCode), typeof(MethodInfo), typeof(Type[]) }, null);
            if (emitCallSig != null)
                NativeIlGuards.Guard(emitCallSig, AccessTools.Method(typeof(DynamicTypeBoundary), nameof(EmitCallSignature)), 0, 1, 2, 3);

            MethodInfo emitCalliManaged = runtimeGen.GetMethod(nameof(ILGenerator.EmitCalli),
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null,
                new[] { typeof(OpCode), typeof(CallingConventions), typeof(Type), typeof(Type[]), typeof(Type[]) }, null);
            if (emitCalliManaged != null)
                NativeIlGuards.Guard(emitCalliManaged, AccessTools.Method(typeof(DynamicTypeBoundary), nameof(EmitCalliManaged)), 0);

            MethodInfo emitCalliUnmanaged = runtimeGen.GetMethod(nameof(ILGenerator.EmitCalli),
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null,
                new[] { typeof(OpCode), typeof(CallingConvention), typeof(Type), typeof(Type[]) }, null);
            if (emitCalliUnmanaged != null)
                NativeIlGuards.Guard(emitCalliUnmanaged, AccessTools.Method(typeof(DynamicTypeBoundary), nameof(EmitCalliUnmanaged)), 0);
        }

        internal static bool OwnsGenerator(ILGenerator generator)
        {
            if (generator == null || methodBuilderField == null
                || DynamicWriteCatalogue.GeneratorType.IsInstanceOfType(generator)
                || !DynamicWriteCatalogue.RuntimeGeneratorType.IsInstanceOfType(generator))
                return false;
            MethodBase mb = methodBuilderField.GetValue(generator) as MethodBase;
            Module mod = mb?.Module;
            if (mod == null) return false;
            if (NativeRuntime.OwnsPublication(mod) || DynamicTypeGuard.OwnsModule(mod)) return true;
            Assembly asm = mod.Assembly;
            return asm != null && trustCache.TryGetValue(asm, out AssemblyTrust trust) && trust.Owned;
        }

        private static bool ShouldSkip(ILGenerator generator, out MethodBase ownerMethod)
        {
            ownerMethod = null;
            if (!DynamicWriteCatalogue.Ready || DynamicWriteCatalogue.Building || DynamicWriteCatalogue.InOwnedEmission)
                return true;
            if (generator == null || DynamicWriteCatalogue.GeneratorType.IsInstanceOfType(generator))
                return true;
            ownerMethod = methodBuilderField.GetValue(generator) as MethodBase;
            Module mod = ownerMethod?.Module;
            if (mod == null) return true;
            if (NativeRuntime.OwnsPublication(mod) || DynamicTypeGuard.OwnsModule(mod)) return true;
            Assembly asm = mod.Assembly;
            if (asm == null) return true;
            AssemblyTrust trust = trustCache.GetValue(asm, CreateTrust);
            if (trust.NuclearBlocked)
                throw new UnauthorizedAccessException("Dynamic IL-stream emission from non-whitelisted assembly is blocked under Nuclear mode.");
            return trust.Trusted;
        }

        private static AssemblyTrust CreateTrust(Assembly _)
        {
            Assembly creator = DynamicWriteCatalogue.ResolveCreator();
            bool owned = creator != null && InfrastructureAssemblies.Contains(creator);
            bool trusted = owned || creator == typeof(Pawn).Assembly;
            bool nuclearBlocked = !trusted && NuclearModeBoundary.Active && creator != null && !NuclearModeBoundary.IsWhitelistedAssembly(creator);
            return new AssemblyTrust(trusted, owned, nuclearBlocked);
        }

        internal static bool IsUnbakedBuilder(MemberInfo member)
        {
            if (member == null) return false;
            if (member is MethodBuilder or ConstructorBuilder or FieldBuilder or TypeBuilder) return true;
            if (member is DynamicMethod) return false;
            Type memberType = member.GetType();
            if (memberType.Namespace == "System.Reflection.Emit") return true;
            Type declaring = member.DeclaringType;
            return declaring != null && (declaring is TypeBuilder || declaring.GetType().Namespace == "System.Reflection.Emit");
        }

        private static bool ReturnsReference(MethodBase ownerMethod)
            => ownerMethod is MethodInfo mi && DynamicWriteCatalogue.AddressResult(mi.ReturnType);

        private static bool EmitField(ILGenerator generator, OpCode opcode, FieldInfo field)
        {
            if (field == null || IsUnbakedBuilder(field) || ShouldSkip(generator, out MethodBase ownerMethod)) return true;
            ScannerSuppressionBoundary.RequireDynamicEmission(field);

            bool store = opcode == OpCodes.Stfld || opcode == OpCodes.Stsfld;
            bool address = opcode == OpCodes.Ldflda || opcode == OpCodes.Ldsflda;
            if (!store && !address) return true;

            bool sensitive = GeneratedMethodCatalogue.Sensitive(field) || DynamicRootMutation.Guards(field);
            if (!sensitive) return true;

            if (store)
            {
                if (field.FieldType.IsByRefLike || field.FieldType.IsPointer || field.FieldType.IsFunctionPointer
                    || (!field.IsStatic && field.DeclaringType.IsValueType))
                {
                    EmitPreDeny(generator, (field.DeclaringType?.FullName ?? "<global>") + "." + field.Name);
                    return true;
                }
                int slot = DynamicTypeGuard.RegisterField(field);
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                if (field.FieldType.IsValueType) generator.Emit(OpCodes.Box, field.FieldType);
                generator.Emit(OpCodes.Ldc_I4, slot);
                generator.Emit(OpCodes.Call, field.IsStatic ? DynamicTypeGuard.WriteStaticMethod : DynamicTypeGuard.WriteInstanceMethod);
                return false;
            }

            // Address emission (ldflda / ldsflda)
            if (PublicApiFields.IsAlwaysProtectedOwnedField(field))
            {
                EmitPreDeny(generator, (field.DeclaringType?.FullName ?? "<global>") + "." + field.Name);
                return true;
            }
            if (field.IsStatic)
            {
                int slot = DynamicTypeGuard.RegisterField(field);
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                generator.Emit(OpCodes.Ldc_I4, slot);
                generator.Emit(OpCodes.Call, DynamicTypeGuard.RequireStaticAddressMethod);
                return true;
            }
            if (field.DeclaringType.IsValueType)
            {
                EmitPreDeny(generator, (field.DeclaringType?.FullName ?? "<global>") + "." + field.Name);
                return true;
            }
            int addressSlot = DynamicTypeGuard.RegisterField(field);
            if (ReturnsReference(ownerMethod) || field.FieldType.IsByRefLike || field.FieldType.IsPointer
                || field.FieldType.IsFunctionPointer || !field.FieldType.IsVisible)
            {
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                generator.Emit(OpCodes.Dup);
                generator.Emit(OpCodes.Ldc_I4, addressSlot);
                generator.Emit(OpCodes.Call, DynamicTypeGuard.RequireInstanceAddressMethod);
                return true;
            }
            using (var owned = DynamicWriteCatalogue.EnterOwnedEmission())
            {
                generator.Emit(OpCodes.Ldc_I4, addressSlot);
                generator.Emit(OpCodes.Call, DynamicTypeGuard.InstanceAddressSafeDefinition.MakeGenericMethod(field.FieldType));
            }
            return false;
        }

        private static bool EmitCallSignature(ILGenerator generator, OpCode opcode, MethodInfo method, Type[] optionalParameters)
        {
            if (method == null || IsUnbakedBuilder(method) || optionalParameters?.Length > 0 || method.ContainsGenericParameters) return true;
            return EmitCall(generator, opcode, method);
        }

        private static bool EmitCall(ILGenerator generator, OpCode opcode, MethodInfo method)
        {
            if (method == null || IsUnbakedBuilder(method) || ShouldSkip(generator, out _)) return true;
            ScannerSuppressionBoundary.RequireDynamicEmission(method);

            bool directInvoke = opcode == OpCodes.Call || opcode == OpCodes.Callvirt;
            bool pointerLoad = opcode == OpCodes.Ldftn || opcode == OpCodes.Ldvirtftn;
            if (!directInvoke && !pointerLoad) return true;

            MethodInfo addressReplacement = ObjectAddressCalls.Replacement(method) ?? MarshalAccessBoundary.Replacement(method);
            if (addressReplacement != null)
            {
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                generator.Emit(pointerLoad ? OpCodes.Ldftn : OpCodes.Call, addressReplacement);
                return false;
            }

            MethodInfo collectionReplacement = PawnCollectionCalls.Replacement(method) ?? MapRegistryMutation.Replacement(method);
            if (collectionReplacement != null)
            {
                using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                if (opcode == OpCodes.Ldvirtftn) generator.Emit(OpCodes.Call, DynamicTypeGuard.RequireReceiverMethod);
                generator.Emit(pointerLoad ? OpCodes.Ldftn : OpCodes.Call, collectionReplacement);
                return false;
            }

            if (pointerLoad && (ScannerSuppressionPolicy.IsProtectedInternalTarget(method) || PatchIntegrity.IsProtectedHub(method)))
            {
                EmitPreDeny(generator, "ldftn:" + (method.DeclaringType?.FullName ?? "<global>") + "." + method.Name);
                return true;
            }

            if (RuntimeAuthorityCalls.Changes(method)
                || UnsafeFieldMetadata.SensitiveCall(method)
                || (UnsafeFieldMetadata.Resolve(method) is FieldInfo unsafeField && GeneratedMethodCatalogue.Sensitive(unsafeField)))
            {
                EmitPreDeny(generator, (method.DeclaringType?.FullName ?? "<global>") + "." + method.Name);
                return true;
            }

            if (directInvoke && DynamicLifecycleCalls.Candidate(method, opcode))
            {
                if (method.GetParameters().Length == 0)
                {
                    bool departure = method.Name == nameof(Thing.DeSpawn) || method.Name == nameof(Thing.ForceSetStateToUnspawned);
                    using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                    generator.Emit(OpCodes.Dup);
                    generator.Emit(departure ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    generator.Emit(OpCodes.Call, DynamicTypeGuard.RequireLifecycleMethod);
                    return true;
                }
                MethodInfo bridge = DynamicTypeGuard.TryGetLifecycleBridge(method, opcode);
                if (bridge != null)
                {
                    using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
                    generator.Emit(OpCodes.Call, bridge);
                    return false;
                }
            }

            return true;
        }

        private static bool EmitType(ILGenerator generator, OpCode opcode, Type type)
        {
            if (type == null || IsUnbakedBuilder(type) || ShouldSkip(generator, out _)) return true;
            if ((opcode == OpCodes.Mkrefany || opcode == OpCodes.Refanyval) && ObjectAddressCalls.MayContainReferences(type))
            {
                EmitPreDeny(generator, opcode.Name + ":" + type.FullName);
                return true;
            }
            return true;
        }

        private static bool EmitConstructor(ILGenerator generator, OpCode opcode, ConstructorInfo constructor)
        {
            if (constructor == null || IsUnbakedBuilder(constructor) || ShouldSkip(generator, out _)) return true;
            ScannerSuppressionBoundary.RequireDynamicEmission(constructor);
            if ((opcode == OpCodes.Newobj || opcode == OpCodes.Call) && RuntimeAuthorityCalls.Changes(constructor))
            {
                EmitPreDeny(generator, (constructor.DeclaringType?.FullName ?? "<global>") + "..ctor");
                return true;
            }
            return true;
        }

        private static bool EmitCalliManaged(ILGenerator generator) => GuardCalli(generator);
        private static bool EmitCalliUnmanaged(ILGenerator generator) => GuardCalli(generator);

        private static bool GuardCalli(ILGenerator generator)
        {
            if (ShouldSkip(generator, out _)) return true;
            Assembly caller = ScannerSuppressionRegistry.FindExternalCaller(out _);
            if (caller != null && ScannerSuppressionRegistry.IsSuppressed(caller))
            {
                EmitPreDeny(generator, "calli");
                return true;
            }
            return true;
        }

        private static void EmitPreDeny(ILGenerator generator, string description)
        {
            using var owned = DynamicWriteCatalogue.EnterOwnedEmission();
            generator.Emit(OpCodes.Ldstr, description);
            generator.Emit(OpCodes.Call, DynamicTypeGuard.DenyOperationMethod);
        }
    }
}
