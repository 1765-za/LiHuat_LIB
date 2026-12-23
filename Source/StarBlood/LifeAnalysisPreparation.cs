using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.IO;
using LihuatLib.Configuration;
using LihuatLib.Mechanisms;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.StarBlood
{
    public static class LifeAnalysisPreparation
    {
        private static long StartupFrameBudgetMs => LibraryMod.UseDualNative ? 40 : 12;
        private static readonly HashSet<ThingDef> races = new HashSet<ThingDef>();
        private static bool ready;
        private static LifeLoadingAnalysis loading;
        private static double typesMs, countersMs, lifecycleMs, regenMs, publishMs, maintainMs;
        internal static bool AnalysisFinished => !LibraryCapabilities.NeedsAnalysis || ready;
        public static bool Ready => AnalysisFinished && !LibraryPreparation.Failed;
        public static double ElapsedMilliseconds { get; private set; }
        private static string CacheDirectory => Path.Combine(GenFilePaths.ConfigFolderPath, "LihuatLib",
            LibraryMod.ActiveScanner switch
            {
                AnalysisScanner.Lab => "StarBloodAnalysisLab",
                AnalysisScanner.Native => "StarBloodAnalysisNative",
                _ => "StarBloodAnalysis"
            });

        internal static void BeginLoading()
        {
            if (ready || loading != null || StarBloodScanPolicy.StartupCacheOnly
                || !LibraryCapabilities.Has(LibraryCapability.StarBlood)) return;
            ConsumerAssemblyRegistration.Initialize(LoadedModManager.RunningModsListForReading);
            loading = new LifeLoadingAnalysis(CacheDirectory,
                LifeCacheOwner.FromMods(LoadedModManager.RunningModsListForReading).ToArray(),
                LoadedModManager.RunningModsListForReading.SelectMany(mod => mod.assemblies.loadedAssemblies).Distinct().ToArray());
            loading.Start();
            Log.Message("[LihuatLib.Analysis] Loading analysis started before XML loading.");
        }

        public static void RegisterRace(ThingDef race)
        {
            LibraryCapabilities.Require(LibraryCapability.StarBlood);
            if (race != null) races.Add(race);
        }

        internal static IEnumerable Prepare(PreparationProgress progress, Func<IEnumerable> afterCallGraph = null)
        {
            if (!LibraryCapabilities.NeedsAnalysis) yield break;
            var watch = Stopwatch.StartNew();
            typesMs = countersMs = lifecycleMs = regenMs = publishMs = maintainMs = 0;
            loading?.Stop();
            if (NativePePrescan.Enabled)
                RuntimeDynamicVerification.VerifyAtStartup(LoadedModManager.RunningModsListForReading.SelectMany(mod => mod.assemblies.loadedAssemblies));
            LifeAnalysisCoordinator.Initialize(CacheDirectory,
                LifeCacheOwner.FromMods(LoadedModManager.RunningModsListForReading), loading);
            if (LifeCallGraphPreparation.Enabled)
                foreach (object step in LifeCallGraphPreparation.Prepare(progress, loading)) yield return step;
            if (afterCallGraph != null)
            {
                watch.Stop();
                foreach (object step in afterCallGraph()) yield return step;
                watch.Start();
            }
            bool completedNormally = false;
            bool batch = LibraryMod.UseDualNative;
            if (batch) LifeExecutionGuard.BeginStartupBatch();
            try
            {
                if (LibraryCapabilities.Has(LibraryCapability.StarBlood))
                    foreach (object step in PrepareStarBlood(progress)) yield return step;
                if (LibraryCapabilities.Has(LibraryCapability.Regeneration))
                {
                    var regenWatch = Stopwatch.StartNew();
                    progress.Next("Lihuat_PreparationRegeneration");
                    using (var scope = NativeIlGuards.InstallScope(isolateFailures: true))
                    {
                        RegenerationGuard.Discover();
                        RegenerationFactoryGuard.Discover();
                        scope.Commit();
                    }
                    RegenerationGuard.RequestAllPending();
                    int total = RegenerationGuard.Pending;
                    progress.Report(0, total);
                    while (RegenerationGuard.Pending > 0)
                    {
                        var slice = Stopwatch.StartNew();
                        while (RegenerationGuard.Pending > 0 && slice.ElapsedMilliseconds < StartupFrameBudgetMs)
                        {
                            int publishedBefore = LifeAnalysisCoordinator.Shared.Published;
                            LifeAnalysisCoordinator.Shared.Pump(true);
                            int drained = RegenerationGuard.DrainReady(deferInstall: batch);
                            if (drained == 0 && LifeAnalysisCoordinator.Shared.Published == publishedBefore)
                            {
                                int remaining = (int)(StartupFrameBudgetMs - slice.ElapsedMilliseconds);
                                if (remaining <= 0 || !LifeAnalysisCoordinator.Shared.WaitForWorker(remaining)) break;
                            }
                        }
                        progress.Report(total - RegenerationGuard.Pending, total);
                        if (RegenerationGuard.Pending > 0) yield return null;
                    }
                    RegenerationGuard.FlushDeferredInstalls();
                    LifeExecutionGuard.FlushStartupBatch();
                    regenMs = regenWatch.Elapsed.TotalMilliseconds;
                }
                var publishWatch = Stopwatch.StartNew();
                progress.Next("Lihuat_PreparationPublish");
                int published = LifeAnalysisCoordinator.Shared.Published + LifeAnalysisDiagnostics.CacheWrites;
                progress.Report(0, LifeAnalysisCoordinator.Shared.Pending);
                while (LifeAnalysisCoordinator.Shared.Pending > 0)
                {
                    var slice = Stopwatch.StartNew();
                    while (LifeAnalysisCoordinator.Shared.Pending > 0 && slice.ElapsedMilliseconds < StartupFrameBudgetMs)
                    {
                        int before = LifeAnalysisCoordinator.Shared.Published + LifeAnalysisDiagnostics.CacheWrites;
                        LifeAnalysisCoordinator.Shared.Pump(true);
                        int after = LifeAnalysisCoordinator.Shared.Published + LifeAnalysisDiagnostics.CacheWrites;
                        if (after == before)
                        {
                            int remaining = (int)(StartupFrameBudgetMs - slice.ElapsedMilliseconds);
                            if (remaining <= 0 || !LifeAnalysisCoordinator.Shared.WaitForWorker(remaining)) break;
                        }
                    }
                    int completed = LifeAnalysisCoordinator.Shared.Published + LifeAnalysisDiagnostics.CacheWrites - published;
                    progress.Report(completed, completed + LifeAnalysisCoordinator.Shared.Pending);
                    if (LifeAnalysisCoordinator.Shared.Pending > 0) yield return null;
                }
                LifeExecutionGuard.EndStartupBatch(flush: true);
                publishMs = publishWatch.Elapsed.TotalMilliseconds;
                completedNormally = true;
            }
            finally
            {
                if (!completedNormally)
                {
                    LifeExecutionGuard.EndStartupBatch(flush: false);
                    LifeRetirementGuard.ClearDeferredInstalls();
                    RegenerationGuard.ClearDeferredInstalls();
                }
            }
            LifeAnalysisCoordinator.Shared.ReleaseSnapshots();
            if (loading != null)
            {
                loading.Release();
                Log.Message("[LihuatLib.Analysis] Loading overlap: " + loading.Summary);
                loading = null;
            }
            LifeAnalysisCoordinator.Shared.FinishLoading();
            if (NativePePrescan.Enabled)
                Log.Message("[LihuatLib.Analysis] Native PE prescan & dynamic verification: " + RuntimeDynamicVerification.FormatSummary());
            NativePePrescan.Release();
            StartupMetadataIndex.Clear();
            var maintainWatch = Stopwatch.StartNew();
            LifeAnalysisDiskCache cache = LifeAnalysisCoordinator.Shared.Cache;
            var maintenance = cache.MaintainAsync();
            while (!maintenance.IsCompleted) yield return null;
            maintenance.GetAwaiter().GetResult();
            maintainMs = maintainWatch.Elapsed.TotalMilliseconds;
            if (NativeIlGuards.RollbackCorrupted)
                throw new InvalidOperationException("Startup analysis cannot report ready after an unconfirmed native rollback: " + NativeIlGuards.LastFailure, NativeIlGuards.RollbackException);
            watch.Stop(); ElapsedMilliseconds = watch.Elapsed.TotalMilliseconds; ready = true;
            Log.Message("[LihuatLib.Analysis] Startup analysis complete: capabilities=" + LibraryCapabilities.Enabled
                + " types=" + LifeResourceEvidence.PreparedTypes
                + " counters=" + LifeResourceEvidence.PreparedCounters + " retirement=" + LifeRetirementGuard.Installed
                + " availability=" + LifeAvailabilityGuard.Installed
                + " regeneration=" + RegenerationGuard.Installed
                + " preparation=" + RegenerationSupplyGuard.Installed
                + " milliseconds=" + ElapsedMilliseconds.ToString("F1")
                + " stages=types:" + typesMs.ToString("F1") + ",counters:" + countersMs.ToString("F1")
                + ",lifecycle:" + lifecycleMs.ToString("F1") + ",regen:" + regenMs.ToString("F1")
                + ",publish:" + publishMs.ToString("F1") + ",maintain:" + maintainMs.ToString("F1")
                + " analyzed=" + LifeAnalysisDiagnostics.Analyzed
                + " cacheHits=" + LifeAnalysisDiagnostics.CacheHits + " cacheInvalid=" + LifeAnalysisDiagnostics.CacheInvalid
                + " cacheOnly=" + StarBloodScanPolicy.CacheOnly + " skipped=" + LifeAnalysisDiagnostics.CacheOnlySkipped
                + " workers=" + LifeAnalysisDiagnostics.PeakWorkers
                + " metadataUnavailable=" + LifeDiscoveryMetadata.Unavailable
                + " snapshotHits=" + LifeAnalysisDiagnostics.SnapshotHits + " retainedSnapshots=" + LifeAnalysisDiagnostics.SnapshotCount
                + " cacheWrites=" + LifeAnalysisDiagnostics.CacheWrites + " skippedWrites=" + LifeAnalysisDiagnostics.SkippedWrites
                + " cacheFailures=" + LifeAnalysisDiagnostics.CacheFailures
                + " writeBatches=" + LifeAnalysisDiagnostics.WriteBatches + " maxWriteBatch=" + LifeAnalysisDiagnostics.MaximumWriteBatch
                + " removedCacheFiles=" + cache.RemovedFiles + " removedCacheBytes=" + cache.RemovedBytes
                + " cleanupFailures=" + cache.CleanupFailures);
        }

        private static IEnumerable PrepareStarBlood(PreparationProgress progress)
        {
            var stageWatch = Stopwatch.StartNew();
            progress.Next("Lihuat_PreparationTypes");
            var types = new HashSet<Type>();
            foreach (ThingDef race in races)
            {
                AddType(race.thingClass, types);
                if (race.comps != null) foreach (CompProperties comp in race.comps) AddType(comp.compClass, types);
            }
            foreach (Type type in typeof(ThingComp).AllSubclassesNonAbstract())
                AddType(type, types);
            foreach (Type type in typeof(Hediff).AllSubclassesNonAbstract()) AddType(type, types);
            foreach (Type type in typeof(HediffComp).AllSubclassesNonAbstract()) AddType(type, types);
            LifeAnalysisCoordinator coordinator = LifeAnalysisCoordinator.Shared;
            progress.Report(0, types.Count);
            foreach (Type type in types) LifeResourceEvidence.PrepareType(type);
            coordinator.Pump(true);
            progress.Report(types.Count, types.Count);
            typesMs = stageWatch.Elapsed.TotalMilliseconds;
            yield return null;
            stageWatch.Restart();
            var counters = new LifeCounterWatch(new LifeResourceEvidence(), () => 0);
            progress.Next("Lihuat_PreparationCounters");
            counters.DiscoverLoadedTypes();
            int total = counters.Pending;
            progress.Report(0, total);
            while (counters.Pending > 0)
            {
                var slice = Stopwatch.StartNew();
                while (counters.Pending > 0 && slice.ElapsedMilliseconds < StartupFrameBudgetMs)
                {
                    int publishedBefore = coordinator.Published;
                    int drained = counters.DrainReady();
                    coordinator.Pump(true);
                    if (drained == 0 && coordinator.Published == publishedBefore)
                    {
                        int remaining = (int)(StartupFrameBudgetMs - slice.ElapsedMilliseconds);
                        if (remaining <= 0 || !coordinator.WaitForWorker(remaining)) break;
                    }
                }
                total = Math.Max(total, counters.Analyzed + counters.Pending);
                progress.Report(counters.Analyzed, total);
                if (counters.Pending > 0) yield return null;
            }
            LifeExecutionGuard.FlushStartupBatch();
            countersMs = stageWatch.Elapsed.TotalMilliseconds;
            stageWatch.Restart();
            progress.Next("Lihuat_PreparationLifecycle");
            LifeRetirementGuard.Discover();
            LifeAvailabilityGuard.Discover();
            LifeRetirementGuard.RequestAllPending();
            total = LifeRetirementGuard.Pending;
            progress.Report(0, total);
            while (LifeRetirementGuard.Pending > 0)
            {
                var slice = Stopwatch.StartNew();
                while (LifeRetirementGuard.Pending > 0 && slice.ElapsedMilliseconds < StartupFrameBudgetMs)
                {
                    int publishedBefore = coordinator.Published;
                    coordinator.Pump(true);
                    int drained = LifeRetirementGuard.DrainReady(deferInstall: LibraryMod.UseDualNative);
                    if (drained == 0 && coordinator.Published == publishedBefore)
                    {
                        int remaining = (int)(StartupFrameBudgetMs - slice.ElapsedMilliseconds);
                        if (remaining <= 0 || !coordinator.WaitForWorker(remaining)) break;
                    }
                }
                progress.Report(total - LifeRetirementGuard.Pending, total);
                if (LifeRetirementGuard.Pending > 0) yield return null;
            }
            LifeRetirementGuard.FlushDeferredInstalls();
            LifeExecutionGuard.FlushStartupBatch();
            lifecycleMs = stageWatch.Elapsed.TotalMilliseconds;
        }

        private static void AddType(Type type, HashSet<Type> types)
        {
            if (type?.IsArray == true)
            {
                AddType(type.GetElementType(), types);
                return;
            }
            if (type == null || type.ContainsGenericParameters || !LifeResourceEvidence.IsCustom(type)
                || !types.Add(type)) return;
            for (Type cursor = type; LifeResourceEvidence.IsCustom(cursor); cursor = cursor.BaseType)
                foreach (FieldInfo field in LifeDiscoveryMetadata.Fields(cursor, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    Type child = field.FieldType;
                    if (child.IsValueType || typeof(Thing).IsAssignableFrom(child) || typeof(Def).IsAssignableFrom(child)) continue;
                    if (typeof(IList).IsAssignableFrom(child) && child.IsGenericType)
                        foreach (Type item in child.GetGenericArguments()) AddType(item, types);
                    else AddType(child, types);
                }
        }
    }
}
