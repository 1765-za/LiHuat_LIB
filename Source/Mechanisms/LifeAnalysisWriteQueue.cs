using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeAnalysisWriteQueue
    {
        private sealed class Job
        {
            internal LifeAnalysisKey Key;
            internal int Generation, Length;
            internal byte[] Bytes;
            internal LifePreparedCacheWrite Prepared;
            internal long RetryAt;
            internal int Attempts;
            internal IOException PreparationError;
        }
        private readonly LifeAnalysisDiskCache cache;
        private readonly Func<LifeAnalysisKey, int, bool> current;
        private readonly int maximumBytes;
        private readonly Dictionary<LifeAnalysisKey, LinkedListNode<Job>> queued = new Dictionary<LifeAnalysisKey, LinkedListNode<Job>>();
        private readonly LinkedList<Job> order = new LinkedList<Job>();
        private readonly List<Job> running = new List<Job>();
        private readonly List<Job> ready = new List<Job>();
        private Job[] preparedOrder;
        private Task preparation;
        internal Task ActiveTask => preparation;
        internal int Pending => queued.Count + running.Count + ready.Count;
        internal int Running => running.Count == 0 ? 0 : 1;
        internal long Bytes { get; private set; }
        internal long PeakBytes { get; private set; }
        internal int Skipped { get; private set; }
        internal int Stale { get; private set; }
        internal int Retries { get; private set; }
        internal int Batches { get; private set; }
        internal int MaximumBatch { get; private set; }
        internal bool CanEnqueue(int length) => length <= maximumBytes - Bytes;

        internal LifeAnalysisWriteQueue(LifeAnalysisDiskCache cache, Func<LifeAnalysisKey, int, bool> current, int maximumBytes = 16 * 1024 * 1024)
        { this.cache = cache; this.current = current; this.maximumBytes = maximumBytes; }

        internal void Enqueue(LifeAnalysisKey key, int generation, byte[] bytes)
        {
            if (queued.TryGetValue(key, out LinkedListNode<Job> previous))
            {
                Bytes -= previous.Value.Length;
                order.Remove(previous); queued.Remove(key);
            }
            if (bytes.Length > maximumBytes - Bytes)
            {
                Skipped++;
                return;
            }
            queued.Add(key, order.AddLast(new Job { Key = key, Generation = generation, Bytes = bytes, Length = bytes.Length }));
            Bytes += bytes.Length; PeakBytes = Math.Max(PeakBytes, Bytes);
        }
        internal void Poll(bool startup, bool canPrepare)
        {
            if (ready.Count == 0 && preparation?.IsCompleted == true)
            {
                preparation.GetAwaiter().GetResult();
                ready.AddRange(preparedOrder ?? (IEnumerable<Job>)running);
                preparedOrder = null; running.Clear(); preparation = null;
            }
            if (ready.Count == 0) return;
            CommitReady(startup && ready.Count > 1);
            if (startup && canPrepare) Schedule(true);
        }

        private void CommitReady(bool batchMode)
        {
            int kept = 0;
            List<Job> groupJobs = batchMode ? new List<Job>() : null;
            List<LifePreparedCacheWrite> groupWrites = batchMode ? new List<LifePreparedCacheWrite>() : null;
            LifeCachePackage groupPackage = null;

            void FlushGroup()
            {
                if (groupJobs == null || groupJobs.Count == 0) return;
                if (groupJobs.Count == 1)
                {
                    Job single = groupJobs[0];
                    bool finished = cache.Commit(single.Prepared, ++single.Attempts >= 4);
                    if (finished) Bytes -= single.Length;
                    else
                    {
                        Retries++;
                        single.RetryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20;
                        ready[kept++] = single;
                    }
                }
                else if (cache.TryCommitPackage(groupWrites, out Exception error))
                {
                    for (int g = 0; g < groupJobs.Count; g++)
                    {
                        groupJobs[g].Prepared.Dispose();
                        Bytes -= groupJobs[g].Length;
                    }
                }
                else
                {
                    bool retryable = error is IOException io && LifeAnalysisDiskCache.Retryable(io);
                    long retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20;
                    bool reportedFailure = false;
                    for (int g = 0; g < groupJobs.Count; g++)
                    {
                        Job job = groupJobs[g];
                        if (retryable && ++job.Attempts < 4)
                        {
                            Retries++;
                            job.RetryAt = retryAt;
                            ready[kept++] = job;
                        }
                        else
                        {
                            if (!reportedFailure) { cache.CommitFailed(error); reportedFailure = true; }
                            job.Prepared.Dispose();
                            Bytes -= job.Length;
                        }
                    }
                }
                groupJobs.Clear();
                groupWrites.Clear();
                groupPackage = null;
            }

            for (int i = 0; i < ready.Count; i++)
            {
                Job done = ready[i];
                if (done.PreparationError != null)
                {
                    FlushGroup();
                    if (!current(done.Key, done.Generation) || queued.ContainsKey(done.Key)) Stale++;
                    else if (++done.Attempts < 4)
                    {
                        Retries++; done.PreparationError = null;
                        done.RetryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20;
                        queued.Add(done.Key, order.AddLast(done)); continue;
                    }
                    else cache.PreparationFailed(done.Key, done.PreparationError);
                    done.Bytes = null; Bytes -= done.Length; continue;
                }
                if (done.Prepared == null) { Bytes -= done.Length; continue; }
                if (!current(done.Key, done.Generation))
                { Stale++; done.Prepared.Dispose(); Bytes -= done.Length; continue; }
                if (Stopwatch.GetTimestamp() < done.RetryAt) { ready[kept++] = done; continue; }
                if (!batchMode)
                {
                    bool finished = cache.Commit(done.Prepared, ++done.Attempts >= 4);
                    if (finished) Bytes -= done.Length;
                    else
                    {
                        Retries++;
                        done.RetryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20;
                        ready[kept++] = done;
                    }
                    continue;
                }
                if (groupPackage != null && groupPackage != done.Prepared.Package) FlushGroup();
                groupPackage = done.Prepared.Package;
                groupJobs.Add(done);
                groupWrites.Add(done.Prepared);
            }
            FlushGroup();
            if (kept < ready.Count) ready.RemoveRange(kept, ready.Count - kept);
        }
        internal bool Schedule(bool startup)
        {
            if (running.Count > 0 || !startup && ready.Count > 0) return false;
            int batchBytes = 0;
            int available = order.Count;
            bool batch = startup && LibraryMod.UseDualNative;
            int maxItems = batch ? 256 : startup ? 16 : 1;
            int maxBytes = batch ? 4 * 1024 * 1024 : 1024 * 1024;
            while (order.Count > 0 && available-- > 0 && running.Count < maxItems)
            {
                Job job = order.First.Value;
                if (Stopwatch.GetTimestamp() < job.RetryAt)
                {
                    LinkedListNode<Job> deferred = order.First;
                    order.RemoveFirst(); order.AddLast(deferred); continue;
                }
                if (running.Count > 0 && batchBytes + job.Length > maxBytes) break;
                order.RemoveFirst(); queued.Remove(job.Key);
                if (!current(job.Key, job.Generation)) { Bytes -= job.Length; Stale++; continue; }
                running.Add(job); batchBytes += job.Length;
            }
            if (running.Count == 0) return false;
            Job[] jobs = running.ToArray();
            Batches++; MaximumBatch = Math.Max(MaximumBatch, jobs.Length);
            preparation = Task.Run(() => Prepare(jobs));
            return true;
        }
        private void Prepare(Job[] batch)
        {
            var groups = new Dictionary<LifeCachePackage, List<(Job Job, LifeCachePackage.Frame Frame)>>();
            var ordered = new List<Job>(batch.Length);
            var failedEarly = new List<Job>();
            foreach (Job job in batch)
            {
                try
                {
                    var frame = new LifeCachePackage.Frame(job.Key.ToString(), job.Bytes);
                    LifeCachePackage package = cache.Package(job.Key);
                    if (!groups.TryGetValue(package, out var group)) groups.Add(package, group = new());
                    group.Add((job, frame));
                }
                catch (Exception error) { PreparationFailed(job, error); failedEarly.Add(job); }
            }
            foreach (var group in groups)
            {
                try
                {
                    LifePreparedCacheWrite[] prepared = group.Key.Prepare(group.Value.Select(item => item.Frame).ToArray());
                    for (int i = 0; i < prepared.Length; i++)
                    {
                        Job job = group.Value[i].Job;
                        job.Prepared = prepared[i];
                        job.Bytes = null;
                        ordered.Add(job);
                    }
                }
                catch (Exception error)
                {
                    foreach (var item in group.Value)
                    {
                        PreparationFailed(item.Job, error);
                        ordered.Add(item.Job);
                    }
                }
            }
            if (failedEarly.Count > 0) ordered.AddRange(failedEarly);
            preparedOrder = ordered.ToArray();
        }
        private void PreparationFailed(Job job, Exception error)
        {
            if (error is IOException io && LifeAnalysisDiskCache.Retryable(io)) job.PreparationError = io;
            else
            {
                cache.PreparationFailed(job.Key, error);
                job.Bytes = null;
            }
        }
    }
}
