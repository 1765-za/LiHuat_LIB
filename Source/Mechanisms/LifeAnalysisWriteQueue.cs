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
        private sealed class CommitGroup
        {
            internal List<Job> Jobs;
            internal List<LifePreparedCacheWrite> Writes;
            internal bool Succeeded;
            internal Exception Error;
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
        private Task committing;
        private CommitGroup[] committingGroups;
        private int committingJobs;
        internal Task ActiveTask => preparation ?? committing;
        internal Task CommitTask => committing;
        internal int Pending => queued.Count + running.Count + ready.Count + committingJobs;
        internal int Running => (running.Count == 0 ? 0 : 1) + (committing != null ? 1 : 0);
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
            if (committing?.IsCompleted == true)
            {
                Task finished = committing;
                CommitGroup[] groups = committingGroups;
                committingGroups = null;
                committing = null;
                committingJobs = 0;
                finished.GetAwaiter().GetResult();
                CompleteCommitGroups(groups);
            }
            if (ready.Count == 0 && preparation?.IsCompleted == true)
            {
                preparation.GetAwaiter().GetResult();
                ready.AddRange(preparedOrder ?? (IEnumerable<Job>)running);
                preparedOrder = null; running.Clear(); preparation = null;
            }
            if (ready.Count > 0 && committing == null)
            {
                bool batchMode = startup && ready.Count > 1;
                if (batchMode && LibraryMod.UseDualNative && LifeCachePackage.WriteBatch.BeforeFlushForTest == null)
                    StartAsyncCommitReady();
                else
                    CommitReady(batchMode);
            }
            if (startup && canPrepare) Schedule(true);
        }

        private void StartAsyncCommitReady()
        {
            int kept = 0;
            var groups = new List<CommitGroup>();
            List<Job> groupJobs = null;
            List<LifePreparedCacheWrite> groupWrites = null;
            LifeCachePackage groupPackage = null;
            int stagedCount = 0;

            void FlushGroup()
            {
                if (groupJobs == null || groupJobs.Count == 0) return;
                groups.Add(new CommitGroup { Jobs = groupJobs, Writes = groupWrites });
                stagedCount += groupJobs.Count;
                groupJobs = null;
                groupWrites = null;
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
                if (groupPackage != null && groupPackage != done.Prepared.Package) FlushGroup();
                if (groupJobs == null)
                {
                    groupPackage = done.Prepared.Package;
                    groupJobs = new List<Job>();
                    groupWrites = new List<LifePreparedCacheWrite>();
                }
                groupJobs.Add(done);
                groupWrites.Add(done.Prepared);
            }
            FlushGroup();
            if (kept < ready.Count) ready.RemoveRange(kept, ready.Count - kept);
            if (groups.Count == 0) return;

            // Merge multiple groups targeting the same package so parallel workers never contend on the same package lock.
            var byPackage = new Dictionary<LifeCachePackage, CommitGroup>(groups.Count);
            for (int i = 0; i < groups.Count; i++)
            {
                CommitGroup g = groups[i];
                LifeCachePackage pkg = g.Writes[0].Package;
                if (byPackage.TryGetValue(pkg, out CommitGroup existing))
                {
                    existing.Jobs.AddRange(g.Jobs);
                    existing.Writes.AddRange(g.Writes);
                }
                else byPackage.Add(pkg, g);
            }
            CommitGroup[] merged = byPackage.Values.ToArray();
            committingGroups = merged;
            committingJobs = stagedCount;
            committing = Task.Run(() =>
            {
                static void RunGroup(LifeAnalysisDiskCache diskCache, CommitGroup g)
                {
                    try { g.Succeeded = diskCache.TryCommitPackage(g.Writes, out g.Error); }
                    catch (Exception error) { g.Succeeded = false; g.Error = error; }
                }
                if (merged.Length == 1)
                {
                    RunGroup(cache, merged[0]);
                    return;
                }
                int workers = Math.Min(4, merged.Length);
                Parallel.For(0, merged.Length, new ParallelOptions { MaxDegreeOfParallelism = workers, TaskScheduler = TaskScheduler.Default },
                    i => RunGroup(cache, merged[i]));
            });
        }

        private void CompleteCommitGroups(CommitGroup[] groups)
        {
            if (groups == null) return;
            long retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20;
            for (int i = 0; i < groups.Length; i++)
            {
                CommitGroup group = groups[i];
                if (group.Succeeded)
                {
                    for (int g = 0; g < group.Jobs.Count; g++)
                    {
                        group.Jobs[g].Prepared.Dispose();
                        Bytes -= group.Jobs[g].Length;
                    }
                    continue;
                }
                bool retryable = group.Error is IOException io && LifeAnalysisDiskCache.Retryable(io);
                bool reportedFailure = false;
                for (int g = 0; g < group.Jobs.Count; g++)
                {
                    Job job = group.Jobs[g];
                    if (retryable && ++job.Attempts < 4)
                    {
                        Retries++;
                        job.RetryAt = retryAt;
                        ready.Add(job);
                    }
                    else
                    {
                        if (!reportedFailure) { cache.CommitFailed(group.Error); reportedFailure = true; }
                        job.Prepared.Dispose();
                        Bytes -= job.Length;
                    }
                }
            }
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
            if (running.Count > 0 || committing != null || !startup && ready.Count > 0) return false;
            int batchBytes = 0;
            int available = order.Count;
            bool batch = startup && LibraryMod.UseDualNative;
            int maxItems = batch ? 512 : startup ? 16 : 1;
            int maxBytes = batch ? 8 * 1024 * 1024 : 1024 * 1024;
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
            var groupList = new List<KeyValuePair<LifeCachePackage, List<(Job Job, LifeCachePackage.Frame Frame)>>>(groups.Count);
            foreach (var group in groups) groupList.Add(group);
            if (LibraryMod.UseDualNative && groupList.Count > 1)
            {
                var perGroup = new Job[groupList.Count][];
                int workers = Math.Min(4, groupList.Count);
                Parallel.For(0, groupList.Count, new ParallelOptions { MaxDegreeOfParallelism = workers, TaskScheduler = TaskScheduler.Default }, g =>
                {
                    var group = groupList[g];
                    var items = group.Value;
                    var outJobs = new Job[items.Count];
                    try
                    {
                        var frames = new LifeCachePackage.Frame[items.Count];
                        for (int i = 0; i < items.Count; i++) frames[i] = items[i].Frame;
                        LifePreparedCacheWrite[] prepared = group.Key.Prepare(frames);
                        for (int i = 0; i < prepared.Length; i++)
                        {
                            Job job = items[i].Job;
                            job.Prepared = prepared[i];
                            job.Bytes = null;
                            outJobs[i] = job;
                        }
                    }
                    catch (Exception error)
                    {
                        for (int i = 0; i < items.Count; i++)
                        {
                            PreparationFailed(items[i].Job, error);
                            outJobs[i] = items[i].Job;
                        }
                    }
                    perGroup[g] = outJobs;
                });
                for (int g = 0; g < perGroup.Length; g++) ordered.AddRange(perGroup[g]);
            }
            else
            {
                foreach (var group in groupList)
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
