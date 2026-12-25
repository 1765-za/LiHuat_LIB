using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class LifeCallGraphPreparation
    {
        internal const int Workers = 2;
        internal static bool Enabled => LibraryCapabilities.NeedsAnalysis && !StarBlood.StarBloodScanPolicy.CacheOnly;
        internal static IEnumerable<Assembly> Sources(IEnumerable<Assembly> assemblies) => assemblies.Where(a => !a.IsDynamic
            && !LifePlatformAssemblies.Contains(a) && !InfrastructureAssemblies.Contains(a)
            && !NuclearModeBoundary.IsNeutralized(a)).Distinct();

        internal static LifeCallGraphAssembly[] BuildBatch(Assembly[] sources, int offset, Func<bool> stopped, bool overlapsXml)
            => BuildBatch(sources, offset, stopped, overlapsXml, Workers);

        internal static LifeCallGraphAssembly[] BuildBatch(Assembly[] sources, int offset, Func<bool> stopped, bool overlapsXml, int workers)
        {
            int count = Math.Max(1, Math.Min(workers, sources.Length - offset));
            var results = new LifeCallGraphAssembly[count];
            void Build(int index)
            {
                if (stopped()) return;
                var builder = new LifeCallGraphBuilder(sources[offset + index]);
                foreach (object step in builder.Build(stopped))
                    if (overlapsXml) Thread.Sleep(1);
                results[index] = builder.Result;
            }
            Parallel.For(0, results.Length, new ParallelOptions { MaxDegreeOfParallelism = count, TaskScheduler = TaskScheduler.Default }, index =>
            {
                if (overlapsXml) LifeLoadingAnalysis.WithLoadingPriority(() => Build(index));
                else Build(index);
            });
            return results;
        }

        internal static IEnumerable Prepare(PreparationProgress progress, LifeLoadingAnalysis loading)
        {
            progress.Next("Lihuat_PreparationLifeCallGraph");
            var watch = Stopwatch.StartNew();
            Assembly[] sources = Sources(LoadedModManager.RunningModsListForReading.SelectMany(m => m.assemblies.loadedAssemblies)).ToArray();
            LifeCallGraphRepository repository = LifeAnalysisCoordinator.Shared.CallGraph;
            progress.Report(0, sources.Length);
            while (loading?.CallGraphsRunning == true) yield return null;
            using var cancellation = new CancellationTokenSource();
            CancellationToken token = cancellation.Token;
            Func<bool> stopped = () => token.IsCancellationRequested;
            int postWorkers = LibraryMod.UseDualNative ? Math.Clamp(Environment.ProcessorCount / 2, Workers, 8) : Workers;
            long frameBudgetMs = LibraryMod.UseDualNative ? 40 : 12;
            try
            {
                for (int pass = 0; pass < 3; pass++)
                {
                    Assembly[] remaining = sources.Where(assembly => !repository.Analyzed(assembly)).ToArray();
                    if (remaining.Length == 0) break;
                    int completed = sources.Length - remaining.Length;
                    progress.Report(completed, sources.Length);
                    long slice = Stopwatch.GetTimestamp();
                    for (int offset = 0; offset < remaining.Length; offset += postWorkers)
                    {
                        int start = offset;
                        Task<LifeCallGraphAssembly[]> batch = Task.Run(() => BuildBatch(remaining, start, stopped, false, postWorkers));
                        while (!batch.IsCompleted)
                        {
                            if (LibraryMod.UseDualNative)
                            {
                                int waitMs = (int)Math.Max(1, frameBudgetMs - Stopwatch.GetElapsedTime(slice).TotalMilliseconds);
                                if (batch.Wait(waitMs)) break;
                            }
                            yield return null;
                            slice = Stopwatch.GetTimestamp();
                        }
                        foreach (LifeCallGraphAssembly graph in batch.GetAwaiter().GetResult())
                        {
                            if (graph != null && repository.Publish(graph))
                                progress.Report(++completed, sources.Length);
                        }
                        if (Stopwatch.GetElapsedTime(slice).TotalMilliseconds >= frameBudgetMs)
                        {
                            yield return null;
                            slice = Stopwatch.GetTimestamp();
                        }
                    }
                }
            }
            finally { cancellation.Cancel(); }
            Log.Message("[LihuatLib.Analysis] Life call graph ready: assemblies=" + repository.AssemblyCount
                + " methods=" + repository.MethodCount + " edges=" + repository.EdgeCount + " limited=" + repository.LimitedCount
                + " indirect=" + repository.IndirectCount + " earlyMs=" + (loading?.CallGraphMilliseconds ?? 0).ToString("F1")
                + " stageMs=" + watch.Elapsed.TotalMilliseconds.ToString("F1")
                + " methodLimit=" + LifeCallGraphRepository.MethodLimit + " edgeLimit=" + LifeCallGraphRepository.EdgeLimit
                + " budgetLimited=" + repository.BudgetLimitedCount + " scanner=" + LibraryMod.ActiveScanner);
        }
    }
}
