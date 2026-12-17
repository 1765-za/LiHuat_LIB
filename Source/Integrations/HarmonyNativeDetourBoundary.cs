using System;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Mechanisms;

namespace LihuatLib.Integrations
{
    internal static class HarmonyNativeDetourBoundary
    {
        internal static void Install() => InstallFor(typeof(Harmony).Assembly);
        internal static void InstallFor(Assembly assembly)
        {
            Type platform = assembly.GetType("MonoMod.Core.Platforms.PlatformTriple", true);
            MethodInfo gate = AccessTools.DeclaredMethod(typeof(HarmonyNativeDetourBoundary), nameof(RequireEntry));
            foreach (MethodInfo method in AccessTools.GetDeclaredMethods(platform))
                if (method.Name == "CreateNativeDetour" || method.Name == "CreateSimpleDetour")
                    NativeIlGuards.Guard(method, gate, 1, method.GetParameters().Length);
        }

        private static void RequireEntry(IntPtr address, IntPtr writable)
        {
            if (CoreClrEntryAddress.CompilingControl)
                throw new UnauthorizedAccessException("Cannot detour a method body during protected publication.");
            ExecutableWriteProtection.RequireWrite(address, 16);
            if (writable != IntPtr.Zero && writable != address)
                ExecutableWriteProtection.RequireWrite(writable, 16);
        }
    }
}
