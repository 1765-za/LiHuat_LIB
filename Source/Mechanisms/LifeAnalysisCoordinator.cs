using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LihuatLib.Integrations;
using LihuatLib.StarBlood;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeAnalysisCoordinator
    {
        private static int StartupBatchSize => LibraryMod.UseDualNative ? 32 : 8;

        private sealed class Entry
        {
            internal int Generation;
            internal LifeAnalysisWork Work;
            internal LifeAnalysisResult Result;
            internal bool Counted;
        }
        private sealed class Completion
        {
            internal LifeAnalysisWork Work;
            internal LifeAnalysisArtifact Artifact;
            internal byte[] Encoded;
            internal Exception Error;
            internal MethodInfo[] Validate;
            internal IReadOnlySet<MethodInfo> RegisteredDependencies;
            internal int Cursor;
            internal long ValidationVersion;
            internal bool CacheMiss;
            internal bool Runtime;
            internal int WorkerThread;
            internal double Milliseconds;
        }
        private readonly Dictionary<LifeAnalysisKey, Entry> entries = new Dictionary<LifeAnalysisKey, Entry>();
        private readonly LifeAnalysisDependencyIndex dependencies = new LifeAnalysisDependencyIndex();
        private readonly Queue<LifeAnalysisWork> waiting = new Queue<LifeAnalysisWork>();
        private readonly List<Task<Completion>> running = new List<Task<Completion>>();
        private readonly List<Task<Completion[]>> startupBatches = new();
        private readonly Queue<Completion> completing = new Queue<Completion>();
        private readonly Dictionary<LifeAnalysisKey, MethodInfo[]> unresolved = new Dictionary<LifeAnalysisKey, MethodInfo[]>();
        private readonly Queue<MethodInfo>[] readyByKind = CreateReadyQueues();
        private readonly List<MethodInfo> publishedCounters = new();
        private readonly LifeAnalysisWriteQueue writes;
        private readonly LifeIlReader capture = new LifeIlReader(true);
        private readonly LifeAnalysisSnapshots snapshots = LibraryMod.UseDualNative
            ? new LifeAnalysisSnapshots(8192, 64 * 1024 * 1024)
            : new LifeAnalysisSnapshots();
        private readonly Dictionary<MethodInfo, LifeMethodSnapshot> startupValidated = new();
        private readonly HashSet<MethodInfo> startupValidationUncacheable = new();
        private readonly object startupValidationGate = RuntimeBodyEvents.Gate;
        private long validationVersion;
        private bool startupValidationDisabled;
        private LifeLoadingAnalysis loading;
        private static Queue<MethodInfo>[] CreateReadyQueues()
        {
            var queues = new Queue<MethodInfo>[Enum.GetValues<LifeAnalysisKind>().Length];
            queues[(int)LifeAnalysisKind.Retirement] = new Queue<MethodInfo>();
            queues[(int)LifeAnalysisKind.Regeneration] = new Queue<MethodInfo>();
            return queues;
        }
        internal bool TryDequeueReady(LifeAnalysisKind kind, out MethodInfo method)
        {
            MainThread();
            Queue<MethodInfo> queue = readyByKind[(int)kind];
            if (queue != null && queue.Count > 0)
            {
                method = queue.Dequeue();
                return true;
            }
            method = null;
            return false;
        }
        internal IReadOnlyList<MethodInfo> PublishedCounters => publishedCounters;
        private void NotifyPublished(LifeAnalysisKey key)
        {
            if (key.Root is not MethodInfo root) return;
            readyByKind[(int)key.Kind]?.Enqueue(root);
            if (key.Kind == LifeAnalysisKind.Counter && !LifeAnalysisPreparation.AnalysisFinished)
                publishedCounters.Add(root);
        }
        internal void FinishLoading()
        {
            MainThread();
            loading = null;
            publishedCounters.Clear();
            publishedCounters.TrimExcess();
            Cache.ClearDecodeCaches();
            RegenerationReceiverSource.ClearStartupCache();
            lock (startupValidationGate)
            {
                startupValidated.Clear(); startupValidated.TrimExcess();
                startupValidationUncacheable.Clear(); startupValidationUncacheable.TrimExcess();
                startupValidationDisabled = false;
            }
        }
        private readonly bool cacheOnly = StarBloodScanPolicy.CacheOnly;
        private readonly int ownerThread = Thread.CurrentThread.ManagedThreadId;
        private readonly int workerLimit = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
        private readonly int startupWorkerLimit = Math.Max(2, Math.Min(12, Math.Max(4, Environment.ProcessorCount - 2)));
        internal readonly LifeAnalysisDiskCache Cache;
        internal readonly LifeDamageEntryIndex DamageEntries = new LifeDamageEntryIndex();
        internal readonly LifeCallGraphRepository CallGraph;
        internal static LifeAnalysisCoordinator Shared { get; private set; }
        private int batchedWork;
        private int RunningWorkers => running.Count + startupBatches.Count;
        internal int Pending => waiting.Count + running.Count + batchedWork + completing.Count + writes.Pending;
        internal int Published { get; private set; }
        internal int Analyzed { get; private set; }
        internal int CacheHits { get; private set; }
        internal int CacheOnlySkipped { get; private set; }
        internal int Discarded { get; private set; }
        internal int Failures { get; private set; }
        internal int PeakWorkers { get; private set; }
        internal int PreparedTypes { get; private set; }
        internal int PreparedCounters { get; private set; }
        internal double MaximumPumpMilliseconds { get; private set; }
        internal double MaximumRuntimePumpMilliseconds { get; private set; }
        internal int RuntimeWorkerPasses { get; private set; }
        internal int LastRuntimeWorkerThread { get; private set; }
        internal int RuntimeDemandAnalyses { get; private set; }
        internal double RuntimeWorkerMilliseconds { get; private set; }
        internal double RuntimeDemandMilliseconds { get; private set; }
        internal int WorkerLimit => workerLimit;
        internal int StartupRequestBatchSize => StartupBatchSize * workerLimit;
        internal long ReleasedInputBytes { get; private set; }
        internal int DependencyEdges => dependencies.Edges;
        internal long PendingWriteBytes => writes.Bytes;
        internal long PeakWriteBytes => writes.PeakBytes;
        internal int StaleWrites => writes.Stale;
        internal int SkippedWrites => writes.Skipped;
        internal int WriteRetries => writes.Retries;
        internal int WriteBatches => writes.Batches;
        internal int MaximumWriteBatch => writes.MaximumBatch;
        internal long SnapshotHits => snapshots.Hits;
        internal int SnapshotCount => snapshots.Count;
        internal long SnapshotBytes => snapshots.Bytes;
        internal void ReleaseSnapshots() { MainThread(); if (Pending == 0) { snapshots.Clear(); Cache.ClearDecodeCaches(); } }
        internal bool WaitForWorker(int maxMilliseconds)
        {
            MainThread();
            if (maxMilliseconds <= 0) return false;
            Task writeTask = writes.ActiveTask;
            Task commitTask = writes.CommitTask;
            if (ReferenceEquals(commitTask, writeTask)) commitTask = null;
            int count = running.Count + startupBatches.Count + (writeTask != null ? 1 : 0) + (commitTask != null ? 1 : 0);
            if (count == 0) return false;
            if (count == 1)
            {
                Task single = running.Count == 1 ? running[0] : startupBatches.Count == 1 ? startupBatches[0] : writeTask ?? commitTask;
                return single.Wait(maxMilliseconds);
            }
            var active = new Task[count];
            int idx = 0;
            for (int i = 0; i < running.Count; i++) active[idx++] = running[i];
            for (int i = 0; i < startupBatches.Count; i++) active[idx++] = startupBatches[i];
            if (writeTask != null) active[idx++] = writeTask;
            if (commitTask != null) active[idx] = commitTask;
            return Task.WaitAny(active, maxMilliseconds) >= 0;
        }
        private int lastFrame = -1;
        private int assemblyRevision;
        private long nextProgress;

        private LifeAnalysisCoordinator(string directory, IEnumerable<LifeCacheOwner> owners, LifeLoadingAnalysis loading)
        {
            this.loading = loading;
            CallGraph = loading?.CallGraph ?? new LifeCallGraphRepository();
            Cache = new LifeAnalysisDiskCache(directory, snapshots, owners);
            writes = new LifeAnalysisWriteQueue(Cache, (key, generation) => entries.TryGetValue(key, out Entry entry) && entry.Generation == generation,
                LibraryMod.UseDualNative ? 48 * 1024 * 1024 : 16 * 1024 * 1024);
            PatchIntegrity.WrapperCommitted += DamageEntries.Invalidate;
            if (LibraryMod.UseDualNative)
            {
                PatchIntegrity.WrapperCommitted += InvalidateStartupValidation;
                RuntimeBodyEvents.ExternalBodyMutating += OnExternalBodyMutating;
                RuntimeBodyEvents.BodyWriting += OnBodyWriting;
                RuntimeBodyEvents.BodyWritten += OnBodyWritten;
                LifeMethodRevisions.Changed += InvalidateStartupValidation;
                RuntimeDynamicVerification.AssemblyInvalidated += InvalidateStartupValidationAssembly;
            }
        }
        private bool TryReadStableValidationVersion(out long version)
        {
            if (!LibraryMod.UseDualNative)
            {
                version = 0;
                return true;
            }
            lock (startupValidationGate)
            {
                version = validationVersion;
                return RuntimeBodyEvents.ActiveWrites == 0;
            }
        }
        private void OnExternalBodyMutating(MethodBase method)
        {
            lock (startupValidationGate)
            {
                validationVersion++;
                if (method is MethodInfo info)
                {
                    MethodInfo decl = MethodIdentity.Declaration(info);
                    startupValidated.Remove(decl);
                    startupValidationUncacheable.Add(decl);
                }
                else
                {
                    startupValidationDisabled = true;
                    startupValidated.Clear();
                }
            }
        }
        private void OnBodyWriting(MethodBase method)
        {
            lock (startupValidationGate)
            {
                validationVersion++;
                if (method is MethodInfo info) startupValidated.Remove(MethodIdentity.Declaration(info));
                else startupValidated.Clear();
            }
        }
        private void OnBodyWritten(MethodBase method)
        {
            lock (startupValidationGate)
            {
                validationVersion++;
                if (method is MethodInfo info) startupValidated.Remove(MethodIdentity.Declaration(info));
                else startupValidated.Clear();
            }
        }
        private void InvalidateStartupValidation(MethodBase method)
        {
            lock (startupValidationGate)
            {
                validationVersion++;
                if (method is MethodInfo info) startupValidated.Remove(MethodIdentity.Declaration(info));
                else startupValidated.Clear();
            }
        }
        private void InvalidateStartupValidationAssembly(Assembly assembly)
        {
            lock (startupValidationGate)
            {
                validationVersion++;
                if (assembly == null) { startupValidated.Clear(); return; }
                if (startupValidated.Count == 0) return;
                List<MethodInfo> remove = null;
                foreach (MethodInfo key in startupValidated.Keys)
                    if (key.Module.Assembly == assembly) (remove ??= new List<MethodInfo>()).Add(key);
                if (remove != null)
                    for (int i = 0; i < remove.Count; i++) startupValidated.Remove(remove[i]);
            }
        }
        private static bool CanReuseStartupValidation(bool startup) => startup && LibraryMod.UseDualNative && !LifeAnalysisPreparation.AnalysisFinished
            && RuntimeBodyBoundary.Installed && PatchIntegrity.Installed;
        internal static void Initialize(string directory, IEnumerable<LifeCacheOwner> owners, LifeLoadingAnalysis loading = null)
        {
            if (!LibraryCapabilities.NeedsAnalysis) throw new InvalidOperationException("No library analysis capability is enabled.");
            if (Shared == null) Shared = new LifeAnalysisCoordinator(directory, owners, loading);
        }
        private void MainThread()
        { if (Thread.CurrentThread.ManagedThreadId != ownerThread) throw new InvalidOperationException("Life analysis publication requires its owning thread."); }
        internal LifeAnalysisResult Find(LifeAnalysisKey key) => entries.TryGetValue(key, out Entry entry) ? entry.Result : null;
        internal LifeCallAnalysis[] CallAnalyses(MethodInfo method)
        {
            MainThread();
            return method == null ? Array.Empty<LifeCallAnalysis>()
                : dependencies.Roots(NativeIlGuards.Definition(method)).Select(key => new LifeCallAnalysis(key.Root, key.Kind.ToString())).ToArray();
        }
        private bool UsesCacheOnly(LifeAnalysisKey key) => cacheOnly
            && key.Kind != LifeAnalysisKind.Regeneration && key.Kind != LifeAnalysisKind.Reconstruction;
        internal bool Request(LifeAnalysisKey key)
        {
            MainThread();
            if (entries.TryGetValue(key, out Entry existing))
            {
                if (existing.Result == null && existing.Work == null)
                {
                    existing.Work = NewWork(key, ++existing.Generation);
                    waiting.Enqueue(existing.Work);
                }
                return true;
            }
            var entry = new Entry(); entries.Add(key, entry);
            entry.Work = NewWork(key, 0); waiting.Enqueue(entry.Work);
            return true;
        }
        internal LifeAnalysisResult Resolve(LifeAnalysisKey key)
        {
            MainThread();
            RefreshAssemblies();
            if (!Request(key)) return new LifeAnalysisResult { Limited = 1 };
            Entry entry = entries[key];
            if (entry.Result != null) return entry.Result;
            if (!TryReadStableValidationVersion(out _)) return new LifeAnalysisResult { Limited = 1 };
            bool runtime = LifeAnalysisPreparation.AnalysisFinished;
            long started = runtime ? Stopwatch.GetTimestamp() : 0;
            if (runtime) RuntimeDemandAnalyses++;
            if (entry.Work.Running)
            {
                entry.Generation++;
                entry.Work = NewWork(key, entry.Generation);
            }
            LifeAnalysisWork work = entry.Work;
            try
            {
                while (Current(work))
                {
                    if (!TryReadStableValidationVersion(out long version)) return DeferResolution(entry, key);
                    foreach (MethodInfo method in work.Missing) work.Inputs[method] = Capture(method);
                    work.Missing.Clear();
                    Completion done = Execute(work);
                    if (done.Error != null) { Fail(work, done.Error.ToString()); break; }
                    if (work.Missing.Count > 0) continue;

                    bool inputsMatch = true;
                    foreach (var input in done.Artifact.Inputs)
                    {
                        LifeMethodSnapshot current = CaptureForValidation(input.Key, false, version, out bool stable);
                        if (!stable) return DeferResolution(entry, key);
                        if (!input.Value.Matches(current)) { inputsMatch = false; break; }
                    }
                    if (!inputsMatch)
                    {
                        if (LibraryMod.UseDualNative) return DeferResolution(entry, key);
                        entry.Work = work = NewWork(key, ++entry.Generation);
                        work.CacheChecked = true; Discarded++; continue;
                    }
                    if (!TryPublish(done, version)) return DeferResolution(entry, key);
                    break;
                }
                return entry.Result;
            }
            finally
            {
                if (runtime) RuntimeDemandMilliseconds += Elapsed(started);
            }
        }

        private LifeAnalysisResult DeferResolution(Entry entry, LifeAnalysisKey key)
        {
            entry.Work = NewWork(key, ++entry.Generation);
            waiting.Enqueue(entry.Work);
            return new LifeAnalysisResult { Limited = 1 };
        }
        internal void Invalidate(MethodInfo method)
        {
            MainThread();
            method = MethodIdentity.Declaration(method);
            lock (startupValidationGate) { validationVersion++; startupValidated.Remove(method); }
            snapshots.Invalidate(method);
            LifeExecutionGuard.Invalidate(method);
            foreach (LifeAnalysisKey key in dependencies.Roots(method))
            {
                Entry entry = entries[key];
                if (entry.Result == null && entry.Work != null && !entry.Work.Running
                    && entry.Work.CacheChecked && entry.Work.Inputs.Count == 0
                    && entry.Work.Cached == null && entry.Work.Reads.Count == 0) continue;
                if (entry.Result != null)
                {
                    foreach (MethodInfo installed in entry.Result.Sites.Select(s => s.Method).Concat(entry.Result.Deferred.Select(s => s.Method)).Distinct())
                        if (installed != method) LifeExecutionGuard.Invalidate(installed);
                    if (entry.Counted && key.Kind == LifeAnalysisKind.Type) PreparedTypes--;
                    if (entry.Counted && key.Kind == LifeAnalysisKind.Counter) PreparedCounters--;
                }
                entry.Counted = false;
                entry.Result = null; entry.Generation++;
                if (key.Root is MethodInfo root)
                {
                    if (key.Kind == LifeAnalysisKind.Retirement) LifeRetirementGuard.QueueRefresh(root);
                    else if (key.Kind == LifeAnalysisKind.Regeneration) RegenerationGuard.QueueRefresh(root);
                }
                if (UsesCacheOnly(key))
                {
                    entry.Result = new LifeAnalysisResult { Limited = 1, CacheUnavailable = true };
                    entry.Work = null;
                    dependencies.Replace(key, Array.Empty<MethodInfo>());
                    CacheOnlySkipped++;
                    NotifyPublished(key);
                    continue;
                }
                entry.Work = NewWork(key, entry.Generation);
                entry.Work.CacheChecked = true;
                waiting.Enqueue(entry.Work);
            }
        }
        private bool Current(LifeAnalysisWork work) => entries.TryGetValue(work.Key, out Entry entry)
            && entry.Generation == work.Generation && ReferenceEquals(entry.Work, work);
        private LifeAnalysisWork NewWork(LifeAnalysisKey key, int generation) => new(key, generation, UsesCacheOnly(key), snapshots);
        private LifeMethodSnapshot Capture(MethodInfo method, bool fresh = false, bool startup = false)
        {
            method = MethodIdentity.Declaration(method);
            if (!fresh && CanReuseStartupValidation(startup))
            {
                lock (startupValidationGate)
                    if (!startupValidationDisabled && RuntimeBodyEvents.ActiveWrites == 0 && !startupValidationUncacheable.Contains(method)
                        && startupValidated.TryGetValue(method, out LifeMethodSnapshot validated)) return validated;
            }
            if (!fresh && snapshots.Find(method) is LifeMethodSnapshot shared) return shared;
            try
            {
                byte[] body = LifeMethodRevisions.ReadWithLocals(method, out Type[] locals);
                if (body == null)
                {
                    body = capture.ReadBody(method);
                    locals = body == null ? Type.EmptyTypes : capture.Locals(method);
                }
                return snapshots.Intern(method, body, locals);
            }
            catch (Exception) { return snapshots.Intern(method, null, Type.EmptyTypes); }
        }
        private bool TryCaptureForStartupWorker(MethodInfo method, out LifeMethodSnapshot snapshot)
        {
            method = MethodIdentity.Declaration(method);
            snapshot = snapshots.Find(method);
            if (snapshot != null) return true;
            if (!LifeIlReader.HasMetadataBody(method))
            {
                snapshot = snapshots.Intern(method, null, Type.EmptyTypes);
                return true;
            }
            try
            {
                // NativeRuntime.SourceBody is thread-safe (ConcurrentDictionary + locked Harmony MethodBodyPatching)
                // and matches CaptureForValidation's exact source body for both native and Harmony-patched methods.
                MethodBody body = NativeRuntime.SourceBody(method);
                if (body == null) return false;
                byte[] il = CilRewrite.ReadSource(method, body);
                Type[] locals = LifeLoadingAnalysis.ReadLocals(body);
                snapshot = snapshots.Intern(method, il, locals);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
        private LifeMethodSnapshot CaptureForValidation(MethodInfo method, bool startup, long expectedVersion, out bool versionStable)
        {
            method = MethodIdentity.Declaration(method);
            if (CanReuseStartupValidation(startup))
            {
                bool allowCache;
                lock (startupValidationGate)
                {
                    if (RuntimeBodyEvents.ActiveWrites != 0 || validationVersion != expectedVersion)
                    {
                        versionStable = false;
                        return null;
                    }
                    allowCache = !startupValidationDisabled && !startupValidationUncacheable.Contains(method);
                    if (allowCache && startupValidated.TryGetValue(method, out LifeMethodSnapshot cached))
                    {
                        versionStable = true;
                        return cached;
                    }
                }
                LifeMethodSnapshot fresh = Capture(method, fresh: true);
                lock (startupValidationGate)
                {
                    versionStable = RuntimeBodyEvents.ActiveWrites == 0 && validationVersion == expectedVersion;
                    if (versionStable && allowCache && !startupValidationDisabled && !startupValidationUncacheable.Contains(method))
                        startupValidated[method] = fresh;
                }
                return fresh;
            }
            if (!TryReadStableValidationVersion(out long before) || before != expectedVersion)
            {
                versionStable = false;
                return null;
            }
            LifeMethodSnapshot live = Capture(method, fresh: true);
            versionStable = TryReadStableValidationVersion(out long after) && after == expectedVersion;
            return live;
        }
        internal void Pump(bool startup = false)
        {
            MainThread();
            if (!startup && lastFrame == UnityEngine.Time.frameCount) return;
            lastFrame = UnityEngine.Time.frameCount;
            if (!startup && Pending == 0 && assemblyRevision == LifeMethodRevisions.AssemblyRevision)
            { snapshots.Clear(); return; }
            long started = Stopwatch.GetTimestamp();
            RefreshAssemblies();
            bool nativeStartup = startup && LibraryMod.UseDualNative;
            int activeWorkerLimit = nativeStartup ? startupWorkerLimit : workerLimit;
            writes.Poll(startup, nativeStartup || RunningWorkers < activeWorkerLimit);
            PeakWorkers = Math.Max(PeakWorkers, RunningWorkers + writes.Running);
            for (int i = running.Count - 1; i >= 0; i--)
            {
                if (!running[i].IsCompleted) continue;
                Completion done = running[i].GetAwaiter().GetResult(); running.RemoveAt(i);
                Accept(done);
            }
            for (int i = startupBatches.Count - 1; i >= 0; i--)
            {
                if (!startupBatches[i].IsCompleted) continue;
                Completion[] batch = startupBatches[i].GetAwaiter().GetResult();
                startupBatches.RemoveAt(i);
                batchedWork -= batch.Length;
                foreach (Completion done in batch) Accept(done);
            }
            while (true)
            {
                if (completing.Count > 0)
                {
                    Completion done = completing.Peek();
                    if (!Current(done.Work)) { completing.Dequeue(); Discarded++; continue; }
                    if (!TryReadStableValidationVersion(out long currentVersion)) break;
                    if (done.Cursor == 0) done.ValidationVersion = currentVersion;
                    else if (done.ValidationVersion != currentVersion) { done.Cursor = 0; done.ValidationVersion = currentVersion; }
                    bool valid = true;
                    bool unstable = false;
                    while (done.Cursor < done.Validate.Length)
                    {
                        MethodInfo method = done.Validate[done.Cursor];
                        LifeMethodSnapshot current = CaptureForValidation(method, startup, done.ValidationVersion, out bool stable);
                        if (!stable)
                        {
                            done.Cursor = 0;
                            unstable = true;
                            break;
                        }
                        done.Cursor++;
                        if (!done.Artifact.Inputs[method].Matches(current))
                        {
                            snapshots.Intern(method, current.Body, current.Locals);
                            completing.Dequeue(); Discarded++;
                            Entry entry = entries[done.Work.Key]; entry.Generation++;
                            entry.Work = NewWork(done.Work.Key, entry.Generation);
                            entry.Work.CacheChecked = true;
                            waiting.Enqueue(entry.Work);
                            valid = false;
                            break;
                        }
                        if (!startup && LibraryMod.UseDualNative && Stopwatch.GetTimestamp() - started >= Stopwatch.Frequency / 500) break;
                    }
                    if (!valid) continue;
                    if (unstable) break;
                    if (done.Cursor < done.Validate.Length) break;
                    if (startup && done.Encoded != null && !writes.CanEnqueue(done.Encoded.Length))
                    { writes.Schedule(startup); break; }
                    if (!TryPublish(done, done.ValidationVersion))
                    {
                        done.Cursor = 0;
                        break;
                    }
                    completing.Dequeue();
                    continue;
                }
                if (writes.Pending >= (nativeStartup ? 64 : 8) || writes.Bytes >= (nativeStartup ? 8 * 1024 * 1024 : 8 * 1024 * 1024))
                {
                    if (writes.Schedule(startup) && !nativeStartup) continue;
                    if (startup && writes.Bytes >= (nativeStartup ? 32 * 1024 * 1024 : 8 * 1024 * 1024)) break;
                }
                if (RunningWorkers + (nativeStartup ? 0 : writes.Running) >= activeWorkerLimit) break;
                if (waiting.Count > 0)
                {
                    LifeAnalysisWork work = waiting.Peek();
                    if (!Current(work)) { waiting.Dequeue(); continue; }
                    if (work.CacheChecked && work.Missing.Count > 0)
                    {
                        foreach (MethodInfo method in work.Missing)
                            work.Inputs[method] = Capture(method, false, startup);
                        work.Missing.Clear();
                    }
                    bool runtime = LifeAnalysisPreparation.AnalysisFinished;
                    if (startup && !runtime && !work.CacheChecked && waiting.Count > 1) ScheduleStartupBatch();
                    else
                    {
                        waiting.Dequeue(); work.Running = true;
                        bool workerResolve = nativeStartup && !runtime;
                        running.Add(Task.Run(() => Execute(work, runtime, null, workerResolve)));
                    }
                    PeakWorkers = Math.Max(PeakWorkers, RunningWorkers + writes.Running);
                    continue;
                }
                if (writes.Schedule(startup)) continue;
                break;
            }
            MaximumPumpMilliseconds = Math.Max(MaximumPumpMilliseconds, Elapsed(started));
            if (!startup) ReleaseSnapshots();
            if (LifeAnalysisPreparation.AnalysisFinished) MaximumRuntimePumpMilliseconds = Math.Max(MaximumRuntimePumpMilliseconds, Elapsed(started));
            if (startup && Pending > 0 && Stopwatch.GetTimestamp() >= nextProgress)
            {
                nextProgress = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 15;
                var active = entries.Values.Where(e => e.Work?.Running == true).Select(e => e.Work)
                    .Select(w => w.Key.Root.DeclaringType?.FullName + ":" + w.Key.Root.Name + " at="
                        + w.ActiveAnalysis?.CurrentMethod?.DeclaringType?.FullName + "." + w.ActiveAnalysis?.CurrentMethod?.Name
                        + ":" + w.ActiveAnalysis?.CurrentInstruction + " states=" + w.ActiveAnalysis?.VisitedStates);
                Log.Message("[LihuatLib.StarBlood] Preparing: completed=" + Published + " pending=" + Pending
                    + " workers=" + RunningWorkers + " managedMB=" + GC.GetTotalMemory(false) / (1024 * 1024)
                    + " active=" + string.Join(" | ", active));
            }
        }

        private void Accept(Completion done)
        {
            if (done.Runtime)
            {
                RuntimeWorkerPasses++; RuntimeWorkerMilliseconds += done.Milliseconds;
                LastRuntimeWorkerThread = done.WorkerThread;
            }
            done.Work.Running = false;
            if (!Current(done.Work)) { Discarded++; return; }
            if (done.Error != null) { Fail(done.Work, done.Error.ToString()); return; }
            if (done.CacheMiss || done.Work.Missing.Count > 0) { waiting.Enqueue(done.Work); return; }
            done.Validate = done.Artifact.Inputs.Keys.ToArray();
            done.RegisteredDependencies = dependencies.ReplaceDeclared(done.Work.Key, done.Validate);
            completing.Enqueue(done);
        }

        private void ScheduleStartupBatch()
        {
            var batch = new List<LifeAnalysisWork>(StartupBatchSize);
            while (batch.Count < StartupBatchSize && waiting.TryPeek(out LifeAnalysisWork work) && !work.CacheChecked)
            {
                waiting.Dequeue();
                if (!Current(work)) continue;
                work.Running = true;
                batch.Add(work);
            }
            if (batch.Count == 0) return;
            batchedWork += batch.Count;
            // Keep cache/loading lookup batches non-blocking: cold misses fan out individually across all workers
            // (with multi-hop worker resolution) so one heavy Counter method never stalls 31 other items on one core.
            startupBatches.Add(Task.Run(() =>
            {
                using var reader = new LifeCachePackage.ReadBatch();
                var results = new Completion[batch.Count];
                for (int i = 0; i < results.Length; i++) results[i] = Execute(batch[i], cacheBatch: reader, analyzeOnMiss: false);
                return results;
            }));
        }

        private Completion Execute(LifeAnalysisWork work, bool runtime = false, LifeCachePackage.ReadBatch cacheBatch = null, bool analyzeOnMiss = false)
        {
            long started = Stopwatch.GetTimestamp();
            var done = new Completion { Work = work, Runtime = runtime, WorkerThread = Thread.CurrentThread.ManagedThreadId };
            try
            {
                if (!work.CacheChecked && !UsesCacheOnly(work.Key) && loading != null
                    && loading.TryTake(work.Key, out byte[] prepared, out bool fromCache))
                {
                    done.Artifact = Cache.Decode(work.Key, prepared, fromCache);
                    if (done.Artifact != null)
                    {
                        done.Encoded = fromCache ? null : prepared;
                        work.CacheChecked = true;
                        work.Missing.Clear();
                        done.Milliseconds = Elapsed(started);
                        return done;
                    }
                    if (fromCache) work.CacheChecked = true;
                }
                if (!work.CacheChecked) { work.Cached = Cache.Load(work.Key, cacheBatch); work.CacheChecked = true; }
                if (work.Cached != null) { work.Missing.Clear(); done.Artifact = work.Cached; }
                else if (UsesCacheOnly(work.Key))
                {
                    work.Missing.Clear();
                    done.Artifact = new LifeAnalysisArtifact(new LifeAnalysisResult { Limited = 1, CacheUnavailable = true },
                        new Dictionary<MethodInfo, LifeMethodSnapshot>());
                }
                else if (cacheBatch != null && !analyzeOnMiss) { done.CacheMiss = true; }
                else if (analyzeOnMiss)
                {
                    while (true)
                    {
                        if (work.Missing.Count > 0)
                        {
                            bool deferredToMain = false;
                            foreach (MethodInfo missing in work.Missing)
                            {
                                if (TryCaptureForStartupWorker(missing, out LifeMethodSnapshot snap))
                                    work.Inputs[missing] = snap;
                                else
                                    deferredToMain = true;
                            }
                            if (deferredToMain)
                            {
                                work.Missing.RemoveWhere(m => work.Inputs.ContainsKey(m));
                                done.Artifact = null;
                                done.CacheMiss = true;
                                break;
                            }
                            work.Missing.Clear();
                        }
                        done.Artifact = work.Analyze();
                        if (work.Missing.Count == 0) break;
                    }
                }
                else done.Artifact = work.Analyze();
                if (done.Artifact != null && !UsesCacheOnly(work.Key) && work.Missing.Count == 0 && !done.Artifact.Result.FromCache)
                    done.Encoded = Cache.Encode(work.Key, done.Artifact);
            }
            catch (Exception error) { done.Error = error; }
            done.Milliseconds = Elapsed(started);
            return done;
        }
        private bool TryPublish(Completion done, long version)
        {
            if (!LibraryMod.UseDualNative)
            {
                Publish(done);
                return true;
            }
            // Harmony registrations can start a body write. Take their lock before the validation gate.
            object protocol = HarmonyBodyPublication.ProtocolLock;
            if (!Monitor.TryEnter(protocol)) return false;
            try
            {
                lock (startupValidationGate)
                {
                    if (RuntimeBodyEvents.ActiveWrites != 0 || validationVersion != version || !Current(done.Work)) return false;
                    Publish(done);
                    return true;
                }
            }
            finally { Monitor.Exit(protocol); }
        }

        private void Publish(Completion done)
        {
            LifeAnalysisResult result = done.Artifact.Result;
            if (done.Artifact.Unavailable != null)
            {
                unresolved[done.Work.Key] = done.Artifact.Unavailable.Keys.ToArray();
                foreach (var item in done.Artifact.Unavailable)
                    LifeDiscoveryMetadata.Report(item.Key, item.Value);
            }
            else unresolved.Remove(done.Work.Key);
            if (done.Work.Key.Kind == LifeAnalysisKind.Counter)
                LifeExecutionGuard.Register(result.Sites.Where(s => !s.RequiresBinding));
            if (done.Work.Key.Kind == LifeAnalysisKind.Reconstruction && result.Reconstruction)
                SerializedPawnReconstruction.Install((MethodInfo)done.Work.Key.Root);
            LifeDeferredGuard.Register(result.Deferred);
            Entry entry = entries[done.Work.Key]; entry.Result = result;
            if (done.RegisteredDependencies == null || !dependencies.IsCurrent(done.Work.Key, done.RegisteredDependencies))
                dependencies.Replace(done.Work.Key, done.Artifact.Inputs.Keys);
            foreach (LifeMethodSnapshot input in done.Artifact.Inputs.Values) ReleasedInputBytes += input.Body?.Length ?? 0;
            if (done.Work.Key.Kind == LifeAnalysisKind.Type) PreparedTypes++;
            if (done.Work.Key.Kind == LifeAnalysisKind.Counter) PreparedCounters++;
            if (result.CacheUnavailable) CacheOnlySkipped++;
            else if (!result.FromCache) Analyzed++;
            else { CacheHits++; Cache.Accept(done.Work.Key); }
            Published++;
            entry.Counted = true;
            NotifyPublished(done.Work.Key);
            if (done.Encoded != null) writes.Enqueue(done.Work.Key, done.Work.Generation, done.Encoded);
            entry.Work = null;
            done.Work.Inputs.Clear(); done.Work.Reads.Clear(); done.Work.Cached = null;
            done.Artifact = null; done.Encoded = null;
        }
        private void Fail(LifeAnalysisWork work, string reason)
        {
            Failures++;
            entries[work.Key].Result = new LifeAnalysisResult { Limited = 1 };
            entries[work.Key].Work = null;
            dependencies.Replace(work.Key, work.Inputs.Keys.Concat(work.Roots));
            Published++;
            NotifyPublished(work.Key);
            Log.Warning("[LihuatLib.StarBlood] Analysis incomplete: " + work.Key + " reason=" + reason);
        }
        private static double Elapsed(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        private void RefreshAssemblies()
        {
            if (assemblyRevision == LifeMethodRevisions.AssemblyRevision) return;
            assemblyRevision = LifeMethodRevisions.AssemblyRevision; Cache.RegisterAssemblies(); snapshots.Clear();
            lock (startupValidationGate) { validationVersion++; startupValidated.Clear(); }
            if (unresolved.Count > 0)
            {
                var methods = unresolved.Values.SelectMany(value => value).Distinct().ToArray(); unresolved.Clear();
                foreach (MethodInfo method in methods) Invalidate(method);
            }
            if (LifeAnalysisPreparation.AnalysisFinished && !LibraryPreparation.Aborted
                && LibraryCapabilities.Has(LibraryCapability.Regeneration)) RegenerationGuard.Discover();
        }
    }

    public static class LifeAnalysisDiagnostics
    {
        public static int MetadataUnavailable => LifeDiscoveryMetadata.Unavailable;
        public static int Pending => LifeAnalysisCoordinator.Shared?.Pending ?? 0;
        public static int WorkerLimit => LifeAnalysisCoordinator.Shared?.WorkerLimit ?? 0;
        public static int PeakWorkers => LifeAnalysisCoordinator.Shared?.PeakWorkers ?? 0;
        public static int Analyzed => LifeAnalysisCoordinator.Shared?.Analyzed ?? 0;
        public static int CacheHits => LifeAnalysisCoordinator.Shared?.CacheHits ?? 0;
        public static int CacheOnlySkipped => LifeAnalysisCoordinator.Shared?.CacheOnlySkipped ?? 0;
        public static int CacheMisses => LifeAnalysisCoordinator.Shared?.Cache.Misses ?? 0;
        public static int CacheInvalid => LifeAnalysisCoordinator.Shared?.Cache.Invalid ?? 0;
        public static int CacheWrites => LifeAnalysisCoordinator.Shared?.Cache.Writes ?? 0;
        public static int CacheFailures => LifeAnalysisCoordinator.Shared?.Cache.Failures ?? 0;
        public static int Discarded => LifeAnalysisCoordinator.Shared?.Discarded ?? 0;
        public static double MaximumPumpMilliseconds => LifeAnalysisCoordinator.Shared?.MaximumPumpMilliseconds ?? 0;
        public static double MaximumRuntimePumpMilliseconds => LifeAnalysisCoordinator.Shared?.MaximumRuntimePumpMilliseconds ?? 0;
        public static int RuntimeWorkerPasses => LifeAnalysisCoordinator.Shared?.RuntimeWorkerPasses ?? 0;
        public static int LastRuntimeWorkerThread => LifeAnalysisCoordinator.Shared?.LastRuntimeWorkerThread ?? 0;
        public static int RuntimeDemandAnalyses => LifeAnalysisCoordinator.Shared?.RuntimeDemandAnalyses ?? 0;
        public static double RuntimeWorkerMilliseconds => LifeAnalysisCoordinator.Shared?.RuntimeWorkerMilliseconds ?? 0;
        public static double RuntimeDemandMilliseconds => LifeAnalysisCoordinator.Shared?.RuntimeDemandMilliseconds ?? 0;
        public static long ReleasedInputBytes => LifeAnalysisCoordinator.Shared?.ReleasedInputBytes ?? 0;
        public static int DependencyEdges => LifeAnalysisCoordinator.Shared?.DependencyEdges ?? 0;
        public static long PendingWriteBytes => LifeAnalysisCoordinator.Shared?.PendingWriteBytes ?? 0;
        public static long PeakWriteBytes => LifeAnalysisCoordinator.Shared?.PeakWriteBytes ?? 0;
        public static int StaleWrites => LifeAnalysisCoordinator.Shared?.StaleWrites ?? 0;
        public static int SkippedWrites => LifeAnalysisCoordinator.Shared?.SkippedWrites ?? 0;
        public static string LastCacheFailure => LifeAnalysisCoordinator.Shared?.Cache.LastFailure;
        public static int WriteRetries => LifeAnalysisCoordinator.Shared?.WriteRetries ?? 0;
        public static int WriteBatches => LifeAnalysisCoordinator.Shared?.WriteBatches ?? 0;
        public static int MaximumWriteBatch => LifeAnalysisCoordinator.Shared?.MaximumWriteBatch ?? 0;
        public static long SnapshotHits => LifeAnalysisCoordinator.Shared?.SnapshotHits ?? 0;
        public static int SnapshotCount => LifeAnalysisCoordinator.Shared?.SnapshotCount ?? 0;
        public static long SnapshotBytes => LifeAnalysisCoordinator.Shared?.SnapshotBytes ?? 0;
    }
}
