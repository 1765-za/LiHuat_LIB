using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LihuatLib.Core;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeLoadingAnalysis
    {
        private sealed record Prepared(LifeLoadingPayload Payload, bool FromCache);
        private static long MaximumBytes => LibraryMod.UseDualNative ? 96L * 1024 * 1024 : 32L * 1024 * 1024;
        private static int MaximumEntries => LibraryMod.UseDualNative ? 65536 : 32768;
        private readonly Dictionary<LifeAnalysisKey, Prepared> completed = new();
        private readonly string directory;
        private readonly LifeCacheOwner[] owners;
        private readonly Assembly[] assemblies;
        private readonly string policy = InfrastructureAssemblies.PolicyKey;
        private readonly Stopwatch elapsed = new();
        private Task worker;
        private volatile bool stopped;
        private volatile bool capacityReached;
        private volatile bool callGraphsRunning;
        internal bool CallGraphsRunning => callGraphsRunning;
        private double callGraphMilliseconds;
        internal double CallGraphMilliseconds => Volatile.Read(ref callGraphMilliseconds);
        internal LifeCallGraphRepository CallGraph { get; } = new();
        private long bytes, peakBytes;
        private int prepared, reused, failures;
        private double workMilliseconds;
        internal string Summary
        {
            get
            {
                lock (completed) return "prepared=" + prepared + " reused=" + reused + " failures=" + failures
                    + " peakBytes=" + peakBytes + " retainedBytes=" + bytes
                    + " windowMs=" + elapsed.Elapsed.TotalMilliseconds.ToString("F1")
                    + " workMs=" + workMilliseconds.ToString("F1") + " workerFinished=" + (worker?.IsCompleted ?? true)
                    + " policyChanged=" + (policy != InfrastructureAssemblies.PolicyKey);
            }
        }

        internal LifeLoadingAnalysis(string directory, LifeCacheOwner[] owners, Assembly[] assemblies)
        { this.directory = directory; this.owners = owners; this.assemblies = assemblies; }

        internal void Start()
        {
            if (NativePePrescan.Enabled) RuntimeDynamicVerification.AssemblyInvalidated += OnAssemblyInvalidated;
            elapsed.Start();
            callGraphsRunning = true;
            worker = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private void OnAssemblyInvalidated(Assembly assembly)
            => CallGraph.Invalidate(assembly, RuntimeDynamicVerification.AssemblyRevision(assembly));

        internal void Stop()
        {
            lock (completed) { stopped = true; elapsed.Stop(); }
        }

        internal bool TryTake(LifeAnalysisKey key, out byte[] encoded, out bool fromCache)
        {
            encoded = null; fromCache = false;
            Prepared value;
            lock (completed)
            {
                if (policy != InfrastructureAssemblies.PolicyKey) { completed.Clear(); bytes = 0; return false; }
                if (!completed.Remove(key, out value)) return false;
                bytes -= value.Payload.Size + 256; reused++;
            }
            try { encoded = value.Payload.Decode(); fromCache = value.FromCache; return true; }
            catch (IOException) { lock (completed) failures++; return false; }
        }

        internal void Release()
        {
            Stop();
            RuntimeDynamicVerification.AssemblyInvalidated -= OnAssemblyInvalidated;
            lock (completed) { completed.Clear(); completed.TrimExcess(); bytes = 0; }
        }

        private void Run()
        {
            var snapshots = new LifeAnalysisSnapshots(1024, 8 * 1024 * 1024);
            try
            {
                if (NativePePrescan.Enabled) RuntimeDynamicVerification.InstallAssemblyWatcher();
                NativePePrescan.StartForAssemblies(assemblies);
                var graphWatch = Stopwatch.StartNew();
                Assembly[] sources = LifeCallGraphPreparation.Sources(assemblies).ToArray();
                for (int offset = 0; offset < sources.Length && !stopped; offset += LifeCallGraphPreparation.Workers)
                {
                    foreach (LifeCallGraphAssembly graph in LifeCallGraphPreparation.BuildBatch(sources, offset, () => stopped, true))
                    {
                        // Keep the published prefix in assembly order when XML loading requests a stop.
                        if (graph == null) break;
                        CallGraph.Publish(graph);
                    }
                }
                Volatile.Write(ref callGraphMilliseconds, graphWatch.Elapsed.TotalMilliseconds);
                callGraphsRunning = false;
                if (stopped || policy != InfrastructureAssemblies.PolicyKey) return;

                var cache = new LifeAnalysisDiskCache(directory, snapshots, owners);
                int loadingWorkers = LibraryMod.UseDualNative
                    ? Math.Max(LifeCallGraphPreparation.Workers, Math.Min(4, Math.Max(1, Environment.ProcessorCount / 3)))
                    : LifeCallGraphPreparation.Workers;
                var options = new ParallelOptions { MaxDegreeOfParallelism = loadingWorkers, TaskScheduler = TaskScheduler.Default };
                Parallel.ForEach(assemblies.Distinct(), options, (assembly, loop) =>
                {
                    if (ShouldStop() || policy != InfrastructureAssemblies.PolicyKey) loop.Stop();
                    else WithLoadingPriority(() => PrepareAssembly(assembly, cache, snapshots));
                });
            }
            catch (Exception) { lock (completed) failures++; }
            finally { callGraphsRunning = false; snapshots.Clear(); }
        }

        internal static void WithLoadingPriority(Action action)
        {
            Thread thread = Thread.CurrentThread;
            ThreadPriority priority = thread.Priority;
            try { thread.Priority = ThreadPriority.BelowNormal; action(); }
            finally { thread.Priority = priority; }
        }

        private bool ShouldStop() => stopped || capacityReached;

        private void PrepareAssembly(Assembly assembly, LifeAnalysisDiskCache cache, LifeAnalysisSnapshots snapshots)
        {
            using var reader = new LifeCachePackage.ReadBatch();
            long slice = Stopwatch.GetTimestamp();
            foreach (LifeAnalysisKey key in LifeLoadingRoots.Discover(new[] { assembly }, ShouldStop))
            {
                if (ShouldStop() || policy != InfrastructureAssemblies.PolicyKey) break;
                long start = Stopwatch.GetTimestamp();
                try
                {
                    byte[] encoded = cache.ReadPreparedPayload(key, reader);
                    bool fromCache = encoded != null;
                    if (!fromCache)
                    {
                        LifeAnalysisArtifact artifact = Analyze(key, snapshots);
                        if (artifact == null) break;
                        if (!artifact.Persistable) continue;
                        encoded = cache.Encode(key, artifact);
                    }
                    if (encoded == null) { lock (completed) failures++; continue; }
                    var payload = new LifeLoadingPayload(encoded);
                    long size = payload.Size + 256;
                    lock (completed)
                    {
                        workMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        if (ShouldStop()) break;
                        if (bytes + size > MaximumBytes || completed.Count >= MaximumEntries)
                        { capacityReached = true; break; }
                        completed.Add(key, new Prepared(payload, fromCache));
                        bytes += size; peakBytes = Math.Max(peakBytes, bytes); prepared++;
                    }
                }
                catch (Exception) { lock (completed) failures++; }
                if (Stopwatch.GetElapsedTime(slice).TotalMilliseconds >= (LibraryMod.UseDualNative ? 25 : 8))
                { Thread.Sleep(1); slice = Stopwatch.GetTimestamp(); }
            }
        }

        private LifeAnalysisArtifact Analyze(LifeAnalysisKey key, LifeAnalysisSnapshots snapshots)
        {
            var work = new LifeAnalysisWork(key, 0, false, snapshots);
            while (!ShouldStop())
            {
                foreach (MethodInfo method in work.Missing)
                {
                    if (ShouldStop()) return null;
                    // Early reads do not register runtime watchers or install guards.
                    MethodBody body = method.GetMethodBody();
                    work.Inputs[method] = snapshots.Intern(method, body?.GetILAsByteArray(),
                        body?.LocalVariables.Select(local => local.LocalType).ToArray() ?? Type.EmptyTypes);
                }
                work.Missing.Clear();
                LifeAnalysisArtifact artifact = work.Analyze();
                if (work.Missing.Count == 0) return artifact;
            }
            return null;
        }

    }
}
