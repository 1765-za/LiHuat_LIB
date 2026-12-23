using LihuatLib.Presentation;
using LihuatLib.Configuration;
using UnityEngine;
using Verse;

namespace LihuatLib
{
    public sealed class LibraryMod : Mod
    {
        public static MechanismSettings Mechanics { get; private set; } = new MechanismSettings();
        public static AnalysisScanner ActiveScanner { get; private set; }
        public static ProtectionInstaller ActiveInstaller { get; private set; }
        public static bool RenderDefenseActive { get; private set; }
        public static bool StrictRenderDefenseActive { get; private set; }
        internal static bool UseDualNative => ActiveInstaller == ProtectionInstaller.Native && Mechanisms.NativePePrescan.Enabled;
        internal static long ActiveAnalysisCacheRevision { get; private set; }
        private static LibraryMod instance;
        public LibraryMod(ModContentPack content) : base(content)
        {
            Core.LibraryCapabilities.Enable(Core.LibraryCapability.IlDispatch | Core.LibraryCapability.RuntimeIl);
            instance = this;
            Mechanics = GetSettings<MechanismSettings>();
            ConfigureStartup(Mechanics);
            Loading.LoadingDiagnostics.Open(LoadedModManager.RunningModsListForReading, Mechanics.MilitaryMode);
            if (Mechanics.MilitaryMode) Mechanics.Apply(GameplayMechanic.All);
            HighMechanismPolicy.Initialize(Mechanics.DisabledHighMechanisms);
            Core.ConsumerAssemblyRegistration.Initialize(LoadedModManager.RunningModsListForReading);
            Mechanisms.NativeEntryBackend.Initialize();
            if (HighMechanismPolicy.NativeProtection)
            {
                Mechanisms.StartupHubReclaim.ReclaimCriticalHubs();
                Mechanisms.RuntimeProtectionBootstrap.Install();
                Mechanisms.StartupHubReclaim.PinProtectedHubs();
            }
            else
            {
                Mechanisms.PatchIntegrity.Install();
            }
            Patches.AnalysisLoadingPatch.Install();
        }
        internal static void ConfigureStartup(MechanismSettings settings)
        {
            ActiveScanner = settings.Scanner;
            ActiveInstaller = settings.Installer;
            ActiveAnalysisCacheRevision = settings.AnalysisCacheRevision;
            RenderDefenseActive = settings.MilitaryMode && settings.RenderDefense;
            StrictRenderDefenseActive = RenderDefenseActive && settings.StrictRenderDefense;
            LihuatLib.Mechanisms.NativePePrescan.Enabled = settings.MilitaryMode && ActiveScanner == AnalysisScanner.Native;
        }
        public override string SettingsCategory() => Content.Name;
        public static void OpenMechanismSettings() => Find.WindowStack.Add(new MechanismSettingsWindow(instance));
        internal void SelectMilitaryMode(bool enabled)
        {
            if (Mechanics.MilitaryMode == enabled) return;
            Mechanics.SelectMilitaryMode(enabled);
            WriteSettings();
        }
        internal static void SelectRenderDefense(bool enabled)
        {
            if (Mechanics.RenderDefense == enabled) return;
            Mechanics.SelectRenderDefense(enabled);
            instance?.WriteSettings();
        }
        internal static void SelectStrictRenderDefense(bool enabled)
        {
            if (Mechanics.StrictRenderDefense == enabled) return;
            Mechanics.SelectStrictRenderDefense(enabled);
            instance?.WriteSettings();
        }
        internal void SelectScanner(AnalysisScanner scanner)
        {
            if (Mechanics.Scanner == scanner) return;
            Mechanics.SelectScanner(scanner);
            WriteSettings();
        }
        internal void SelectInstaller(ProtectionInstaller installer)
        {
            if (Mechanics.Installer == installer) return;
            Mechanics.SelectInstaller(installer);
            WriteSettings();
        }
        public void ApplyMechanisms(GameplayMechanic enabled)
        {
            enabled &= GameplayMechanic.All;
            if (enabled == Mechanics.Enabled) return;
            GameplayMechanic changed = enabled ^ Mechanics.Enabled;
            Mechanics.Apply(enabled);
            if ((changed & GameplayMechanic.TrueDamage) != 0)
                LihuatGame.Current?.StarPaths.RefreshMechanisms();
            Mechanics.NotifyChanged(changed);
            WriteSettings();
        }
        public override void DoSettingsWindowContents(Rect rect)
        {
            var listing = new Listing_Standard();
            listing.Begin(rect);
            try
            {
                SelectMilitaryMode(MilitaryModeSettings.Draw(listing, Mechanics.MilitaryMode));
                bool exemption = Mechanics.DeveloperExemption;
                listing.CheckboxLabeled("Lihuat_DeveloperExemption".Translate(), ref exemption, "Lihuat_DeveloperExemptionTip".Translate());
                if (Mechanics.SelectDeveloperExemption(exemption)) WriteSettings();
                listing.GapLine();
                ScannerSettings.Draw(listing, this);
                listing.GapLine();
                if (listing.ButtonText("Lihuat_MechanismsTitle".Translate())) OpenMechanismSettings();
                listing.GapLine();
                listing.Label("Lihuat_CharactersDescription".Translate());
                listing.Gap();
                if (!LibraryCapabilities.Has(LibraryCapability.CharacterManagement))
                    listing.Label("Lihuat_CharactersCapabilityRequired".Translate());
                else if (Current.ProgramState != ProgramState.Playing || LihuatGame.Current?.Characters == null)
                    listing.Label("Lihuat_CharactersRequiresGame".Translate());
                else if (listing.ButtonText("Lihuat_CharactersTitle".Translate()))
                    CharacterManagerWindow.OpenFromSettings();
            }
            finally { listing.End(); }
        }
    }
}
