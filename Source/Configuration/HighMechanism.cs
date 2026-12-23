using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace LihuatLib.Configuration
{
    [Flags]
    public enum HighMechanism
    {
        None = 0,
        Native = 1,
        Scanning = 2,
        AstralArts = 4,
        Maintenance = 8,
        All = Native | Scanning | AstralArts | Maintenance
    }

    public static class HighMechanismPolicy
    {
        private static bool initialized;
        private static bool prepared;
        public static HighMechanism Disabled { get; private set; }
        internal static bool Configured => prepared || initialized;
        public static bool Scanning => (Disabled & HighMechanism.Scanning) == 0;
        public static bool AstralArts => (Disabled & HighMechanism.AstralArts) == 0;
        public static bool Maintenance => (Disabled & HighMechanism.Maintenance) == 0;
        public static bool NativeProtection => (Disabled & (HighMechanism.Native | HighMechanism.Maintenance)) == 0;
        public static bool ScannedProtection => (Disabled & (HighMechanism.Scanning | HighMechanism.Maintenance)) == 0;
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Initialize(HighMechanism disabled)
        {
            MethodBase caller = new StackFrame(1, false).GetMethod();
            if (caller is MethodInfo replacement) caller = Harmony.GetOriginalMethod(replacement);
            if (initialized || caller is not ConstructorInfo || caller.DeclaringType != typeof(LibraryMod))
                throw new InvalidOperationException("High mechanisms are fixed by library startup.");
            HighMechanism selected = disabled & HighMechanism.All;
            if (prepared && selected != Disabled)
                throw new InvalidOperationException("Mod loading and construction selected different high mechanisms.");
            if (!prepared) Select(selected);
            initialized = true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Prepare(HighMechanism disabled)
        {
            MethodBase caller = new StackFrame(1, false).GetMethod();
            if (prepared || initialized || caller?.DeclaringType != typeof(Loading.ModLoadingBootstrap))
                throw new InvalidOperationException("High mechanisms require the mod-loading entry.");
            Select(disabled & HighMechanism.All);
        }

        private static void Select(HighMechanism selected)
        {
            Mechanisms.NativeHighMechanisms.Configure(selected);
            Disabled = selected;
            prepared = true;
            Mechanisms.ScannerSuppressionRegistry.RefreshActiveState();
        }
    }
}
