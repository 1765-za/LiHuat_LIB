using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using LihuatLib.Configuration;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    /// <summary>
    /// Protects critical startup lifecycle gates during the window between Stage 2 native arming
    /// and StaticConstructorOnStartup completion:
    /// 1) Prevents early-timing external mods from prematurely triggering [StaticConstructorOnStartup]
    ///    class constructors in infrastructure assemblies before Defs finish loading.
    /// 2) Re-asserts ModLoadingHooks.AfterAssembliesLoaded delegate ordering right before host dispatch.
    /// </summary>
    internal static class StartupLifecycleBoundary
    {
        private static bool installed;
        private static volatile bool startupConstructorsAllowed;
        private static int blockedPrematureConstructors;
        private static int hookOrderRestored;

        internal static bool Installed => installed;
        internal static bool StartupConstructorsAllowed => startupConstructorsAllowed;
        internal static int BlockedPrematureConstructors => Volatile.Read(ref blockedPrematureConstructors);
        internal static int HookOrderRestored => Volatile.Read(ref hookOrderRestored);

        internal static void AllowStartupConstructors() => startupConstructorsAllowed = true;

        internal static void Install()
        {
            if (installed || !HighMechanismPolicy.NativeProtection) return;

            MethodInfo runClassCtor = typeof(RuntimeHelpers).GetMethod(
                nameof(RuntimeHelpers.RunClassConstructor),
                BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly,
                null,
                new[] { typeof(RuntimeTypeHandle) },
                null);
            if (runClassCtor != null)
            {
                PatchIntegrity.RegisterProtectedHub(runClassCtor);
                NativeIlGuards.Guard(runClassCtor,
                    AccessTools.DeclaredMethod(typeof(StartupLifecycleBoundary), nameof(AllowClassConstructor)), 0);
            }

            Type hooksType = AccessTools.TypeByName("UnityStubs.ModLoadingHooks");
            MethodInfo runAfterLoaded = hooksType?.GetMethod(
                "RunAfterAssembliesLoaded",
                BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly,
                null,
                new[] { typeof(IReadOnlyList<Assembly>) },
                null);
            if (runAfterLoaded != null)
            {
                PatchIntegrity.RegisterProtectedHub(runAfterLoaded);
                NativeIlGuards.Guard(runAfterLoaded,
                    AccessTools.DeclaredMethod(typeof(StartupLifecycleBoundary), nameof(BeforeRunAfterAssembliesLoaded)));
            }

            if (NativeIlGuards.InInstallScope) NativeIlGuards.OnScopeCommitted(() => installed = true);
            else installed = true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool AllowClassConstructor(RuntimeTypeHandle handle)
        {
            if (startupConstructorsAllowed || PlayDataLoader.Loaded || !ScannerSuppressionRegistry.IsActive || ScannerSuppressionRegistry.IsInternalRead)
                return true;
            if (handle.Value == IntPtr.Zero) return true;
            Type target;
            try { target = Type.GetTypeFromHandle(handle); }
            catch { return true; }
            if (target == null) return true;
            Assembly targetAsm = target.Assembly;
            if (targetAsm == null || targetAsm.IsDynamic || !InfrastructureAssemblies.ContainsUnobserved(targetAsm))
                return true;
            if (!target.IsDefined(typeof(StaticConstructorOnStartup), false))
                return true;

            Assembly caller = ScannerSuppressionRegistry.FindExternalCaller(out _);
            if (caller == null) return true;

            Interlocked.Increment(ref blockedPrematureConstructors);
            ScannerSuppressionRegistry.RecordViolation(caller, TamperKind.ProtectedHubTamper, target, "PrematureStaticConstructor");
            try
            {
                Log.Warning("[LihuatLib.Startup] Blocked premature StaticConstructorOnStartup trigger on "
                    + target.FullName + " by assembly " + (caller.GetName().Name ?? "<unknown>") + ".");
            }
            catch { }
            throw new UnauthorizedAccessException(
                "Premature external trigger of protected startup static constructor was rejected: " + target.FullName + ".");
        }

        private static bool BeforeRunAfterAssembliesLoaded()
        {
            if (Loading.ModLoadingHookBridge.EnsureOrdered())
                Interlocked.Increment(ref hookOrderRestored);
            return true;
        }
    }
}
