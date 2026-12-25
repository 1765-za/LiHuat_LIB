using System;
using System.Collections.Generic;
using System.Reflection;
using Verse;
using LihuatLib.Core;

namespace LihuatLib
{
    [StaticConstructorOnStartup]
    public static class LibraryBootstrap
    {
        public static bool BootstrapReady { get; private set; }
        public static bool PreparationReady => LibraryPreparation.Required ? LibraryPreparation.Completed : !LibraryPreparation.Failed;
        public static bool Ready => BootstrapReady && PreparationReady;
        public static bool ScopeCompleted { get; private set; }
        public static int IsolatedFailureCount { get; private set; }
        public static int OptionalFailureCount { get; private set; }
        public static IReadOnlyList<string> StartupFailures { get; private set; } = Array.Empty<string>();
        public static IReadOnlyList<string> OptionalFailures { get; private set; } = Array.Empty<string>();
        public static string PreparationFailure => LibraryPreparation.FailureDetail;
        public static IReadOnlyList<string> PreparationFailures => LibraryPreparation.InstallFailures;

        static LibraryBootstrap()
        {
            Mechanisms.StartupLifecycleBoundary.AllowStartupConstructors();
            LibraryCapabilities.Freeze();
            StarBlood.StarBloodScanPolicy.Freeze();
            Log.Message("[LihuatLib] Capabilities: " + LibraryCapabilities.Enabled);
            if (LibraryCapabilities.Enabled == LibraryCapability.None)
            {
                ScopeCompleted = true;
                BootstrapReady = true;
                return;
            }
            var bootstrapWatch = System.Diagnostics.Stopwatch.StartNew();
            var coreFailures = new List<string>();
            var optionalFailures = new List<string>();
            bool scopeCompleted = false;
            Core.ConsumerAssemblyRegistration.Initialize(LoadedModManager.RunningModsListForReading);
            Mechanisms.LibraryFeatureInstaller.InstallCore(coreFailures);
            double coreMs = bootstrapWatch.Elapsed.TotalMilliseconds;
            try
            {
                using (var scope = Mechanisms.NativeIlGuards.InstallScope(isolateFailures: true,
                    scopeFailureHandler: (MethodBase method, Exception error) =>
                    {
                        string detail = (method?.DeclaringType?.FullName ?? "<method>") + "." + (method?.Name ?? "?")
                            + " (" + error.GetType().Name + ": " + error.Message + ")";
                        coreFailures.Add(detail);
                        Log.Warning("[LihuatLib.Startup] Core guard publication failed (isolated): " + detail);
                    }))
                {
                    Mechanisms.LibraryFeatureInstaller.InstallFeatures(coreFailures);
                    Patches.LibraryPatchInstaller.Install(coreFailures);
                    scope.Commit();
                    scopeCompleted = true;
                }
            }
            catch (Exception error)
            {
                coreFailures.Add("InstallScope (" + error.GetType().Name + ": " + error.Message + ")");
                Log.Error("[LihuatLib.Startup] Core bootstrap scope encountered error: " + error);
            }
            // Optional third-party compatibility patches run in an independent isolated scope so
            // a broken optional mod integration never degrades core readiness or blocks consumers.
            try
            {
                using (var optionalScope = Mechanisms.NativeIlGuards.InstallScope(isolateFailures: true,
                    scopeFailureHandler: (MethodBase method, Exception error) =>
                    {
                        string detail = (method?.DeclaringType?.FullName ?? "<method>") + "." + (method?.Name ?? "?")
                            + " (" + error.GetType().Name + ": " + error.Message + ")";
                        optionalFailures.Add(detail);
                        Log.Warning("[LihuatLib.Startup] Optional compatibility guard failed (non-fatal): " + detail);
                    }))
                {
                    Mechanisms.LibraryFeatureInstaller.InstallOptionalIntegrations(optionalFailures);
                    Patches.LibraryPatchInstaller.InstallOptionalCompatibility(optionalFailures);
                    optionalScope.Commit();
                }
            }
            catch (Exception error)
            {
                optionalFailures.Add("OptionalScope (" + error.GetType().Name + ": " + error.Message + ")");
                Log.Warning("[LihuatLib.Startup] Optional compatibility scope encountered error (non-fatal): " + error.Message);
            }
            VerifyPostBootstrapInvariants(coreFailures, optionalFailures);
            Mechanisms.NuclearModeBoundary.SweepLoadedAssemblies();
            Mechanisms.NativeLoadGate.DrainBlockedLoads();
            Mechanisms.NativeProcessGate.DrainBlockedLaunches();
            Mechanisms.NativeCounterDefense.AuditAndRepair(force: true);
            ScopeCompleted = scopeCompleted;
            IsolatedFailureCount = coreFailures.Count;
            OptionalFailureCount = optionalFailures.Count;
            StartupFailures = coreFailures.ToArray();
            OptionalFailures = optionalFailures.ToArray();
            BootstrapReady = scopeCompleted && coreFailures.Count == 0;
            bool preparationRequired = LibraryPreparation.Required;
            if (!BootstrapReady || (!preparationRequired && LibraryPreparation.HasInstallFailures))
            {
                var failures = new List<string>(coreFailures);
                failures.AddRange(LibraryPreparation.InstallFailures);
                Loading.LoadingDiagnostics.Degraded(scopeCompleted, failures);
            }
            else if (preparationRequired)
                Loading.LoadingDiagnostics.BootstrapReady();
            else
                Loading.LoadingDiagnostics.Ready();
            bootstrapWatch.Stop();
            string summary = "[LihuatLib.Protection] startup bootstrapReady=" + BootstrapReady
                + " ready=" + Ready
                + " preparationPending=" + preparationRequired
                + " scopeCompleted=" + scopeCompleted
                + " stage=" + Loading.ModLoadingBootstrap.EarlyStage
                + " earlyRecovered=" + Loading.ModLoadingBootstrap.EarlyRecovered
                + " hookPrepended=" + Loading.ModLoadingHookBridge.Registered
                + " hookRestored=" + Mechanisms.StartupLifecycleBoundary.HookOrderRestored
                + " prematureCctorBlocked=" + Mechanisms.StartupLifecycleBoundary.BlockedPrematureConstructors
                + " pendingInstallFailures=" + LibraryPreparation.InstallFailureCount
                + " preConsumers=" + Loading.ModLoadingBootstrap.PreProtectedConsumers
                + " reclaimed=" + Mechanisms.StartupHubReclaim.ReclaimedCount
                + " pinned=" + Mechanisms.StartupHubReclaim.PinnedCount
                + " native=" + Mechanisms.NativeIlGuards.NativeCount
                + " managed=" + Mechanisms.NativeIlGuards.ManagedCount
                + " isolatedFailures=" + coreFailures.Count
                + " optionalFailures=" + optionalFailures.Count
                + " scanner=" + LibraryMod.ActiveScanner + " installer=" + LibraryMod.ActiveInstaller
                + " bootstrapMs=" + bootstrapWatch.Elapsed.TotalMilliseconds.ToString("F1")
                + " coreMs=" + coreMs.ToString("F1")
                + " featuresMs=" + (bootstrapWatch.Elapsed.TotalMilliseconds - coreMs).ToString("F1")
                + " stage3Ms=" + Loading.ModLoadingBootstrap.Stage3Ms.ToString("F1")
                + " stage3CommitMs=" + Loading.ModLoadingBootstrap.Stage3CommitMs.ToString("F1")
                + " defScanMs=" + Loading.DefinitionMutationBoundary.TotalScanMs.ToString("F1")
                + " defRegMs=" + Loading.DefinitionMutationBoundary.TotalRegisterMs.ToString("F1")
                + " defMethods=" + Loading.DefinitionMutationBoundary.ProtectedMethods
                + " defWorkers=" + Loading.DefinitionMutationBoundary.LastWorkers
                + " scannerSuppress=[" + Mechanisms.ScannerSuppressionRegistry.FormatSummary() + "]"
                + " nativeDefense=[" + Mechanisms.NativeCounterDefense.FormatSummary() + "]"
                + " nativeLoadGate=[mode=" + Mechanisms.NativeLoadGate.ActiveMode + " blocked=" + Mechanisms.NativeLoadGate.BlockedCount + "]"
                + " processGate=[mode=" + Mechanisms.NativeProcessGate.ActiveMode + " nativeBlocked=" + Mechanisms.NativeProcessGate.BlockedCount + " managedBlocked=" + Loading.ProcessLaunchBoundary.BlockedStarts + "]"
                + " xmlGuard=[" + Loading.DefinitionXmlProtection.FormatSummary() + "]"
                + " nuclear=" + Mechanisms.NuclearModeBoundary.FormatSummary()
                + " stw=" + Mechanisms.NativeEntryBackend.FormatCallStats()
                + " " + Mechanisms.NativeRuntime.FormatReplaceBatchStats()
                + (Mechanisms.NativeIlGuards.ManagedCount > 0 ? " reason=" + Mechanisms.NativeIlGuards.LastFailure : "");
            bool startupDegraded = !BootstrapReady || (!preparationRequired && LibraryPreparation.HasInstallFailures);
            if (!startupDegraded) Log.Message(summary);
            else
            {
                var reported = new List<string>(coreFailures);
                if (!preparationRequired) reported.AddRange(LibraryPreparation.InstallFailures);
                Log.Error(summary + " failures=[" + string.Join("; ", reported) + "]");
            }
            if (preparationRequired) LongEventHandler.ExecuteWhenFinished(() => LongEventHandler.QueueLongEvent(
                LibraryPreparation.Prepare(), StarBlood.StarBloodScanPolicy.CacheOnly
                    ? "Lihuat_LoadingMechanismCache" : "Lihuat_PreparingMechanisms", showExtraUIInfo: false));
            else
            {
                LongEventHandler.ExecuteWhenFinished(() => Mechanisms.NativeCounterDefense.AuditAndRepair(force: true));
                Mechanisms.NativePePrescan.Release();
                Mechanisms.StartupMetadataIndex.Clear();
            }
        }

        private static void VerifyPostBootstrapInvariants(List<string> coreFailures, List<string> optionalFailures)
        {
            if (Loading.ModLoadingBootstrap.EarlyRecovered && !string.IsNullOrEmpty(Loading.ModLoadingBootstrap.RecoveredEarlyFailure))
                optionalFailures.Add("RecoveredEarlyBootstrap (" + Loading.ModLoadingBootstrap.RecoveredEarlyFailure + ")");
            if (!string.IsNullOrEmpty(Loading.ModLoadingBootstrap.EarlyFailure))
                coreFailures.Add("EarlyBootstrap (" + Loading.ModLoadingBootstrap.EarlyFailure + ")");
            if (Mechanisms.NativeIlGuards.RollbackCorrupted)
                coreFailures.Add("NativeRollbackCorrupted (" + Mechanisms.NativeIlGuards.RollbackFailure + ")");
            if (LibraryCapabilities.Has(LibraryCapability.IlDispatch) && !Mechanisms.PatchIntegrity.Installed)
                coreFailures.Add("PatchIntegrity (not installed)");
            if (Configuration.HighMechanismPolicy.NativeProtection)
            {
                if (!Mechanisms.RuntimeBodyBoundary.Installed)
                    coreFailures.Add("RuntimeBodyBoundary (not installed)");
                if (Mechanisms.NativeIlGuards.ManagedCount > 0)
                    coreFailures.Add("NativeFallback (managed=" + Mechanisms.NativeIlGuards.ManagedCount
                        + ", reason=" + Mechanisms.NativeIlGuards.LastFailure + ")");
            }
        }
    }
}
