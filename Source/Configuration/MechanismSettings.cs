using Verse;
using System;

namespace LihuatLib.Configuration
{
    public sealed class MechanismSettings : ModSettings
    {
        private GameplayMechanic disabled;
        private AnalysisScanner scanner;
        private ProtectionInstaller installer;
        private long analysisCacheRevision;
        private bool militaryMode;
        public bool MilitaryMode => militaryMode;
        public HighMechanism DisabledHighMechanisms => militaryMode ? HighMechanism.None
            : HighMechanism.Native | HighMechanism.Scanning | HighMechanism.Maintenance;
        internal void SelectMilitaryMode(bool value) => militaryMode = value;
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
        public event Action<GameplayMechanic> Changed;
        public GameplayMechanic Enabled => GameplayMechanic.All & ~disabled;
        public bool Allows(GameplayMechanic mechanic) => (Enabled & mechanic) == mechanic;
        internal void Apply(GameplayMechanic value) => disabled = GameplayMechanic.All & ~value;
        internal void NotifyChanged(GameplayMechanic changed) => Changed?.Invoke(changed);

        public override void ExposeData()
        {
            Scribe_Values.Look(ref disabled, "disabledMechanics", GameplayMechanic.None);
            Scribe_Values.Look(ref scanner, "analysisScanner", AnalysisScanner.Normal);
            Scribe_Values.Look(ref installer, "protectionInstaller", ProtectionInstaller.Normal);
            Scribe_Values.Look(ref analysisCacheRevision, "analysisCacheRevision", 0L);
            Scribe_Values.Look(ref militaryMode, "militaryMode", false);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                if (!Enum.IsDefined(scanner)) scanner = AnalysisScanner.Normal;
                if (scanner != AnalysisScanner.Native || !Enum.IsDefined(installer)) installer = ProtectionInstaller.Normal;
            }
        }
    }
}
