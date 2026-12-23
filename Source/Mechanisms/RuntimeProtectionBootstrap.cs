namespace LihuatLib.Mechanisms
{
    internal static class RuntimeProtectionBootstrap
    {
        private static bool installed;
        internal static void Install()
        {
            if (installed) return;
            PatchIntegrity.Install();
            using (var scope = NativeIlGuards.InstallScope())
            {
                RuntimeBodyBoundary.Install();
                ExecutableWriteProtection.Install();
                FieldWriteProtection.Prepare();
                DynamicWriteBoundary.Install();
                ScannerSuppressionBoundary.Install();
                StartupLifecycleBoundary.Install();
                scope.Commit();
            }
            RuntimeBodyBoundary.MarkCommitted();
            PreArmingDelegateAudit.AuditPreloadedAssemblies();
            installed = true;
        }
    }
}
