using Verse;
using System;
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
        private bool developerExemption;
        public bool MilitaryMode => militaryMode;
        public bool RenderDefense => renderDefense;
        public bool StrictRenderDefense => strictRenderDefense;
        public bool DeveloperExemption => developerExemption;
        public HighMechanism DisabledHighMechanisms => militaryMode ? HighMechanism.None
            : HighMechanism.Native | HighMechanism.Scanning | HighMechanism.Maintenance;
        internal void SelectMilitaryMode(bool value) => militaryMode = value;
        internal void SelectRenderDefense(bool value) => renderDefense = value;
        internal void SelectStrictRenderDefense(bool value) => strictRenderDefense = value;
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
            bool exemption = developerExemption;
            Scribe_Values.Look(ref exemption, "developerExemption", false);
            if (Core.ScribeReadContext.LoadingValues(this)) developerExemption = exemption;
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                LoadAnalysisSettings(scanner, installer, analysisCacheRevision);
        }
    }
}
