using System;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Mechanisms;

namespace LihuatLib.Integrations
{
    internal static class HarmonyNativeDetourBoundary
    {
        private static MethodInfo getNativeBody;
        private static PropertyInfo tripleCurrent;
        private static bool nativeBodyResolved;

        internal static void Install() => InstallFor(typeof(Harmony).Assembly);

        internal static void InstallFor(Assembly assembly)
        {
            Type platform = assembly.GetType("MonoMod.Core.Platforms.PlatformTriple", true);
            MethodInfo entryGate = AccessTools.DeclaredMethod(typeof(HarmonyNativeDetourBoundary), nameof(RequireEntry));
            foreach (MethodInfo method in AccessTools.GetDeclaredMethods(platform))
            {
                if (method.Name == "CreateNativeDetour" || method.Name == "CreateSimpleDetour")
                {
                    PatchIntegrity.RegisterProtectedHub(method);
                    NativeIlGuards.Guard(method, entryGate, 1, method.GetParameters().Length);
                }
            }

            Type factory = assembly.GetType("MonoMod.Core.Platforms.PlatformTripleDetourFactory", false);
            if (factory != null)
            {
                MethodInfo managedGate = AccessTools.DeclaredMethod(typeof(HarmonyNativeDetourBoundary), nameof(RequireManagedDetour));
                foreach (MethodInfo method in AccessTools.GetDeclaredMethods(factory))
                {
                    if (method.Name is "CreateDetour" or "CreateNativeDetour")
                    {
                        PatchIntegrity.RegisterProtectedHub(method);
                    }
                    else if (method.Name == "CreateOrdinaryDetour")
                    {
                        ParameterInfo[] parameters = method.GetParameters();
                        if (parameters.Length >= 2 && parameters[0].ParameterType == typeof(MethodBase) && parameters[1].ParameterType == typeof(MethodBase))
                        {
                            PatchIntegrity.RegisterProtectedHub(method);
                            NativeIlGuards.Guard(method, managedGate, 1, 2);
                        }
                    }
                    else if (method.Name == "CreateAsyncDetour")
                    {
                        ParameterInfo[] parameters = method.GetParameters();
                        if (parameters.Length >= 3 && parameters[0].ParameterType == typeof(MethodBase) && parameters[2].ParameterType == typeof(MethodBase))
                        {
                            PatchIntegrity.RegisterProtectedHub(method);
                            NativeIlGuards.Guard(method, managedGate, 1, 3);
                        }
                    }
                }
            }

            Type windowsSystem = assembly.GetType("MonoMod.Core.Platforms.Systems.WindowsSystem", false);
            if (windowsSystem != null)
            {
                MethodInfo patchData = AccessTools.DeclaredMethod(windowsSystem, "PatchData");
                if (patchData != null)
                {
                    ParameterInfo[] parameters = patchData.GetParameters();
                    if (parameters.Length >= 3 && parameters[1].ParameterType == typeof(IntPtr)
                        && parameters[2].ParameterType == typeof(ReadOnlySpan<byte>))
                    {
                        PatchIntegrity.RegisterProtectedHub(patchData);
                        MethodInfo patchGate = AccessTools.DeclaredMethod(typeof(HarmonyNativeDetourBoundary), nameof(RequirePatchData));
                        NativeIlGuards.Guard(patchData, patchGate, 2, 3);
                    }
                }
            }
        }

        internal static void TrackNativeBody(MethodBase method)
        {
            if (method == null || method.IsAbstract || method.ContainsGenericParameters) return;
            try
            {
                ExecutableWriteProtection.Track(RuntimeMethodAddress.Get(method));
                if (!nativeBodyResolved)
                {
                    Type platform = typeof(Harmony).Assembly.GetType("MonoMod.Core.Platforms.PlatformTriple", false);
                    tripleCurrent = platform?.GetProperty("Current", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    getNativeBody = platform?.GetMethod("GetNativeMethodBody", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, new[] { typeof(MethodBase) }, null);
                    nativeBodyResolved = true;
                }
                object triple = tripleCurrent?.GetValue(null);
                if (triple == null || getNativeBody == null) return;
                object raw = getNativeBody.Invoke(triple, new object[] { method });
                if (raw is IntPtr body && body != IntPtr.Zero) ExecutableWriteProtection.Track(body);
            }
            catch { }
        }

        private static void RequireManagedDetour(MethodBase source, MethodBase target)
        {
            if (CoreClrEntryAddress.CompilingControl)
                throw new UnauthorizedAccessException("Cannot detour a method body during protected publication.");
            if (PatchIntegrity.IsDetourBlocked(source, target))
            {
                PatchIntegrity.RecordRejectedDetour();
                ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.InfrastructureDetour, source);
                throw new UnauthorizedAccessException("Cannot detour a protected method: "
                    + (source?.DeclaringType?.FullName ?? "<global>") + "." + (source?.Name ?? "<unknown>") + ".");
            }
            if (ScannerSuppressionRegistry.IsActive && ScannerSuppressionRegistry.HasSuppressedAssemblies
                && ScannerSuppressionPolicy.IsRuntimeOrPatchingInfrastructure(source))
            {
                Assembly caller = ScannerSuppressionRegistry.FindExternalCaller(out _);
                if (caller != null && ScannerSuppressionRegistry.IsSuppressed(caller)
                    && source?.Module.Assembly != caller)
                {
                    ScannerSuppressionRegistry.RecordSuppressedOperation(caller, "ManagedDetour", source);
                    PatchIntegrity.RecordRejectedDetour();
                    throw new UnauthorizedAccessException("Suppressed scanner cannot detour runtime or patching infrastructure: "
                        + (source?.DeclaringType?.FullName ?? "<global>") + "." + (source?.Name ?? "<unknown>") + ".");
                }
            }
        }

        private static void RequireEntry(IntPtr address, IntPtr writable)
        {
            if (CoreClrEntryAddress.CompilingControl)
                throw new UnauthorizedAccessException("Cannot detour a method body during protected publication.");
            ExecutableWriteProtection.RequireWrite(address, 16);
            if (writable != IntPtr.Zero && writable != address)
                ExecutableWriteProtection.RequireWrite(writable, 16);
        }

        private static void RequirePatchData(IntPtr address, ReadOnlySpan<byte> data)
        {
            if (CoreClrEntryAddress.CompilingControl)
                throw new UnauthorizedAccessException("Cannot patch executable memory during protected publication.");
            ExecutableWriteProtection.RequireWrite(address, data.Length > 0 ? data.Length : 16);
        }
    }
}
