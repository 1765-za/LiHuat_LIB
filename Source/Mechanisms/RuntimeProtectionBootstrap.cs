namespace LihuatLib.Mechanisms
{
    internal static class RuntimeProtectionBootstrap
    {
        private static bool installed;
        internal static void Install()
            => Install(LibraryMod.Mechanics.MilitaryMode, LibraryMod.NuclearModeActive);

        internal static void Install(bool militaryMode, bool nuclearMode = false)
        {
            if (installed)
            {
                Loading.ProcessLaunchBoundary.EnsureInstalled(militaryMode, nuclearMode);
                return;
            }
            PatchIntegrity.Install();
            using (var scope = NativeIlGuards.InstallScope())
            {
                RuntimeBodyBoundary.Install();
                ExecutableWriteProtection.Install();
                FieldWriteProtection.Prepare();
                DynamicWriteBoundary.Install();
                NativeCounterDefense.Install();
                ScannerSuppressionBoundary.Install();
                StartupLifecycleBoundary.Install();
                Loading.ProcessLaunchBoundary.Install(militaryMode, nuclearMode);
                scope.Commit();
            }
            RuntimeBodyBoundary.MarkCommitted();
            PreArmingDelegateAudit.AuditPreloadedAssemblies();
            installed = true;
        }
    }
}
