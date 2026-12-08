using System;
using System.Collections;
using System.Diagnostics;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Core
{
    internal static class LibraryPreparation
    {
        internal static bool Required => Configuration.HighMechanismPolicy.Scanning && (LibraryCapabilities.NeedsAnalysis
            || LibraryCapabilities.Has(LibraryCapability.HediffProtection));
        internal static PreparationProgress Progress { get; } = new PreparationProgress();
        internal static double TotalElapsedMilliseconds { get; private set; }
        internal static double HediffElapsedMilliseconds { get; private set; }

        internal static IEnumerable Prepare()
        {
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
                    throw new InvalidOperationException("Library preparation cannot finish after an unconfirmed native rollback: " + NativeIlGuards.LastFailure, NativeIlGuards.RollbackException);
                Progress.Finish();
                totalWatch.Stop();
                TotalElapsedMilliseconds = totalWatch.Elapsed.TotalMilliseconds;
                Log.Message("[LihuatLib.Preparation] Complete: totalMs=" + TotalElapsedMilliseconds.ToString("F1")
                    + " hediffMs=" + HediffElapsedMilliseconds.ToString("F1")
                    + " analysisMs=" + StarBlood.LifeAnalysisPreparation.ElapsedMilliseconds.ToString("F1")
                    + " hediffInstalled=" + HediffMutationGuard.Installed
                    + " nativeEntries=" + NativeIlGuards.NativeCount
                    + " stw=" + NativeEntryBackend.FormatCallStats()
                    + " " + NativeRuntime.FormatReplaceBatchStats());
            }
            finally
            {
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
