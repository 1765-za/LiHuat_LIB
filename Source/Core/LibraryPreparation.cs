using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Core
{
    internal static class LibraryPreparation
    {
        internal static bool Required => Configuration.HighMechanismPolicy.Scanning && (LibraryCapabilities.NeedsAnalysis
            || LibraryCapabilities.Has(LibraryCapability.HediffProtection));
        internal static PreparationProgress Progress { get; } = new PreparationProgress();
        private static readonly GuardInstallFailures failures = new();
        private static string fatalFailure;
        private static bool finished;
        internal static bool Completed => finished && !Failed;
        internal static bool Aborted => fatalFailure != null || NativeIlGuards.RollbackCorrupted;
        internal static bool Failed => Aborted || HasInstallFailures;
        internal static string FailureDetail
        {
            get
            {
                if (fatalFailure != null) return fatalFailure;
                if (NativeIlGuards.RollbackCorrupted) return "NativeRollbackCorrupted: " + NativeIlGuards.RollbackFailure;
                string[] pending = failures.Snapshot();
                return pending.Length == 0 ? null : "PreparationInstallFailures (" + pending.Length + "): "
                    + string.Join("; ", pending.Take(8));
            }
        }
        internal static IReadOnlyList<string> InstallFailures => failures.Snapshot();
        internal static int InstallFailureCount => failures.Count;
        internal static bool HasInstallFailures => failures.Count > 0;
        internal static double TotalElapsedMilliseconds { get; private set; }
        internal static double HediffElapsedMilliseconds { get; private set; }

        internal static void RecordInstallFailure(string guardName, MemberInfo target, string reason)
            => failures.Record(guardName, target, reason);

        internal static Action BeginInstallRetry(string guard, MemberInfo target) => failures.BeginRetry(guard, target);

        internal static IEnumerable Prepare()
        {
            finished = false;
            fatalFailure = null;
            bool succeeded = false;
            bool reportedFailure = false;
            var totalWatch = Stopwatch.StartNew();
            HediffElapsedMilliseconds = 0;
            using var diagnostics = LifeDiscoveryMetadata.Batch();
            Progress.Begin((LibraryCapabilities.Has(LibraryCapability.HediffProtection) ? 1 : 0)
                + (LibraryCapabilities.Has(LibraryCapability.StarBlood) ? 3 : 0)
                + (LibraryCapabilities.Has(LibraryCapability.Regeneration) ? 1 : 0)
                + (LifeCallGraphPreparation.Enabled ? 1 : 0)
                + (LibraryCapabilities.NeedsAnalysis ? 1 : 0));
            try
            {
                bool hediffProtection = LibraryCapabilities.Has(LibraryCapability.HediffProtection);
                if (LibraryCapabilities.NeedsAnalysis)
                {
                    foreach (object step in StarBlood.LifeAnalysisPreparation.Prepare(Progress,
                        hediffProtection ? PrepareHediffProtection : null)) yield return step;
                }
                else if (hediffProtection)
                {
                    foreach (object step in PrepareHediffProtection()) yield return step;
                }
                HediffMutationGuard.DiscoverCallers();
                while (HediffMutationGuard.Pending > 0)
                {
                    HediffMutationGuard.Update(startup: true);
                    if (HediffMutationGuard.Pending > 0) yield return null;
                }
                HediffMutationGuard.FlushDeferredInstalls();
                if (NativeIlGuards.RollbackCorrupted)
                {
                    fatalFailure = "NativeRollbackCorrupted: " + NativeIlGuards.LastFailure;
                    throw new InvalidOperationException("Library preparation cannot finish after an unconfirmed native rollback: " + NativeIlGuards.LastFailure, NativeIlGuards.RollbackException);
                }
                if (Configuration.HighMechanismPolicy.NativeProtection && NativeIlGuards.ManagedCount > 0)
                {
                    fatalFailure = "NativeFallback (managed=" + NativeIlGuards.ManagedCount + "): " + NativeIlGuards.LastFailure;
                    throw new InvalidOperationException("Library preparation degraded to managed fallback (" + NativeIlGuards.ManagedCount + "): " + NativeIlGuards.LastFailure);
                }
                IReadOnlyList<string> prepInstallFailures = InstallFailures;
                if (prepInstallFailures.Count > 0)
                {
                    totalWatch.Stop();
                    TotalElapsedMilliseconds = totalWatch.Elapsed.TotalMilliseconds;
                    finished = true;
                    var allFailures = new List<string>(LibraryBootstrap.StartupFailures);
                    allFailures.AddRange(prepInstallFailures);
                    Loading.LoadingDiagnostics.Degraded(LibraryBootstrap.ScopeCompleted, allFailures);
                    Log.Error("[LihuatLib.Preparation] Degraded: ready=False"
                        + " totalMs=" + TotalElapsedMilliseconds.ToString("F1")
                        + " hediffMs=" + HediffElapsedMilliseconds.ToString("F1")
                        + " analysisMs=" + StarBlood.LifeAnalysisPreparation.ElapsedMilliseconds.ToString("F1")
                        + " hediffInstalled=" + HediffMutationGuard.Installed
                        + " hediffRejected=" + HediffMutationGuard.Rejected
                        + " prepInstallFailures=" + prepInstallFailures.Count
                        + " failures=[" + string.Join("; ", prepInstallFailures.Take(16)) + "]");
                    reportedFailure = true;
                    yield break;
                }
                NativeCounterDefense.AuditAndRepair(force: true);
                Progress.Finish();
                totalWatch.Stop();
                TotalElapsedMilliseconds = totalWatch.Elapsed.TotalMilliseconds;
                finished = true;
                succeeded = true;
                if (LibraryBootstrap.BootstrapReady)
                    Loading.LoadingDiagnostics.Ready();
                else
                    Loading.LoadingDiagnostics.Degraded(LibraryBootstrap.ScopeCompleted, LibraryBootstrap.StartupFailures);
                Log.Message("[LihuatLib.Preparation] Complete: ready=" + LibraryBootstrap.Ready
                    + " totalMs=" + TotalElapsedMilliseconds.ToString("F1")
                    + " hediffMs=" + HediffElapsedMilliseconds.ToString("F1")
                    + " analysisMs=" + StarBlood.LifeAnalysisPreparation.ElapsedMilliseconds.ToString("F1")
                    + " hediffInstalled=" + HediffMutationGuard.Installed
                    + " hediffRejected=" + HediffMutationGuard.Rejected
                    + " prepInstallFailures=0"
                    + " nativeEntries=" + NativeIlGuards.NativeCount
                    + " nativeDefense=[" + NativeCounterDefense.FormatSummary() + "]"
                    + " stw=" + NativeEntryBackend.FormatCallStats()
                    + " " + NativeRuntime.FormatReplaceBatchStats());
            }
            finally
            {
                if (!succeeded && !reportedFailure)
                {
                    finished = false;
                    fatalFailure ??= "Preparation terminated before completion";
                    var allFailures = new List<string>(LibraryBootstrap.StartupFailures);
                    allFailures.AddRange(InstallFailures);
                    allFailures.Add("LibraryPreparation (" + FailureDetail + ")");
                    Loading.LoadingDiagnostics.Degraded(LibraryBootstrap.ScopeCompleted, allFailures);
                    Log.Error("[LihuatLib.Preparation] Incomplete/Failed: " + FailureDetail);
                }
                StartupMetadataIndex.Clear();
                NativePePrescan.Release();
                Progress.Close();
            }
        }

        private static IEnumerable PrepareHediffProtection()
        {
            var hediffWatch = Stopwatch.StartNew();
            Progress.Next("Lihuat_PreparationHealth");
            HediffMutationGuard.Discover();
            HediffMutationGuard.DiscoverCallers();
            int completed = 0;
            Progress.Report(0, HediffMutationGuard.Pending);
            while (HediffMutationGuard.Pending > 0)
            {
                int pending = HediffMutationGuard.Pending;
                HediffMutationGuard.Update(startup: true);
                completed += Math.Max(0, pending - HediffMutationGuard.Pending);
                Progress.Report(completed, completed + HediffMutationGuard.Pending);
                if (HediffMutationGuard.Pending > 0) yield return null;
            }
            HediffMutationGuard.FlushDeferredInstalls();
            hediffWatch.Stop();
            HediffElapsedMilliseconds = hediffWatch.Elapsed.TotalMilliseconds;
        }
    }
}
