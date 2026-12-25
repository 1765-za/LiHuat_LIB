using System;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace LihuatLib.Mechanisms
{
    internal static class DynamicWriteBoundary
    {
        internal static void Install()
        {
            if (!LihuatLib.Configuration.HighMechanismPolicy.NativeProtection) return;
            PawnCollectionCalls.Prepare();
            OwnedEmissionBoundary.Install();
            DynamicTypeBoundary.Install();
            NativeIlGuards.Guard(AccessTools.Method(DynamicWriteCatalogue.GeneratorType, nameof(ILGenerator.Emit), new[] { typeof(OpCode), typeof(ConstructorInfo) }),
                AccessTools.Method(typeof(DynamicWriteCatalogue), nameof(DynamicWriteCatalogue.ObserveConstructor)), 0, 1, 2);
            NativeIlGuards.Guard(AccessTools.Method(DynamicWriteCatalogue.GeneratorType, nameof(ILGenerator.Emit), new[] { typeof(OpCode), typeof(FieldInfo) }),
                AccessTools.Method(typeof(DynamicWriteBoundary), nameof(EmitField)), 0, 1, 2);
            NativeIlGuards.Guard(AccessTools.Method(DynamicWriteCatalogue.GeneratorType, nameof(ILGenerator.Emit), new[] { typeof(OpCode), typeof(MethodInfo) }),
                AccessTools.Method(typeof(DynamicWriteBoundary), nameof(EmitCall)), 0, 1, 2);
            NativeIlGuards.Guard(AccessTools.Method(DynamicWriteCatalogue.GeneratorType, nameof(ILGenerator.Emit), new[] { typeof(OpCode), typeof(Type) }),
                AccessTools.Method(typeof(DynamicWriteBoundary), nameof(EmitType)), 0, 1, 2);
            NativeIlGuards.Guard(AccessTools.Method(DynamicWriteCatalogue.GeneratorType, nameof(ILGenerator.EmitCall),
                new[] { typeof(OpCode), typeof(MethodInfo), typeof(Type[]) }),
                AccessTools.Method(typeof(DynamicWriteBoundary), nameof(EmitCallSignature)), 0, 1, 2, 3);
            NativeIlGuards.Guard(AccessTools.DeclaredMethod(typeof(DynamicMethod), nameof(DynamicMethod.Invoke)),
                AccessTools.Method(typeof(DynamicWritePolicy), nameof(DynamicWritePolicy.RequireInvoke)), 0, 4);
            MethodInfo pointer = AccessTools.Method(typeof(RuntimeMethodHandle), nameof(RuntimeMethodHandle.GetFunctionPointer), Type.EmptyTypes);
            MethodInfo publishPointer = AccessTools.Method(typeof(DynamicWriteNative), nameof(DynamicWriteNative.PublishHandle));
            NativeIlGuards.RegisterTransform(pointer, typeof(DynamicWriteNative).FullName, NativeIlGuards.ResultOrder + 1,
                body => IndependentIl.Filter(pointer, body, publishPointer));
            foreach (Type[] signature in new[] { new[] { typeof(Type) }, new[] { typeof(Type), typeof(object) } })
            {
                NativeIlGuards.Guard(AccessTools.Method(typeof(DynamicMethod), nameof(DynamicMethod.CreateDelegate), signature),
                    AccessTools.Method(typeof(DynamicWriteCatalogue), nameof(DynamicWriteCatalogue.Prepare)), 0);
                NativeIlGuards.FilterArguments(AccessTools.Method(typeof(DynamicMethod), nameof(DynamicMethod.CreateDelegate), signature),
                    AccessTools.Method(typeof(DynamicWriteDelegate), nameof(DynamicWriteDelegate.Publish)), 0);
            }
            DynamicIlCatalogue.Install();
            Integrations.HarmonyNativeAddressBoundary.Install();
            GeneratedMethodBoundary.Install();
            ReflectionInvocationBoundary.Install();
            LateAssemblyLoadBoundary.Install();
            NativeIlGuards.OnScopeCommitted(() => DynamicWriteCatalogue.Ready = true);
        }
        private static bool EmitType(ILGenerator generator, OpCode opcode, Type type)
        {
            if (DynamicWriteCatalogue.Ready && !DynamicWriteCatalogue.Building && type != null
                && (opcode == OpCodes.Mkrefany || opcode == OpCodes.Refanyval)
                && DynamicWriteCatalogue.GeneratorType.IsInstanceOfType(generator)
                && !DynamicWriteCatalogue.For(generator).Trusted
                && ObjectAddressCalls.MayContainReferences(type))
            {
                ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.NativeObjectEscape, detail: "Emit:" + opcode.Name + ":" + type.FullName);
                throw new UnauthorizedAccessException("Dynamic emission of " + opcode.Name + " on reference-bearing type was rejected: " + type.FullName);
            }
            return true;
        }
        private static bool EmitField(ILGenerator generator, OpCode opcode, FieldInfo field)
        {
            if (DynamicWriteCatalogue.Ready && !DynamicWriteCatalogue.Building && field != null
                && DynamicWriteCatalogue.GeneratorType.IsInstanceOfType(generator)
                && !DynamicWriteCatalogue.For(generator).Trusted)
                ScannerSuppressionBoundary.RequireDynamicEmission(field);
            if (!DynamicRootMutation.Emit(generator, opcode, field)) return false;
            DynamicWriteCatalogue.Observe(generator, opcode, field);
            if (DynamicWriteCatalogue.Ready && !DynamicWriteCatalogue.Building && field != null
                && (opcode == OpCodes.Stfld || opcode == OpCodes.Stsfld)
                && DynamicWriteCatalogue.GeneratorType.IsInstanceOfType(generator)
                && GeneratedMethodCatalogue.Sensitive(field) && !DynamicWriteCatalogue.For(generator).Trusted)
            {
                generator.Emit(OpCodes.Call, GeneratedFieldWrites.Write(field));
                return false;
            }
            if (DynamicWriteCatalogue.Ready && !DynamicWriteCatalogue.Building && field != null
                && (opcode == OpCodes.Ldflda || opcode == OpCodes.Ldsflda)
                && DynamicWriteCatalogue.GeneratorType.IsInstanceOfType(generator)
                && (PublicApiFields.IsProtectedOwnedField(field) || DynamicWriteCatalogue.ReturnsReference(generator))
                && GeneratedMethodCatalogue.Sensitive(field)
                && !DynamicWriteCatalogue.For(generator).Trusted)
            {
                generator.Emit(OpCodes.Call, GeneratedFieldWrites.Reference(field));
                return false;
            }
            return true;
        }
        private static bool EmitCallSignature(ILGenerator generator, OpCode opcode, MethodInfo method, Type[] optionalParameters)
        {
            if (method == null || DynamicTypeBoundary.IsUnbakedBuilder(method) || optionalParameters?.Length > 0 || method.ContainsGenericParameters)
            {
                DynamicWriteCatalogue.ObserveCall(generator, opcode, method);
                return true;
            }
            return EmitCall(generator, opcode, method);
        }
        private static bool EmitCall(ILGenerator generator, OpCode opcode, MethodInfo method)
        {
            if (DynamicWriteCatalogue.Ready && !DynamicWriteCatalogue.Building && method != null
                && DynamicWriteCatalogue.GeneratorType.IsInstanceOfType(generator)
                && !DynamicWriteCatalogue.For(generator).Trusted)
                ScannerSuppressionBoundary.RequireDynamicEmission(method);
            DynamicWriteCatalogue.ObserveCall(generator, opcode, method);
            bool pointerLoad = opcode == OpCodes.Ldftn || opcode == OpCodes.Ldvirtftn;
            if (DynamicWriteCatalogue.Ready && !DynamicWriteCatalogue.Building && (opcode == OpCodes.Call || pointerLoad)
                && DynamicWriteCatalogue.GeneratorType.IsInstanceOfType(generator)
                && !DynamicWriteCatalogue.For(generator).Trusted
                && (ObjectAddressCalls.Replacement(method) ?? MarshalAccessBoundary.Replacement(method)) is MethodInfo address)
            {
                generator.Emit(pointerLoad ? OpCodes.Ldftn : OpCodes.Call, address);
                return false;
            }
            if (DynamicWriteCatalogue.Ready && !DynamicWriteCatalogue.Building && method != null
                && pointerLoad
                && DynamicWriteCatalogue.GeneratorType.IsInstanceOfType(generator)
                && !DynamicWriteCatalogue.For(generator).Trusted
                && (ScannerSuppressionPolicy.IsProtectedInternalTarget(method) || PatchIntegrity.IsProtectedHub(method)))
            {
                Assembly caller = ScannerSuppressionRegistry.FindExternalCaller(out HarmonyCallContext hctx);
                if (caller != null && hctx != HarmonyCallContext.PatchCompilation)
                {
                    ScannerSuppressionRegistry.RecordViolation(caller, TamperKind.NativeEntryHijack, method, "DynamicLdftn");
                    throw new UnauthorizedAccessException("Dynamic ldftn targeting protected infrastructure or hub method was rejected: "
                        + (method.DeclaringType?.FullName ?? "<global>") + "." + method.Name);
                }
            }
            if (DynamicWriteCatalogue.Ready && !DynamicWriteCatalogue.Building && method != null
                && (opcode == OpCodes.Call || opcode == OpCodes.Callvirt)
                && DynamicWriteCatalogue.GeneratorType.IsInstanceOfType(generator)
                && !DynamicWriteCatalogue.For(generator).Trusted
                && (UnsafeFieldMetadata.Resolve(method) is FieldInfo unsafeField && GeneratedMethodCatalogue.Sensitive(unsafeField)
                    || UnsafeFieldMetadata.SensitiveCall(method)))
            {
                generator.Emit(OpCodes.Call, GeneratedMethodBody.For(method));
                return false;
            }
            if (DynamicWriteCatalogue.Ready && !DynamicWriteCatalogue.Building && method != null
                && (opcode == OpCodes.Call || opcode == OpCodes.Callvirt)
                && DynamicWriteCatalogue.GeneratorType.IsInstanceOfType(generator)
                && DynamicLifecycleCalls.Candidate(method, opcode)
                && !DynamicWriteCatalogue.For(generator).Trusted
                && DynamicLifecycleCalls.TryWrap(method, opcode, out DynamicMethod guarded))
            {
                generator.Emit(OpCodes.Call, guarded);
                return false;
            }
            return true;
        }
    }
}
