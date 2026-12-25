using Verse;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace LihuatLib.Configuration
{
    public sealed class MechanismSettings : ModSettings
    {
        internal const AnalysisScanner DefaultScanner = AnalysisScanner.Native;
        internal const ProtectionInstaller DefaultInstaller = ProtectionInstaller.Native;

        private GameplayMechanic disabled;
        private AnalysisScanner scanner = DefaultScanner;
        private ProtectionInstaller installer = DefaultInstaller;
        private long analysisCacheRevision;
        private bool militaryMode;
        private bool renderDefense;
        private bool strictRenderDefense;
        private bool offscreenRenderDefense;
        private bool strictNativeMode;
        private bool nuclearMode;
        private List<string> nuclearWhitelist = new();
        private bool developerExemption;
        public bool MilitaryMode => militaryMode;
        public bool RenderDefense => renderDefense;
        public bool StrictRenderDefense => strictRenderDefense;
        public bool OffscreenRenderDefense => offscreenRenderDefense;
        public bool StrictNativeMode => strictNativeMode;
        public bool NuclearMode => nuclearMode;
        public IReadOnlyList<string> NuclearWhitelist => nuclearWhitelist ?? (IReadOnlyList<string>)Array.Empty<string>();
        public bool DeveloperExemption => developerExemption;
        public HighMechanism DisabledHighMechanisms => militaryMode ? HighMechanism.None
            : HighMechanism.Native | HighMechanism.Scanning | HighMechanism.Maintenance;
        internal void SelectMilitaryMode(bool value) => militaryMode = value;
        internal void SelectRenderDefense(bool value) => renderDefense = value;
        internal void SelectStrictRenderDefense(bool value) => strictRenderDefense = value;
        internal void SelectOffscreenRenderDefense(bool value) => offscreenRenderDefense = value;
        internal void SelectStrictNativeMode(bool value) => strictNativeMode = value;
        internal void SelectNuclearMode(bool value) => nuclearMode = value;
        internal bool IsNuclearWhitelistedPackage(string packageId)
        {
            if (string.IsNullOrWhiteSpace(packageId) || nuclearWhitelist == null) return false;
            string normalized = NormalizePackageId(packageId);
            for (int i = 0; i < nuclearWhitelist.Count; i++)
                if (string.Equals(nuclearWhitelist[i], normalized, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        internal bool SetNuclearWhitelistEntry(string packageId, bool allowed)
        {
            if (string.IsNullOrWhiteSpace(packageId)) return false;
            nuclearWhitelist ??= new List<string>();
            string normalized = NormalizePackageId(packageId);
            int idx = -1;
            for (int i = 0; i < nuclearWhitelist.Count; i++)
            {
                if (string.Equals(nuclearWhitelist[i], normalized, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
            }
            if (allowed)
            {
                if (idx >= 0) return false;
                nuclearWhitelist.Add(normalized);
                return true;
            }
            if (idx < 0) return false;
            nuclearWhitelist.RemoveAt(idx);
            return true;
        }
        internal void LoadNuclearWhitelist(IEnumerable<string> entries)
        {
            nuclearWhitelist = new List<string>();
            if (entries == null) return;
            foreach (string item in entries)
                SetNuclearWhitelistEntry(item, true);
        }
        internal static string NormalizePackageId(string packageId)
        {
            if (string.IsNullOrWhiteSpace(packageId)) return string.Empty;
            string trimmed = packageId.Trim().ToLowerInvariant();
            int suffix = trimmed.IndexOf("_steam", StringComparison.Ordinal);
            if (suffix > 0 && suffix + 6 == trimmed.Length) trimmed = trimmed.Substring(0, suffix);
            return trimmed;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal bool SelectDeveloperExemption(bool value)
        {
            if (value == developerExemption || !UnityData.IsInMainThread
                || Assembly.GetCallingAssembly() != typeof(MechanismSettings).Assembly) return false;
            developerExemption = value;
            return true;
        }
        public AnalysisScanner Scanner => scanner;
        public ProtectionInstaller Installer => scanner == AnalysisScanner.Native ? installer : ProtectionInstaller.Normal;
        internal long AnalysisCacheRevision => analysisCacheRevision;
        internal void SelectScanner(AnalysisScanner value)
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            if (scanner == value) return;
            scanner = value;
            analysisCacheRevision++;
            if (scanner != AnalysisScanner.Native) installer = ProtectionInstaller.Normal;
        }
        internal void SelectInstaller(ProtectionInstaller value)
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            installer = scanner == AnalysisScanner.Native ? value : ProtectionInstaller.Normal;
        }
        internal void LoadAnalysisSettings(AnalysisScanner selectedScanner, ProtectionInstaller selectedInstaller, long revision)
        {
            scanner = Enum.IsDefined(selectedScanner) ? selectedScanner : DefaultScanner;
            installer = scanner == AnalysisScanner.Native
                ? (Enum.IsDefined(selectedInstaller) ? selectedInstaller : DefaultInstaller)
                : ProtectionInstaller.Normal;
            analysisCacheRevision = revision;
        }
        public event Action<GameplayMechanic> Changed;
        public GameplayMechanic Enabled => GameplayMechanic.All & ~disabled;
        public bool Allows(GameplayMechanic mechanic) => (Enabled & mechanic) == mechanic;
        internal void Apply(GameplayMechanic value) => disabled = GameplayMechanic.All & ~value;
        internal void NotifyChanged(GameplayMechanic changed) => Changed?.Invoke(changed);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public override void ExposeData()
        {
            Scribe_Values.Look(ref disabled, "disabledMechanics", GameplayMechanic.None);
            Scribe_Values.Look(ref scanner, "analysisScanner", DefaultScanner);
            Scribe_Values.Look(ref installer, "protectionInstaller", DefaultInstaller);
            Scribe_Values.Look(ref analysisCacheRevision, "analysisCacheRevision", 0L);
            Scribe_Values.Look(ref militaryMode, "militaryMode", false);
            Scribe_Values.Look(ref renderDefense, "renderDefense", false);
            Scribe_Values.Look(ref strictRenderDefense, "strictRenderDefense", false);
            Scribe_Values.Look(ref offscreenRenderDefense, "offscreenRenderDefense", false);
            Scribe_Values.Look(ref strictNativeMode, "strictNativeMode", false);
            Scribe_Values.Look(ref nuclearMode, "nuclearMode", false);
            Scribe_Collections.Look(ref nuclearWhitelist, "nuclearWhitelist", LookMode.Value);
            nuclearWhitelist ??= new List<string>();
            bool exemption = developerExemption;
            Scribe_Values.Look(ref exemption, "developerExemption", false);
            if (Core.ScribeReadContext.LoadingValues(this)) developerExemption = exemption;
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                LoadAnalysisSettings(scanner, installer, analysisCacheRevision);
        }
    }
}
