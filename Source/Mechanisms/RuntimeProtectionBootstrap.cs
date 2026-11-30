namespace LihuatLib.Mechanisms
{
    internal static class RuntimeProtectionBootstrap
    {
        private static bool installed;
        internal static void Install()
        {
            if (installed) return;
            PatchIntegrity.Install();
            RuntimeBodyBoundary.Install();
            ExecutableWriteProtection.Install();
            FieldWriteProtection.Prepare();
            DynamicWriteBoundary.Install();
            installed = true;
        }
    }
}
