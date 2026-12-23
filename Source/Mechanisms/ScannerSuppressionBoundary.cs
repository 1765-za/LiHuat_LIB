using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace LihuatLib.Mechanisms
{
    internal static class ScannerSuppressionBoundary
    {
        private static readonly Type stackCrawlMarkType = typeof(object).Assembly.GetType("System.Threading.StackCrawlMark", false);
        private static readonly MethodInfo getExecutingAssemblyMark = stackCrawlMarkType == null ? null
            : typeof(Assembly).GetMethod("GetExecutingAssembly", BindingFlags.NonPublic | BindingFlags.Static, null,
                new[] { stackCrawlMarkType.MakeByRefType() }, null);
        private static readonly MethodInfo needsMethodBodyCheckMethod = AccessTools.DeclaredMethod(typeof(ScannerSuppressionBoundary), nameof(NeedsMethodBodyCheck));
        private static readonly MethodInfo needsMethodHandleBodyCheckMethod = AccessTools.DeclaredMethod(typeof(ScannerSuppressionBoundary), nameof(NeedsMethodHandleBodyCheck));
        private static readonly MethodInfo needsFieldReadCheckMethod = AccessTools.DeclaredMethod(typeof(ScannerSuppressionBoundary), nameof(NeedsFieldReadCheck));
        private static readonly MethodInfo allowBodyDirectMethod = AccessTools.DeclaredMethod(typeof(ScannerSuppressionRegistry), nameof(ScannerSuppressionRegistry.AllowMethodBodyDirect));
        private static readonly MethodInfo allowHandleDirectMethod = AccessTools.DeclaredMethod(typeof(ScannerSuppressionRegistry), nameof(ScannerSuppressionRegistry.AllowMethodHandleBodyDirect));
        private static readonly MethodInfo allowProtectedFieldDirectMethod = AccessTools.DeclaredMethod(typeof(ScannerSuppressionRegistry), nameof(ScannerSuppressionRegistry.AllowProtectedFieldReadDirect));
        private static bool installed;
        internal static bool Installed => installed;

        private static bool HasFastCallerMark => stackCrawlMarkType != null && getExecutingAssemblyMark != null;

        internal static void Install()
        {
            if (installed || !Configuration.HighMechanismPolicy.NativeProtection) return;
            Assembly core = typeof(object).Assembly;
            MethodInfo allowBody = AccessTools.DeclaredMethod(typeof(ScannerSuppressionBoundary), nameof(AllowMethodBody));

            Type runtimeMethod = core.GetType("System.Reflection.RuntimeMethodInfo", true);
            MethodInfo methodGetBody = runtimeMethod.GetMethod(nameof(MethodBase.GetMethodBody),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            if (methodGetBody != null)
            {
                PatchIntegrity.RegisterProtectedHub(methodGetBody);
                InstallMethodBodyGuard(methodGetBody, allowBody);
            }

            Type runtimeCtor = core.GetType("System.Reflection.RuntimeConstructorInfo", true);
            MethodInfo ctorGetBody = runtimeCtor.GetMethod(nameof(MethodBase.GetMethodBody),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            if (ctorGetBody != null)
            {
                PatchIntegrity.RegisterProtectedHub(ctorGetBody);
                InstallMethodBodyGuard(ctorGetBody, allowBody);
            }

            InstallMethodBodyUpdaterReadGuards(core);

            Type rtField = core.GetType("System.Reflection.RtFieldInfo", true);
            MethodInfo fieldGetValue = rtField.GetMethod(nameof(FieldInfo.GetValue),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, null, new[] { typeof(object) }, null);
            if (fieldGetValue != null)
            {
                PatchIntegrity.RegisterProtectedHub(fieldGetValue);
                InstallFieldReadGuard(fieldGetValue);
            }

            if (NativeIlGuards.InInstallScope) NativeIlGuards.OnScopeCommitted(() => installed = true);
            else installed = true;
        }

        private static void InstallMethodBodyGuard(MethodInfo target, MethodInfo fallbackGate)
        {
            if (!HasFastCallerMark)
            {
                NativeIlGuards.Guard(target, fallbackGate, 0);
                return;
            }
            string id = typeof(ScannerSuppressionBoundary).FullName + ".MethodBody:" + target.MetadataToken;
            NativeIlGuards.RegisterTransform(target, id, NativeIlGuards.GateOrder, body => BuildMethodBodyWrapper(target, body));
        }

        private static void InstallMethodHandleBodyGuard(MethodInfo target, MethodInfo fallbackGate)
        {
            if (!HasFastCallerMark)
            {
                NativeIlGuards.Guard(target, fallbackGate, 0);
                return;
            }
            string id = typeof(ScannerSuppressionBoundary).FullName + ".HandleBody:" + target.MetadataToken;
            NativeIlGuards.RegisterTransform(target, id, NativeIlGuards.GateOrder, body => BuildMethodHandleBodyWrapper(target, body));
        }

        private static void InstallFieldReadGuard(MethodInfo target)
        {
            if (!HasFastCallerMark)
            {
                NativeIlGuards.Guard(target,
                    AccessTools.DeclaredMethod(typeof(ScannerSuppressionBoundary), nameof(AllowFieldRead)), 0);
                return;
            }
            string id = typeof(ScannerSuppressionBoundary).FullName + ".FieldRead:" + target.MetadataToken;
            NativeIlGuards.RegisterTransform(target, id, NativeIlGuards.GateOrder, body => BuildFieldReadWrapper(target, body));
        }

        private static DynamicMethod BuildMethodBodyWrapper(MethodInfo original, MethodInfo continuation)
        {
            Type[] signature = IndependentIl.Parameters(original);
            DynamicMethod wrapper = IndependentIl.New(original, signature);
            wrapper.InitLocals = false;
            ILGenerator il = wrapper.GetILGenerator();
            LocalBuilder modeLocal = il.DeclareLocal(typeof(int));
            LocalBuilder markLocal = il.DeclareLocal(stackCrawlMarkType);
            Label callOriginal = il.DefineLabel();

            // Single helper call collapses IsActive + type negative-cache + HasSuppressedAssemblies
            // and skips [ThreadStatic] TLS access completely on normal fast-allow calls.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, needsMethodBodyCheckMethod);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, modeLocal);
            il.Emit(OpCodes.Brfalse, callOriginal);

            // StackCrawlMark.LookForMyCallersCaller (2) resolves Frame 2 (direct caller of RuntimeMethodInfo.GetMethodBody)
            // in ~0.8 us with zero allocations instead of walking all 40-80 frames via StackTrace (~18 us).
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Stloc, markLocal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, modeLocal);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Ceq);
            il.Emit(OpCodes.Ldloca, markLocal);
            il.Emit(OpCodes.Call, getExecutingAssemblyMark);
            il.Emit(OpCodes.Call, allowBodyDirectMethod);
            il.Emit(OpCodes.Brtrue, callOriginal);

            EmitDeniedReturn(il, original);

            il.MarkLabel(callOriginal);
            for (int i = 0; i < signature.Length; i++) il.Emit(OpCodes.Ldarg, (short)i);
            il.Emit(OpCodes.Call, continuation);
            il.Emit(OpCodes.Ret);
            return wrapper;
        }

        private static DynamicMethod BuildMethodHandleBodyWrapper(MethodInfo original, MethodInfo continuation)
        {
            Type[] signature = IndependentIl.Parameters(original);
            DynamicMethod wrapper = IndependentIl.New(original, signature);
            wrapper.InitLocals = false;
            ILGenerator il = wrapper.GetILGenerator();
            LocalBuilder markLocal = il.DeclareLocal(stackCrawlMarkType);
            Label callOriginal = il.DefineLabel();

            il.Emit(OpCodes.Call, needsMethodHandleBodyCheckMethod);
            il.Emit(OpCodes.Brfalse, callOriginal);

            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Stloc, markLocal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloca, markLocal);
            il.Emit(OpCodes.Call, getExecutingAssemblyMark);
            il.Emit(OpCodes.Call, allowHandleDirectMethod);
            il.Emit(OpCodes.Brtrue, callOriginal);

            EmitDeniedReturn(il, original);

            il.MarkLabel(callOriginal);
            for (int i = 0; i < signature.Length; i++) il.Emit(OpCodes.Ldarg, (short)i);
            il.Emit(OpCodes.Call, continuation);
            il.Emit(OpCodes.Ret);
            return wrapper;
        }

        private static DynamicMethod BuildFieldReadWrapper(MethodInfo original, MethodInfo continuation)
        {
            Type[] signature = IndependentIl.Parameters(original);
            DynamicMethod wrapper = IndependentIl.New(original, signature);
            wrapper.InitLocals = false;
            ILGenerator il = wrapper.GetILGenerator();
            LocalBuilder markLocal = il.DeclareLocal(stackCrawlMarkType);
            Label callOriginal = il.DefineLabel();

            // Single helper call collapses IsActive + DeclaringType negative-cache and skips [ThreadStatic]
            // TLS lookup on 99.99% of game/mod FieldInfo.GetValue calls.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, needsFieldReadCheckMethod);
            il.Emit(OpCodes.Brfalse, callOriginal);

            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Stloc, markLocal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloca, markLocal);
            il.Emit(OpCodes.Call, getExecutingAssemblyMark);
            il.Emit(OpCodes.Call, allowProtectedFieldDirectMethod);
            il.Emit(OpCodes.Brtrue, callOriginal);

            EmitDeniedReturn(il, original);

            il.MarkLabel(callOriginal);
            for (int i = 0; i < signature.Length; i++) il.Emit(OpCodes.Ldarg, (short)i);
            il.Emit(OpCodes.Call, continuation);
            il.Emit(OpCodes.Ret);
            return wrapper;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int NeedsMethodBodyCheck(MethodBase method)
        {
            if (!ScannerSuppressionRegistry.IsActive) return 0;
            if (ScannerSuppressionPolicy.IsProtectedInternalTarget(method))
                return ScannerSuppressionRegistry.IsInternalRead ? 0 : 2;
            if (!ScannerSuppressionRegistry.HasSuppressedAssemblies) return 0;
            return (ScannerSuppressionRegistry.IsInternalRead || ScannerSuppressionRegistry.InPureHarmonyCompilation) ? 0 : 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool NeedsMethodHandleBodyCheck()
            => ScannerSuppressionRegistry.IsActive && !ScannerSuppressionRegistry.IsInternalRead;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool NeedsFieldReadCheck(FieldInfo field)
            => ScannerSuppressionRegistry.IsActive
                && ScannerSuppressionPolicy.IsProtectedReflectionMember(field)
                && !ScannerSuppressionRegistry.IsInternalRead;

        private static void EmitDeniedReturn(ILGenerator il, MethodInfo original)
        {
            ParameterInfo[] parameters = original.GetParameters();
            int offset = original.IsStatic ? 0 : 1;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].IsOut)
                {
                    il.Emit(OpCodes.Ldarg, (short)(i + offset));
                    il.Emit(OpCodes.Initobj, parameters[i].ParameterType.GetElementType());
                }
            }
            if (original.ReturnType != typeof(void))
            {
                if (!original.ReturnType.IsValueType) il.Emit(OpCodes.Ldnull);
                else
                {
                    LocalBuilder empty = il.DeclareLocal(original.ReturnType);
                    il.Emit(OpCodes.Ldloca, empty);
                    il.Emit(OpCodes.Initobj, original.ReturnType);
                    il.Emit(OpCodes.Ldloc, empty);
                }
            }
            il.Emit(OpCodes.Ret);
        }

        private static void InstallMethodBodyUpdaterReadGuards(Assembly core)
        {
            Type updater = core.GetType("WaylithClr.MethodBodyUpdater", false);
            if (updater == null) return;
            MethodInfo allowHandle = AccessTools.DeclaredMethod(typeof(ScannerSuppressionBoundary), nameof(AllowMethodHandleBody));
            MethodInfo allowMethod = AccessTools.DeclaredMethod(typeof(ScannerSuppressionBoundary), nameof(AllowMethodBody));

            // Guard public TryGetCurrentMethodBody / TryGetDefaultMethodBody overloads directly:
            // they are tiny managed methods (no fixed/unsafe locals) that funnel every Waylith body read.
            foreach (MethodInfo candidate in updater.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (candidate.Name != "TryGetCurrentMethodBody" && candidate.Name != "TryGetDefaultMethodBody") continue;
                ParameterInfo[] parameters = candidate.GetParameters();
                if (parameters.Length < 1) continue;
                Type first = parameters[0].ParameterType;
                if (first == typeof(RuntimeMethodHandle))
                {
                    PatchIntegrity.RegisterProtectedHub(candidate);
                    InstallMethodHandleBodyGuard(candidate, allowHandle);
                }
                else if (first == typeof(MethodBase))
                {
                    PatchIntegrity.RegisterProtectedHub(candidate);
                    InstallMethodBodyGuard(candidate, allowMethod);
                }
            }
        }

        internal static bool AllowMethodBodyRead(MethodBase method) => ScannerSuppressionRegistry.AllowMethodBody(method);

        private static bool AllowMethodBody(MethodBase method) => ScannerSuppressionRegistry.AllowMethodBody(method);

        private static bool AllowMethodHandleBody(RuntimeMethodHandle handle) => ScannerSuppressionRegistry.AllowMethodHandleBody(handle);

        private static bool AllowFieldRead(FieldInfo field) => ScannerSuppressionRegistry.AllowFieldRead(field);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void RequireInfrastructureInvoke(MethodBase method)
        {
            if (method == null || !ScannerSuppressionRegistry.IsActive) return;
            if (!ScannerSuppressionPolicy.IsProtectedReflectionMember(method)) return;
            if (ScannerSuppressionRegistry.IsInternalRead) return;
            RequireInfrastructureInvokeSlow(method);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RequireInfrastructureInvokeSlow(MethodBase method)
        {
            Assembly caller = ScannerSuppressionRegistry.FindExternalCaller(out HarmonyCallContext harmonyContext);
            if (caller == null) return;
            if (harmonyContext == HarmonyCallContext.TranspilerDispatch
                && (Dispatching.NativeDispatcher.IsRegisteredTranspiler(method)
                    || PatchIntegrity.IsAnchoredTranspiler(method)))
                return;
            ScannerSuppressionRegistry.RecordViolation(caller, TamperKind.UnauthorizedInternalInvoke, method);
            throw new UnauthorizedAccessException("External reflection access to protected infrastructure member was rejected: "
                + (method.DeclaringType?.FullName ?? "<global>") + "." + method.Name + ".");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void RequireDynamicEmission(MemberInfo member)
        {
            // MethodCreator.CreateReplacement only emits patches already admitted by PatchIntegrity;
            // allow Harmony itself (outside user transpilers) to re-emit anchored Traveler/Lib patches on shared vanilla methods.
            if (member == null || !ScannerSuppressionRegistry.IsActive
                || !ScannerSuppressionRegistry.HasSuppressedAssemblies
                || ScannerSuppressionRegistry.IsInternalRead
                || ScannerSuppressionRegistry.InPureHarmonyCompilation) return;
            RequireDynamicEmissionSlow(member);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RequireDynamicEmissionSlow(MemberInfo member)
        {
            if (!ScannerSuppressionPolicy.IsProtectedDynamicTarget(member)) return;
            Assembly caller = ScannerSuppressionRegistry.FindExternalCaller(out HarmonyCallContext harmonyContext);
            if (caller == null || !ScannerSuppressionRegistry.IsSuppressed(caller)) return;
            // CoreCLR's InvokerEmitUtil emits an invoke stub on the first MethodBase.Invoke of an already-admitted
            // NativeDispatcher / anchored transpiler inside HarmonyLib.CodeTranspiler.GetResult.
            if (harmonyContext == HarmonyCallContext.TranspilerDispatch
                && member is MethodBase method
                && (Dispatching.NativeDispatcher.IsRegisteredTranspiler(method)
                    || PatchIntegrity.IsAnchoredTranspiler(method)))
                return;
            ScannerSuppressionRegistry.RecordSuppressedOperation(caller, "DynamicEmit", member);
            throw new UnauthorizedAccessException("Suppressed scanner cannot emit dynamic access to protected infrastructure: "
                + (member.DeclaringType?.FullName ?? "<global>") + "." + member.Name + ".");
        }
    }
}
