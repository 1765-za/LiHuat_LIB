using Verse;
using LihuatLib.Core;

namespace LihuatLib
{
    [StaticConstructorOnStartup]
    public static class LibraryBootstrap
    {
        static LibraryBootstrap()
        {
            LibraryCapabilities.Freeze();
            StarBlood.StarBloodScanPolicy.Freeze();
            Log.Message("[LihuatLib] Capabilities: " + LibraryCapabilities.Enabled);
            if (LibraryCapabilities.Enabled == LibraryCapability.None) return;
            var bootstrapWatch = System.Diagnostics.Stopwatch.StartNew();
            Core.ConsumerAssemblyRegistration.Initialize(LoadedModManager.RunningModsListForReading);
            Mechanisms.LibraryFeatureInstaller.InstallCore();
            double coreMs = bootstrapWatch.Elapsed.TotalMilliseconds;
            using (var scope = Mechanisms.NativeIlGuards.InstallScope())
            {
                Mechanisms.LibraryFeatureInstaller.InstallFeatures();
                Patches.LibraryPatchInstaller.Install();
                scope.Commit();
            }
            Loading.LoadingDiagnostics.Ready();
            bootstrapWatch.Stop();
            Log.Message("[LihuatLib.Protection] startup native=" + Mechanisms.NativeIlGuards.NativeCount
                + " managed=" + Mechanisms.NativeIlGuards.ManagedCount
                + " scanner=" + LibraryMod.ActiveScanner + " installer=" + LibraryMod.ActiveInstaller
                + " bootstrapMs=" + bootstrapWatch.Elapsed.TotalMilliseconds.ToString("F1")
                + " coreMs=" + coreMs.ToString("F1")
                + " featuresMs=" + (bootstrapWatch.Elapsed.TotalMilliseconds - coreMs).ToString("F1")
                + " stw=" + Mechanisms.NativeEntryBackend.FormatCallStats()
                + " " + Mechanisms.NativeRuntime.FormatReplaceBatchStats()
                + (Mechanisms.NativeIlGuards.ManagedCount > 0 ? " reason=" + Mechanisms.NativeIlGuards.LastFailure : ""));
            if (LibraryPreparation.Required) LongEventHandler.ExecuteWhenFinished(() => LongEventHandler.QueueLongEvent(
                LibraryPreparation.Prepare(), StarBlood.StarBloodScanPolicy.CacheOnly
                    ? "Lihuat_LoadingMechanismCache" : "Lihuat_PreparingMechanisms", showExtraUIInfo: false));
            else
            {
                Mechanisms.NativePePrescan.Release();
                Mechanisms.StartupMetadataIndex.Clear();
            }
        }
    }
}
