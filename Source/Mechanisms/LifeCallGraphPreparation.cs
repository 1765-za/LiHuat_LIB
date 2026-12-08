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
            && !LifePlatformAssemblies.Contains(a) && !InfrastructureAssemblies.Contains(a)).Distinct();

        internal static LifeCallGraphAssembly[] BuildBatch(Assembly[] sources, int offset, Func<bool> stopped, bool overlapsXml)
        {
            var results = new LifeCallGraphAssembly[Math.Min(Workers, sources.Length - offset)];
            void Build(int index)
            {
                if (stopped()) return;
                var builder = new LifeCallGraphBuilder(sources[offset + index]);
                foreach (object step in builder.Build(stopped))
                    if (overlapsXml) Thread.Sleep(1);
                results[index] = builder.Result;
            }
            Parallel.For(0, results.Length, new ParallelOptions { MaxDegreeOfParallelism = Workers, TaskScheduler = TaskScheduler.Default }, index =>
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
            try
            {
                for (int pass = 0; pass < 3; pass++)
                {
                    Assembly[] remaining = sources.Where(assembly => !repository.Analyzed(assembly)).ToArray();
                    if (remaining.Length == 0) break;
                    int completed = sources.Length - remaining.Length;
                    progress.Report(completed, sources.Length);
                    for (int offset = 0; offset < remaining.Length; offset += Workers)
                    {
                        int start = offset;
                        Task<LifeCallGraphAssembly[]> batch = Task.Run(() => BuildBatch(remaining, start, stopped, false));
                        while (!batch.IsCompleted) yield return null;
                        foreach (LifeCallGraphAssembly graph in batch.GetAwaiter().GetResult())
                        {
                            if (graph != null && repository.Publish(graph))
                                progress.Report(++completed, sources.Length);
                            yield return null;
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
