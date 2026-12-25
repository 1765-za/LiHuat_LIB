using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using LihuatLib.Integrations;

namespace LihuatLib.Mechanisms
{
    public sealed class NativeInstallScope : IDisposable
    {
        private readonly NativeIlGuards.ScopeState owned;
        private readonly NativeIlGuards.ScopeState restore;
        private readonly bool nested;
        private bool committed;
        private bool disposed;
        private bool restored;

        internal NativeInstallScope(NativeIlGuards.ScopeState owned, NativeIlGuards.ScopeState restore, bool nested)
        {
            this.owned = owned;
            this.restore = restore;
            this.nested = nested;
        }

        public void Commit()
        {
            if (disposed) throw new ObjectDisposedException(nameof(NativeInstallScope));
            if (committed) return;
            committed = true;
            if (owned == null) return;
            if (nested)
            {
                if (owned.Aborted)
                    throw new InvalidOperationException("Cannot commit nested install scope after an inner scope aborted.");
                return;
            }
            try
            {
                if (owned.Aborted)
                {
                    NativeIlGuards.AbortInstallScope(owned);
                    throw new InvalidOperationException("Cannot commit install scope because a nested scope was aborted.");
                }
                NativeIlGuards.CommitInstallScope(owned);
            }
            finally
            {
                RestoreIfNeeded();
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (owned == null) return;
            if (nested)
            {
                if (!committed && !owned.IsolateFailures) owned.Aborted = true;
                if (owned.Depth > 0) owned.Depth--;
                if (owned.Depth == 0 && owned.Aborted)
                    NativeIlGuards.AbortInstallScope(owned);
                return;
            }
            try
            {
                if (!committed) NativeIlGuards.AbortInstallScope(owned);
            }
            finally
            {
                RestoreIfNeeded();
            }
        }

        private void RestoreIfNeeded()
        {
            if (restored) return;
            restored = true;
            NativeIlGuards.RestoreScope(owned, restore);
        }
    }

    public static class NativeIlGuards
    {
        internal sealed class Entry
        {
            internal readonly MethodBase Original;
            internal readonly ProtectionMethodEntry Publisher;
            internal readonly IlBoundaryPipeline Pipeline;
            internal readonly List<Delegate> Roots = new List<Delegate>();
            internal DynamicMethod Current;
            internal SharedHarmonyEntry Shared;
            internal Entry(MethodBase original, IlBoundaryPipeline pipeline)
            { Original = original; Publisher = new ProtectionMethodEntry(original); Pipeline = pipeline; }
            internal DynamicMethod Compose()
            {
                DynamicMethod call = Pipeline.Compose();
                return Shared == null ? call : Shared.Bind(call);
            }
            internal void Publish(DynamicMethod method, SharedHarmonyEntry shared = null, HarmonyPublishedBody harmony = null)
            {
                Delegate root = ReferenceEquals(Current, method) ? null : IndependentIl.Compile(method);
                Publisher.Publish(method, shared, harmony);
                if (root != null) Roots.Add(root);
                Current = method;
                ExecutableWriteProtection.Track(RuntimeMethodAddress.Get(Original));
                ExecutableWriteProtection.Track(RuntimeMethodAddress.Get(method));
            }
        }

        internal sealed class PendingEntryState
        {
            internal readonly MethodBase Original;
            internal readonly Entry Entry;
            internal readonly bool IsNew;
            internal readonly bool IsControl;
            internal readonly DynamicMethod ControlReplacement;
            internal readonly MethodInfo PreviousSource;
            internal readonly DynamicMethod PreviousCurrent;
            internal readonly List<string> AddedLayerIds = new List<string>();
            internal bool NeedsRefreshSource;
            internal PendingEntryState(MethodBase original, Entry entry, bool isNew, bool isControl = false, DynamicMethod controlReplacement = null)
            {
                Original = original; Entry = entry; IsNew = isNew; IsControl = isControl; ControlReplacement = controlReplacement;
                PreviousSource = entry.Pipeline?.Source;
                PreviousCurrent = entry.Current;
            }
        }

        internal sealed class ScopeState
        {
            internal int Depth;
            internal readonly bool IsolateFailures;
            internal readonly Action<MethodBase, Exception> ScopeFailureHandler;
            internal bool Committing;
            internal bool Aborted;
            internal readonly List<MethodBase> Order = new List<MethodBase>();
            internal readonly HashSet<MethodBase> Dirty = new HashSet<MethodBase>();
            internal readonly Dictionary<MethodBase, PendingEntryState> Pending = new Dictionary<MethodBase, PendingEntryState>();
            internal readonly Dictionary<MethodBase, List<Action<Exception>>> FailureHandlers = new Dictionary<MethodBase, List<Action<Exception>>>();
            internal readonly List<Action> CommittedHandlers = new List<Action>();
            internal readonly List<(MethodInfo Method, IntPtr Address, long Expected)> DeferredRetains = new List<(MethodInfo, IntPtr, long)>();
            internal ScopeState(bool isolateFailures, Action<MethodBase, Exception> scopeFailureHandler = null)
            { Depth = 1; IsolateFailures = isolateFailures; ScopeFailureHandler = scopeFailureHandler; }
        }

        private sealed class BatchItem
        {
            internal Entry Entry;
            internal PendingEntryState State;
            internal DynamicMethod Composed;
            internal Delegate Root;
            internal NativeRuntime.PendingRegistration Pending;
            internal bool RollbackFailed;
        }

        [ThreadStatic] private static ScopeState activeScope;
        private static Exception rollbackFailure;
        private static readonly HashSet<MethodBase> unconfirmedRollbacks = new HashSet<MethodBase>();
        internal static bool InInstallScope => activeScope != null && activeScope.Depth > 0 && !activeScope.Committing;
        internal static bool CurrentScopeIsolated => InInstallScope && activeScope.IsolateFailures;
        private static bool BatchInstallerSelected => LibraryMod.ActiveInstaller == Configuration.ProtectionInstaller.Native;
        public static bool RollbackCorrupted => rollbackFailure != null;
        public static string RollbackFailure => rollbackFailure?.ToString();
        internal static Exception RollbackException => rollbackFailure;

        private static void RecordRollbackFailure(MethodBase method, Exception error)
        {
            if (error == null) return;
            if (method != null) unconfirmedRollbacks.Add(Key(method));
            rollbackFailure ??= error;
        }

        private static Exception CombineRollbackFailure(Exception cause, List<Exception> rollbackErrors)
        {
            if (rollbackErrors == null || rollbackErrors.Count == 0) return cause;
            var all = new List<Exception>(rollbackErrors.Count + (cause != null ? 1 : 0));
            if (cause != null) all.Add(cause);
            all.AddRange(rollbackErrors);
            return new AggregateException("Native IL install scope rollback failed and left unconfirmed state.", all);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static NativeInstallScope BeginInstallScope(Action<MethodBase, Exception> onFailure = null)
        {
            CodePublicationAuthority.RequireCaller();
            return InstallScope(isolateFailures: onFailure != null, scopeFailureHandler: onFailure);
        }

        internal static NativeInstallScope JoinOrOpenInstallScope()
        {
            LibraryCapabilities.RequirePublicationThread();
            if (!BatchInstallerSelected) return new NativeInstallScope(null, null, false);
            if (RollbackCorrupted) throw new InvalidOperationException("Native installation cannot continue after an unconfirmed rollback.", rollbackFailure);
            ScopeState current = activeScope;
            if (current != null && current.Committing) return new NativeInstallScope(null, null, false);
            if (current != null && current.Depth > 0)
            {
                if (current.Aborted)
                    throw new InvalidOperationException("Cannot open a nested install scope after an inner scope aborted.");
                current.Depth++;
                return new NativeInstallScope(current, null, true);
            }
            return InstallScope();
        }

        internal static void NotifyAmbientFailure(MethodBase original, Exception error)
        {
            ScopeState current = activeScope;
            if (current != null && current.IsolateFailures)
                NotifyScopeFailure(current, original, error);
        }

        internal static NativeInstallScope InstallScope(bool isolateFailures = false, Action<MethodBase, Exception> scopeFailureHandler = null)
        {
            LibraryCapabilities.RequirePublicationThread();
            if (!BatchInstallerSelected) return new NativeInstallScope(null, null, false);
            if (RollbackCorrupted) throw new InvalidOperationException("Native installation cannot continue after an unconfirmed rollback.", rollbackFailure);
            ScopeState current = activeScope;
            if (current != null && current.Committing) return new NativeInstallScope(null, null, false);
            if (current != null && current.Depth > 0)
            {
                if (current.Aborted)
                    throw new InvalidOperationException("Cannot open a nested install scope after an inner scope aborted.");
                if (current.IsolateFailures == isolateFailures && ReferenceEquals(current.ScopeFailureHandler, scopeFailureHandler))
                {
                    current.Depth++;
                    return new NativeInstallScope(current, null, true);
                }
                if (current.Order.Count > 0 || current.DeferredRetains.Count > 0 || current.CommittedHandlers.Count > 0)
                    throw new InvalidOperationException(
                        "Cannot open a nested install scope with a different failure policy while the outer scope has uncommitted entries; commit the outer scope first.");
                var child = new ScopeState(isolateFailures, scopeFailureHandler);
                activeScope = child;
                return new NativeInstallScope(child, current, false);
            }
            var created = new ScopeState(isolateFailures, scopeFailureHandler);
            activeScope = created;
            return new NativeInstallScope(created, null, false);
        }

        internal static void RestoreScope(ScopeState owned, ScopeState restore)
        {
            if (owned != null) owned.Depth = 0;
            if (ReferenceEquals(activeScope, owned)) activeScope = restore;
        }

        internal static void OnDeferredFailure(MethodBase original, Action<Exception> handler)
        {
            if (handler == null || !InInstallScope) return;
            MethodBase key = Key(original);
            if (!activeScope.FailureHandlers.TryGetValue(key, out List<Action<Exception>> list))
                activeScope.FailureHandlers.Add(key, list = new List<Action<Exception>>());
            list.Add(handler);
        }

        internal static void OnScopeCommitted(Action handler)
        {
            if (handler == null) return;
            if (InInstallScope) activeScope.CommittedHandlers.Add(handler);
            else handler();
        }

        internal static void RegisterDeferredRetain(MethodInfo method, IntPtr address, long expected)
        {
            if (method == null || address == IntPtr.Zero) return;
            method = Definition(method);
            if (InInstallScope) activeScope.DeferredRetains.Add((method, address, expected));
            else NativeRuntime.Retain(method, address, expected);
        }

        private static PendingEntryState QueuePending(ScopeState scope, MethodBase original, Entry entry, bool isNew,
            bool isControl = false, DynamicMethod controlReplacement = null)
        {
            if (!scope.Pending.TryGetValue(original, out PendingEntryState state))
            {
                state = new PendingEntryState(original, entry, isNew, isControl, controlReplacement);
                scope.Pending.Add(original, state);
            }
            if (scope.Dirty.Add(original)) scope.Order.Add(original);
            return state;
        }

        private static void RunEntryRollbacks(ScopeState scope, MethodBase original, Exception error)
        {
            if (scope.FailureHandlers.TryGetValue(original, out List<Action<Exception>> handlers))
            {
                scope.FailureHandlers.Remove(original);
                for (int i = handlers.Count - 1; i >= 0; i--)
                {
                    try { handlers[i](error); }
                    catch { }
                }
            }
        }

        private static void NotifyScopeFailure(ScopeState scope, MethodBase original, Exception error)
        {
            if (scope.IsolateFailures && scope.ScopeFailureHandler != null)
                scope.ScopeFailureHandler(original, error);
        }

        private static void RevertPendingPipeline(Entry entry, PendingEntryState state)
        {
            if (entry.Pipeline != null)
            {
                for (int i = state.AddedLayerIds.Count - 1; i >= 0; i--) entry.Pipeline.Remove(state.AddedLayerIds[i]);
                entry.Pipeline.Source = state.PreviousSource;
            }
            state.AddedLayerIds.Clear();
        }

        private static void RollbackExistingEntry(Entry entry, PendingEntryState state, List<Exception> rollbackErrors)
        {
            RevertPendingPipeline(entry, state);
            if (state.PreviousCurrent != null && !ReferenceEquals(entry.Current, state.PreviousCurrent))
            {
                try { entry.Publish(state.PreviousCurrent); }
                catch (Exception error)
                {
                    entry.Publisher.MarkBatchFailed(error);
                    RecordRollbackFailure(entry.Original, error);
                    rollbackErrors?.Add(error);
                }
            }
        }

        internal static void AbortInstallScope(ScopeState scope)
        {
            if (scope == null || scope.Committing) return;
            scope.Committing = true;
            try
            {
                var cause = new OperationCanceledException("Install scope aborted before commit.");
                for (int i = scope.Order.Count - 1; i >= 0; i--)
                {
                    MethodBase original = scope.Order[i];
                    if (scope.Pending.TryGetValue(original, out PendingEntryState state))
                    {
                        if (state.IsNew)
                        {
                            if (entries.TryGetValue(original, out Entry current) && ReferenceEquals(current, state.Entry))
                                entries.Remove(original);
                        }
                        else
                        {
                            RevertPendingPipeline(state.Entry, state);
                        }
                    }
                    RunEntryRollbacks(scope, original, cause);
                }
                if (scope.FailureHandlers.Count > 0)
                {
                    foreach (MethodBase remaining in scope.FailureHandlers.Keys.ToArray())
                        RunEntryRollbacks(scope, remaining, cause);
                }
            }
            finally
            {
                scope.Order.Clear();
                scope.Dirty.Clear();
                scope.Pending.Clear();
                scope.DeferredRetains.Clear();
                scope.FailureHandlers.Clear();
                scope.CommittedHandlers.Clear();
                scope.Committing = false;
            }
        }

        internal static void CommitInstallScope(ScopeState scope)
        {
            if (scope.Order.Count == 0 && scope.DeferredRetains.Count == 0)
            {
                if (scope.CommittedHandlers.Count > 0)
                {
                    var emptyCommitted = scope.CommittedHandlers.ToArray();
                    scope.CommittedHandlers.Clear();
                    for (int i = 0; i < emptyCommitted.Length; i++) emptyCommitted[i]();
                }
                scope.FailureHandlers.Clear();
                return;
            }
            scope.Committing = true;
            var order = scope.Order.ToArray();
            var pendingMap = new Dictionary<MethodBase, PendingEntryState>(scope.Pending);
            var deferredRetains = scope.DeferredRetains.ToArray();
            var committedHandlers = scope.CommittedHandlers.Count > 0 ? scope.CommittedHandlers.ToArray() : Array.Empty<Action>();
            scope.Order.Clear();
            scope.Dirty.Clear();
            scope.Pending.Clear();
            scope.DeferredRetains.Clear();
            scope.CommittedHandlers.Clear();

            var trackedAddresses = new List<IntPtr>(order.Length * 2);
            var brandNew = new List<BatchItem>();
            var existingModified = new List<(Entry Entry, PendingEntryState State)>();
            var harmonyRefreshes = new List<(MethodBase Original, Entry Entry, PendingEntryState State)>();
            var completedHarmonyRefreshes = new List<(MethodBase Original, Entry Entry, PendingEntryState State)>();
            var prepared = new List<BatchItem>();
            var ready = new List<BatchItem>();
            var newlyCommitted = new List<BatchItem>();
            var newlyCommittedByMethod = new Dictionary<MethodBase, int>();
            var previousAddresses = new Dictionary<MethodBase, IntPtr>();
            bool rolledBack = false;

            void RevertBatchItem(BatchItem item, Exception cause, List<Exception> rollbackErrors)
            {
                if (item == null || item.RollbackFailed) return;
                MethodBase original = item.Entry.Original;
                bool hadEntry = entries.TryGetValue(original, out Entry current) && ReferenceEquals(current, item.Entry);
                bool wasRegistered = item.Entry.Publisher.Native.IsRegistered;
                item.Entry.Publisher.Native.ClearBatchRegistered();
                if (hadEntry) entries.Remove(original);
                RunEntryRollbacks(scope, original, cause);
                Exception revertError = null;
                if (item.Pending != null && (item.Pending.TrackedInEntries || item.Pending.BodyReplaced
                    || item.Pending.TrackedInBoundary || item.Pending.AppliedInNative
                    || item.Pending.HarmonyDetached || item.Pending.HarmonyOwner != null))
                {
                    try { NativeRuntime.RevertPending(item.Pending); }
                    catch (Exception error) { revertError = error; }
                }
                bool stillLiveInNative = item.Pending?.AppliedInNative == true
                    || (item.Pending?.Entry != null && NativeRuntime.Status(original).State != NativeIlState.Missing);
                if (revertError == null && stillLiveInNative)
                    revertError = new InvalidOperationException("Native entry remained active after rollback: " + original);
                if (revertError != null)
                {
                    item.RollbackFailed = true;
                    if (stillLiveInNative || item.Pending?.TrackedInEntries == true || item.Pending?.BodyReplaced == true)
                    {
                        if (stillLiveInNative || wasRegistered) item.Entry.Publisher.Native.MarkBatchRegistered();
                        entries[original] = item.Entry;
                    }
                    item.Entry.Publisher.MarkBatchFailed(revertError);
                    RecordRollbackFailure(original, revertError);
                    rollbackErrors.Add(revertError);
                    return;
                }
                item.Entry.Current = item.State.PreviousCurrent;
                item.Entry.Publisher.MarkBatchFailed(cause);
            }

            void RollbackHarmonyRefresh((MethodBase Original, Entry Entry, PendingEntryState State) refresh, Exception cause, List<Exception> rollbackErrors)
            {
                RunEntryRollbacks(scope, refresh.Original, cause);
                RevertPendingPipeline(refresh.Entry, refresh.State);
                try { PatchIntegrity.RefreshExisting(refresh.Original); }
                catch (Exception refreshRollbackError)
                {
                    if (refresh.State.PreviousCurrent != null && !ReferenceEquals(refresh.Entry.Current, refresh.State.PreviousCurrent))
                    {
                        try { refresh.Entry.Publish(refresh.State.PreviousCurrent); }
                        catch (Exception fallbackError)
                        {
                            var combined = new AggregateException("Harmony refresh rollback and previous entry publish failed for " + refresh.Original,
                                refreshRollbackError, fallbackError);
                            refresh.Entry.Publisher.MarkBatchFailed(combined);
                            RecordRollbackFailure(refresh.Original, combined);
                            rollbackErrors.Add(combined);
                        }
                    }
                    else
                    {
                        refresh.Entry.Publisher.MarkBatchFailed(refreshRollbackError);
                        RecordRollbackFailure(refresh.Original, refreshRollbackError);
                        rollbackErrors.Add(refreshRollbackError);
                    }
                }
            }

            Exception RollbackAllNonIsolated(Exception cause)
            {
                if (rolledBack) return cause;
                rolledBack = true;
                var rollbackErrors = new List<Exception>();

                for (int i = completedHarmonyRefreshes.Count - 1; i >= 0; i--)
                {
                    RollbackHarmonyRefresh(completedHarmonyRefreshes[i], cause, rollbackErrors);
                }
                for (int i = harmonyRefreshes.Count - 1; i >= 0; i--)
                {
                    var refresh = harmonyRefreshes[i];
                    RunEntryRollbacks(scope, refresh.Original, cause);
                    RevertPendingPipeline(refresh.Entry, refresh.State);
                }
                for (int i = newlyCommitted.Count - 1; i >= 0; i--)
                {
                    BatchItem item = newlyCommitted[i];
                    if (item == null) continue;
                    newlyCommitted[i] = null;
                    RevertBatchItem(item, cause, rollbackErrors);
                }
                for (int i = prepared.Count - 1; i >= 0; i--)
                {
                    RevertBatchItem(prepared[i], cause, rollbackErrors);
                }
                for (int i = brandNew.Count - 1; i >= 0; i--)
                {
                    BatchItem item = brandNew[i];
                    if (!item.RollbackFailed && entries.TryGetValue(item.Entry.Original, out Entry current) && ReferenceEquals(current, item.Entry))
                        entries.Remove(item.Entry.Original);
                    RunEntryRollbacks(scope, item.Entry.Original, cause);
                }
                for (int i = existingModified.Count - 1; i >= 0; i--)
                {
                    RunEntryRollbacks(scope, existingModified[i].Entry.Original, cause);
                    RollbackExistingEntry(existingModified[i].Entry, existingModified[i].State, rollbackErrors);
                }
                for (int i = order.Length - 1; i >= 0; i--)
                {
                    MethodBase original = order[i];
                    if (pendingMap.TryGetValue(original, out PendingEntryState st))
                    {
                        if (st.IsNew)
                        {
                            if (!unconfirmedRollbacks.Contains(original)
                                && entries.TryGetValue(original, out Entry current) && ReferenceEquals(current, st.Entry))
                                entries.Remove(original);
                        }
                        else
                        {
                            RevertPendingPipeline(st.Entry, st);
                        }
                    }
                    RunEntryRollbacks(scope, original, cause);
                }
                if (scope.FailureHandlers.Count > 0)
                {
                    foreach (MethodBase remaining in scope.FailureHandlers.Keys.ToArray())
                        RunEntryRollbacks(scope, remaining, cause);
                }
                return CombineRollbackFailure(cause, rollbackErrors);
            }

            var compiledExisting = new List<(MethodBase Original, Entry Entry, PendingEntryState State, DynamicMethod Method, Delegate Root)>();

            try
            {
                if (!NativeRuntime.TryInitialize()) throw new InvalidOperationException(NativeRuntime.Failure);

                // Compose and JIT-compile DynamicMethod delegates outside ExecutableWriteProtection.Run and ProtocolLock
                // so any third-party [ModuleInitializer] triggered during compilation cannot inherit write-gateway authority.
                for (int i = 0; i < order.Length; i++)
                {
                    MethodBase original = order[i];
                    if (!pendingMap.TryGetValue(original, out PendingEntryState state)) continue;
                    if (!entries.TryGetValue(original, out Entry entry) || !ReferenceEquals(entry, state.Entry)) continue;

                    if (state.IsControl)
                    {
                        brandNew.Add(new BatchItem { Entry = entry, State = state, Composed = state.ControlReplacement, Root = null });
                        continue;
                    }

                    if (!state.IsNew)
                    {
                        if (state.NeedsRefreshSource && Integrations.HarmonyRegistrations.ReadPatches(original) != null)
                        {
                            harmonyRefreshes.Add((original, entry, state));
                            continue;
                        }
                        try
                        {
                            if (state.NeedsRefreshSource)
                                entry.Pipeline.Source = entry.Shared?.Continuation ?? Dispatching.NativeDispatcher.Source(original);
                            DynamicMethod method = entry.Compose();
                            Delegate root = ReferenceEquals(entry.Current, method) ? null : IndependentIl.Compile(method);
                            compiledExisting.Add((original, entry, state, method, root));
                        }
                        catch (Exception error)
                        {
                            RunEntryRollbacks(scope, original, error);
                            RevertPendingPipeline(entry, state);
                            if (scope.IsolateFailures) { NotifyScopeFailure(scope, original, error); continue; }
                            Exception finalError = RollbackAllNonIsolated(error);
                            if (!ReferenceEquals(finalError, error)) throw finalError;
                            throw;
                        }
                        continue;
                    }

                    try
                    {
                        if (entry.Pipeline.Source == null)
                            entry.Pipeline.Source = entry.Shared?.Continuation ?? Dispatching.NativeDispatcher.Source(original);
                        DynamicMethod method = entry.Compose();
                        Delegate root = IndependentIl.Compile(method);
                        brandNew.Add(new BatchItem { Entry = entry, State = state, Composed = method, Root = root });
                    }
                    catch (Exception error)
                    {
                        entries.Remove(original);
                        RunEntryRollbacks(scope, original, error);
                        entry.Publisher.MarkBatchFailed(error);
                        if (scope.IsolateFailures) { NotifyScopeFailure(scope, original, error); continue; }
                        Exception finalError = RollbackAllNonIsolated(error);
                        if (!ReferenceEquals(finalError, error)) throw finalError;
                        throw;
                    }
                }

                ExecutableWriteProtection.Run(() =>
                {
                    lock (HarmonyBodyPublication.ProtocolLock)
                    {
                        try
                        {
                        for (int i = 0; i < compiledExisting.Count; i++)
                        {
                            var item = compiledExisting[i];
                            try
                            {
                                item.Entry.Publisher.Publish(item.Method);
                                if (item.Root != null) item.Entry.Roots.Add(item.Root);
                                item.Entry.Current = item.Method;
                                trackedAddresses.Add(RuntimeMethodAddress.Get(item.Original));
                                trackedAddresses.Add(RuntimeMethodAddress.Get(item.Method));
                                existingModified.Add((item.Entry, item.State));
                            }
                            catch (Exception error)
                            {
                                RunEntryRollbacks(scope, item.Original, error);
                                var itemRollbackErrors = new List<Exception>();
                                RollbackExistingEntry(item.Entry, item.State, itemRollbackErrors);
                                if (itemRollbackErrors.Count > 0)
                                    throw CombineRollbackFailure(error, itemRollbackErrors);
                                if (scope.IsolateFailures) { NotifyScopeFailure(scope, item.Original, error); continue; }
                                Exception finalError = RollbackAllNonIsolated(error);
                                if (!ReferenceEquals(finalError, error)) throw finalError;
                                throw;
                            }
                        }

                        if (brandNew.Count > 0)
                        {
                            for (int i = 0; i < brandNew.Count; i++)
                            {
                                BatchItem item = brandNew[i];
                                try
                                {
                                    // The scope must withdraw its provisional entry before Harmony rebuilds the old wrapper.
                                    item.Pending = new NativeRuntime.PendingRegistration(item.Entry.Original);
                                    NativeRuntime.PrepareBatchEntry(item.Pending, item.Entry.Publisher.Native.Canonical, item.Composed);
                                    prepared.Add(item);
                                }
                                catch (Exception error)
                                {
                                    var itemRollbackErrors = new List<Exception>();
                                    RevertBatchItem(item, error, itemRollbackErrors);
                                    if (itemRollbackErrors.Count > 0)
                                        throw CombineRollbackFailure(error, itemRollbackErrors);
                                    if (scope.IsolateFailures) { NotifyScopeFailure(scope, item.Entry.Original, error); continue; }
                                    Exception finalError = RollbackAllNonIsolated(error);
                                    if (!ReferenceEquals(finalError, error)) throw finalError;
                                    throw;
                                }
                            }

                            if (prepared.Count > 0)
                            {
                                var pendingRegs = new NativeRuntime.PendingRegistration[prepared.Count];
                                for (int i = 0; i < prepared.Count; i++) pendingRegs[i] = prepared[i].Pending;
                                NativeRuntime.MarkBatchBoundaryTracked(pendingRegs);
                                NativeEntryBackend.Flush(IntPtr.Zero);

                                if (NativeRuntime.TryReplaceBatchBodies(pendingRegs))
                                {
                                    for (int i = 0; i < prepared.Count; i++) ready.Add(prepared[i]);
                                }
                                else
                                {
                                    for (int i = 0; i < prepared.Count; i++)
                                    {
                                        BatchItem item = prepared[i];
                                        try
                                        {
                                            NativeRuntime.ReplaceBatchBody(item.Pending);
                                            ready.Add(item);
                                        }
                                        catch (Exception error)
                                        {
                                            var itemRollbackErrors = new List<Exception>();
                                            RevertBatchItem(item, error, itemRollbackErrors);
                                            if (itemRollbackErrors.Count > 0)
                                                throw CombineRollbackFailure(error, itemRollbackErrors);
                                            if (scope.IsolateFailures) { NotifyScopeFailure(scope, item.Entry.Original, error); continue; }
                                            Exception finalError = RollbackAllNonIsolated(error);
                                            if (!ReferenceEquals(finalError, error)) throw finalError;
                                            throw;
                                        }
                                    }
                                }
                            }

                            if (ready.Count > 0)
                            {
                                var readyRegs = new NativeRuntime.PendingRegistration[ready.Count];
                                for (int i = 0; i < ready.Count; i++) readyRegs[i] = ready[i].Pending;
                                int[] results;
                                try { results = NativeRuntime.CommitBatchRegister(readyRegs); }
                                catch (Exception error)
                                {
                                    if (!scope.IsolateFailures)
                                    {
                                        Exception finalError = RollbackAllNonIsolated(error);
                                        if (!ReferenceEquals(finalError, error)) throw finalError;
                                        throw;
                                    }
                                    var batchRollbackErrors = new List<Exception>();
                                    for (int i = ready.Count - 1; i >= 0; i--)
                                        RevertBatchItem(ready[i], error, batchRollbackErrors);
                                    if (batchRollbackErrors.Count > 0)
                                        throw CombineRollbackFailure(error, batchRollbackErrors);
                                    for (int i = ready.Count - 1; i >= 0; i--)
                                        NotifyScopeFailure(scope, ready[i].Entry.Original, error);
                                    results = null;
                                }

                                if (results != null)
                                {
                                    for (int i = 0; i < ready.Count; i++)
                                    {
                                        BatchItem item = ready[i];
                                        int code = results[i];
                                        Exception itemError = null;
                                        if (code == 1)
                                        {
                                            item.Entry.Publisher.Native.MarkBatchRegistered();
                                            if (!item.Entry.Publisher.Intact)
                                            {
                                                item.Entry.Publisher.Native.ClearBatchRegistered();
                                                itemError = new InvalidOperationException("Native entry publication did not remain intact: " + item.Entry.Original);
                                            }
                                        }
                                        else
                                        {
                                            itemError = new InvalidOperationException(
                                                "Native entry registration rejected its code identity or publication: code=" + code
                                                + " previous=" + item.Pending.Previous.ToString("X")
                                                + " control=" + item.Pending.Control.ToString("X"));
                                        }

                                        if (itemError == null)
                                        {
                                            item.Entry.Publisher.MarkBatchPublished();
                                            if (item.Root != null) item.Entry.Roots.Add(item.Root);
                                            item.Entry.Current = item.Composed;
                                            trackedAddresses.Add(RuntimeMethodAddress.Get(item.Entry.Original));
                                            trackedAddresses.Add(RuntimeMethodAddress.Get(item.Composed));
                                            previousAddresses[item.Entry.Original] = item.Pending.Previous;
                                            newlyCommittedByMethod[item.Entry.Original] = newlyCommitted.Count;
                                            newlyCommitted.Add(item);
                                        }
                                        else
                                        {
                                            if (!scope.IsolateFailures)
                                            {
                                                throw RollbackAllNonIsolated(itemError);
                                            }
                                            var itemRollbackErrors = new List<Exception>();
                                            RevertBatchItem(item, itemError, itemRollbackErrors);
                                            if (itemRollbackErrors.Count > 0)
                                                throw CombineRollbackFailure(itemError, itemRollbackErrors);
                                            NotifyScopeFailure(scope, item.Entry.Original, itemError);
                                        }
                                    }
                                }
                            }
                        }

                        if (trackedAddresses.Count > 0) ExecutableWriteProtection.TrackBatch(trackedAddresses);

                        if (newlyCommitted.Count > 0)
                        {
                            var committedMethods = new List<MethodBase>(newlyCommitted.Count);
                            for (int i = 0; i < newlyCommitted.Count; i++)
                            {
                                BatchItem item = newlyCommitted[i];
                                if (item != null) committedMethods.Add(item.Entry.Original);
                            }
                            if (committedMethods.Count > 0) NativeCounterDefense.TrackVTables(committedMethods);
                        }

                        if (deferredRetains.Length > 0)
                        {
                            var toRetain = new List<(MethodInfo Method, IntPtr Address, long Expected)>();
                            for (int i = 0; i < deferredRetains.Length; i++)
                            {
                                var snap = deferredRetains[i];
                                if (!entries.ContainsKey(snap.Method)) continue;
                                if (previousAddresses.TryGetValue(snap.Method, out IntPtr prev) && prev == snap.Address) continue;
                                toRetain.Add(snap);
                            }
                            if (toRetain.Count > 0)
                            {
                                Exception[] retainErrors = NativeRuntime.RetainBatchChecked(toRetain);
                                for (int i = 0; i < retainErrors.Length; i++)
                                {
                                    Exception retainError = retainErrors[i];
                                    if (retainError == null) continue;
                                    if (!scope.IsolateFailures)
                                    {
                                        throw RollbackAllNonIsolated(retainError);
                                    }
                                    MethodInfo failedMethod = toRetain[i].Method;
                                    if (newlyCommittedByMethod.TryGetValue(failedMethod, out int idx) && newlyCommitted[idx] != null)
                                    {
                                        BatchItem failedItem = newlyCommitted[idx];
                                        newlyCommitted[idx] = null;
                                        var itemRollbackErrors = new List<Exception>();
                                        RevertBatchItem(failedItem, retainError, itemRollbackErrors);
                                        if (itemRollbackErrors.Count > 0)
                                            throw CombineRollbackFailure(retainError, itemRollbackErrors);
                                    }
                                    else
                                    {
                                        RunEntryRollbacks(scope, failedMethod, retainError);
                                    }
                                    NotifyScopeFailure(scope, failedMethod, retainError);
                                }
                            }
                        }

                        for (int i = 0; i < newlyCommitted.Count; i++)
                        {
                            BatchItem item = newlyCommitted[i];
                            if (item == null || item.State.IsControl) continue;
                            try { PatchIntegrity.RefreshExisting(item.Entry.Original); }
                            catch (Exception error)
                            {
                                if (!scope.IsolateFailures)
                                {
                                    Exception finalError = RollbackAllNonIsolated(error);
                                    if (!ReferenceEquals(finalError, error)) throw finalError;
                                    throw;
                                }
                                newlyCommitted[i] = null;
                                var itemRollbackErrors = new List<Exception>();
                                RevertBatchItem(item, error, itemRollbackErrors);
                                if (itemRollbackErrors.Count > 0)
                                    throw CombineRollbackFailure(error, itemRollbackErrors);
                                NotifyScopeFailure(scope, item.Entry.Original, error);
                            }
                        }

                        for (int i = 0; i < harmonyRefreshes.Count; i++)
                        {
                            var refresh = harmonyRefreshes[i];
                            try
                            {
                                PatchIntegrity.RefreshExisting(refresh.Original);
                                completedHarmonyRefreshes.Add(refresh);
                            }
                            catch (Exception error)
                            {
                                if (!scope.IsolateFailures)
                                {
                                    Exception finalError = RollbackAllNonIsolated(error);
                                    if (!ReferenceEquals(finalError, error)) throw finalError;
                                    throw;
                                }
                                var itemRollbackErrors = new List<Exception>();
                                RollbackHarmonyRefresh(refresh, error, itemRollbackErrors);
                                if (itemRollbackErrors.Count > 0)
                                    throw CombineRollbackFailure(error, itemRollbackErrors);
                                NotifyScopeFailure(scope, refresh.Original, error);
                            }
                        }
                        }
                        catch (Exception error)
                        {
                            if (!rolledBack)
                            {
                                Exception finalError = RollbackAllNonIsolated(error);
                                if (!ReferenceEquals(finalError, error)) throw finalError;
                            }
                            throw;
                        }
                    }
                });

                for (int i = 0; i < committedHandlers.Length; i++) committedHandlers[i]();
            }
            catch (Exception error)
            {
                if (!rolledBack)
                {
                    Exception finalError = RollbackAllNonIsolated(error);
                    if (!ReferenceEquals(finalError, error)) throw finalError;
                }
                throw;
            }
            finally
            {
                scope.FailureHandlers.Clear();
                scope.CommittedHandlers.Clear();
                scope.Committing = false;
            }
        }

        private static readonly Dictionary<MethodBase, Entry> entries = new Dictionary<MethodBase, Entry>();
        public const int BodyOrder = 0;
        public const int ScopeOrder = 1000;
        public const int GateOrder = 2000;
        public const int TransformOrder = 3000;
        public const int ResultOrder = 4000;
        public static MethodInfo Definition(MethodInfo method) => method == null ? null : GenericMethodIdentity.Applies(method)
            ? GenericMethodIdentity.Definition(method) : MethodIdentity.Declaration(method);
        private static MethodBase Key(MethodBase method) => method is MethodInfo info ? Definition(info) : method;
        private static string Identity(MethodInfo callback) => callback.Module.Assembly.FullName + ":" + callback.DeclaringType?.FullName + ":" + callback.MetadataToken;
        public static int Count => entries.Count + Dispatching.NativeDispatcher.GenericCount;
        public static int NativeCount => entries.Values.Count(e => e.Publisher.Route == ProtectionRoute.Native) + Dispatching.NativeDispatcher.GenericCount;
        public static int ManagedCount => entries.Values.Count(e => e.Publisher.Route == ProtectionRoute.Managed);
        public static string LastFailure => rollbackFailure != null
            ? rollbackFailure.GetType().Name + ": " + rollbackFailure.Message
            : entries.Values.Select(e => e.Publisher.Failure).FirstOrDefault(s => !string.IsNullOrEmpty(s));
        public static string NativeModule => NativeRuntime.Path;
        public static NativeIlStatus Status(MethodInfo method) => NativeRuntime.Status(method);
        public static bool Contains(MethodBase method) => method != null && (entries.ContainsKey(Key(method)) || Dispatching.NativeDispatcher.GenericControl(method) != null);
        // Harmony can report the outer guard as its replacement while the original stores execute in the inner body.
        public static bool IsCurrentHarmonyBody(MethodInfo original, MethodBase body)
            => original != null && body != null && PatchProvenance.IsReplacementFor(body, original)
                && entries.TryGetValue(Key(original), out Entry entry) && ReferenceEquals(entry.Pipeline?.Source, body);
        public static bool Intact(MethodBase method) => GenericMethodIdentity.Applies(method) ? GenericBodyPublication.Status((MethodInfo)method).Intact
            : method != null && entries.TryGetValue(Key(method), out Entry entry) && entry.Publisher.NativeIntact;
        public static bool Protected(MethodBase method) => GenericMethodIdentity.Applies(method) ? Intact(method)
            : method != null && entries.TryGetValue(Key(method), out Entry entry) && entry.Publisher.Intact;
        public static int HandlerCount(MethodBase method) => method != null && entries.TryGetValue(Key(method), out Entry entry) ? entry.Pipeline?.Count ?? 1 : 0;
        public static ProtectionRoute? RouteFor(MethodBase method) => method != null && entries.TryGetValue(Key(method), out Entry entry)
            ? (ProtectionRoute?)entry.Publisher.Route : null;
        internal static MethodInfo Control(MethodBase method) => Dispatching.NativeDispatcher.GenericControl(method) ?? (method != null && entries.TryGetValue(Key(method), out Entry entry)
            && entry.Pipeline == null ? entry.Current : null);
        internal static MethodInfo CurrentEntry(MethodBase method) => Dispatching.NativeDispatcher.GenericControl(method)
            ?? (method != null && entries.TryGetValue(Key(method), out Entry entry) ? entry.Current : null);

        internal static MethodInfo WrapCopy(MethodInfo replacement, MethodBase original)
        {
            if (replacement == null || original == null || !entries.TryGetValue(Key(original), out Entry entry)) return null;
            if (entry.Pipeline == null) return entry.Current;
            DynamicMethod copy = entry.Pipeline.Compose(replacement);
            entry.Roots.Add(IndependentIl.Compile(copy));
            return copy;
        }

        internal static void InstallControls(MethodInfo[] originals, DynamicMethod[] replacements)
        {
            LibraryCapabilities.Require(LibraryCapability.IlDispatch);
            LibraryCapabilities.RequirePublicationThread();
            if (originals == null || originals.Length == 0) return;
            var filteredOrig = new List<MethodInfo>(originals.Length);
            var filteredRepl = new List<DynamicMethod>(originals.Length);
            for (int i = 0; i < originals.Length; i++)
            {
                if (NuclearModeBoundary.IsNeutralized(originals[i]?.DeclaringType?.Assembly)) continue;
                filteredOrig.Add(originals[i]);
                filteredRepl.Add(replacements[i]);
            }
            if (filteredOrig.Count == 0) return;
            originals = filteredOrig.ToArray();
            replacements = filteredRepl.ToArray();
            var prepared = new Entry[originals.Length];
            for (int i = 0; i < originals.Length; i++)
            {
                if (entries.ContainsKey(originals[i])) throw new InvalidOperationException("Independent entry already installed: " + originals[i]);
                prepared[i] = new Entry(originals[i], null);
                prepared[i].Roots.Add(IndependentIl.Compile(replacements[i]));
            }
            if (!BatchInstallerSelected || activeScope?.Committing == true)
            {
                lock (HarmonyBodyPublication.ProtocolLock)
                {
                    int published = 0;
                    try
                    {
                        for (; published < originals.Length; published++)
                        {
                            prepared[published].Publish(replacements[published]);
                            entries.Add(originals[published], prepared[published]);
                        }
                    }
                    catch
                    {
                        for (int i = published - 1; i >= 0; i--)
                        {
                            entries.Remove(originals[i]);
                            prepared[i].Publisher.Rollback();
                        }
                        throw;
                    }
                }
                return;
            }
            if (InInstallScope)
            {
                for (int i = 0; i < originals.Length; i++)
                {
                    entries.Add(originals[i], prepared[i]);
                    QueuePending(activeScope, originals[i], prepared[i], isNew: true, isControl: true, controlReplacement: replacements[i]);
                }
                return;
            }
            using (var scope = InstallScope(isolateFailures: false))
            {
                for (int i = 0; i < originals.Length; i++)
                {
                    entries.Add(originals[i], prepared[i]);
                    QueuePending(activeScope, originals[i], prepared[i], isNew: true, isControl: true, controlReplacement: replacements[i]);
                }
                scope.Commit();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Guard(MethodInfo original, MethodInfo gate, params int[] arguments)
        {
            CodePublicationAuthority.RequireCaller();
            if (!GeneratedIntegrity.Owns(gate)) throw new ArgumentException("Gate owner is not registered.", nameof(gate));
            int[] inputs = (int[])arguments.Clone();
            RegisterTransform(original, Identity(gate), GateOrder, body => IndependentIl.Guard(original, body, gate, inputs));
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void UseOriginalWhen(MethodInfo original, MethodInfo applies, params int[] arguments)
        {
            CodePublicationAuthority.RequireCaller();
            if (!GeneratedIntegrity.Owns(applies)) throw new ArgumentException("Body policy owner is not registered.", nameof(applies));
            if (NuclearModeBoundary.IsNeutralized(original?.DeclaringType?.Assembly)) return;
            DynamicMethod source = IndependentIl.Clone(original);
            int[] inputs = (int[])arguments.Clone();
            RegisterTransform(original, Identity(applies), BodyOrder,
                body => IlBoundaryEmitter.Conditional(original, body, source, applies, inputs));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Filter(MethodInfo original, MethodInfo filter)
        {
            CodePublicationAuthority.RequireCaller();
            if (!GeneratedIntegrity.Owns(filter)) throw new ArgumentException("Filter owner is not registered.", nameof(filter));
            RegisterTransform(original, Identity(filter), ResultOrder, body => IndependentIl.Filter(original, body, filter));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void RequireNonNullResult(MethodInfo original)
        {
            CodePublicationAuthority.RequireCaller();
            if (original == null || original.ReturnType == typeof(void) || original.ReturnType.IsValueType
                || original.ReturnType.IsByRef || original.ReturnType.IsPointer)
                throw new ArgumentException("A result contract requires a reference return type.", nameof(original));
            if (NuclearModeBoundary.IsNeutralized(original.DeclaringType?.Assembly)) return;
            DynamicMethod metadataBody = IndependentIl.Clone(original);
            RegisterTransform(original, typeof(IlResultContract).FullName, ResultOrder,
                body => IlResultContract.NonNull(original, body, metadataBody));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void FilterArguments(MethodInfo original, MethodInfo filter, params int[] arguments)
        {
            CodePublicationAuthority.RequireCaller();
            if (!GeneratedIntegrity.Owns(filter)) throw new ArgumentException("Filter owner is not registered.", nameof(filter));
            int[] inputs = (int[])arguments.Clone();
            RegisterTransform(original, Identity(filter), ResultOrder, body => IlBoundaryEmitter.Filter(original, body, filter, inputs));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Scoped(MethodInfo original, MethodInfo begin, int[] beforeArguments, MethodInfo end, int[] afterArguments)
        {
            CodePublicationAuthority.RequireCaller();
            if (!GeneratedIntegrity.Owns(begin) || !GeneratedIntegrity.Owns(end)) throw new ArgumentException("Scope owner is not registered.");
            int[] before = (int[])beforeArguments.Clone(), after = (int[])afterArguments.Clone();
            RegisterTransform(original, Identity(begin), ScopeOrder, body => IlBoundaryEmitter.Scope(original, body, begin, before, end, after));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void GuardReturningArgument(MethodInfo original, MethodInfo gate, int deniedArgument, params int[] arguments)
        {
            CodePublicationAuthority.RequireCaller();
            if (!GeneratedIntegrity.Owns(gate)) throw new ArgumentException("Gate owner is not registered.", nameof(gate));
            int[] inputs = (int[])arguments.Clone();
            RegisterTransform(original, Identity(gate), GateOrder, body => IndependentIl.Guard(original, body, gate, inputs, deniedArgument: deniedArgument));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ScopedWhen(MethodInfo original, MethodInfo applies, int[] eligibilityArguments,
            MethodInfo begin, int[] beforeArguments, MethodInfo end, int[] afterArguments)
        {
            CodePublicationAuthority.RequireCaller();
            if (!GeneratedIntegrity.Owns(applies) || !GeneratedIntegrity.Owns(begin) || !GeneratedIntegrity.Owns(end))
                throw new ArgumentException("Scope owner is not registered.");
            int[] eligibility = (int[])eligibilityArguments.Clone();
            int[] before = (int[])beforeArguments.Clone(), after = (int[])afterArguments.Clone();
            RegisterTransform(original, Identity(begin), ScopeOrder, body => IlBoundaryEmitter.Conditional(original, body,
                IlBoundaryEmitter.Scope(original, body, begin, before, end, after), applies, eligibility));
        }

        internal static void GuardTagged(MethodInfo original, MethodInfo gate, int tag, params int[] arguments)
        {
            if (!GeneratedIntegrity.Owns(gate)) throw new ArgumentException("Gate owner is not registered.", nameof(gate));
            int[] inputs = (int[])arguments.Clone();
            RegisterTransform(original, Identity(gate), GateOrder, body => IndependentIl.Guard(original, body, gate, inputs, tag));
        }

        private static void Install(MethodInfo original, Func<MethodInfo, DynamicMethod> decorate)
            => RegisterTransform(original, Identity(decorate.Method), TransformOrder, decorate);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void RegisterTransform(MethodInfo original, string id, int order, Func<MethodInfo, DynamicMethod> decorate)
        {
            CodePublicationAuthority.RequireCaller();
            RegisterLayer(original, id, order, decorate);
        }

        internal static int RetainEntries(IEnumerable<MethodInfo> methods)
        {
            LibraryCapabilities.Require(LibraryCapability.IlDispatch);
            LibraryCapabilities.RequirePublicationThread();
            var snapshots = methods.Select(Definition).Distinct()
                .Where(m => !entries.ContainsKey(m) && !NuclearModeBoundary.IsNeutralized(m?.DeclaringType?.Assembly))
                .Select(m =>
            {
                IntPtr address = CoreClrEntryAddress.Code(m);
                return (Method: m, Address: address, Expected: Marshal.ReadInt64(address));
            }).ToArray();
            if (snapshots.Length == 0) return 0;
            if (!BatchInstallerSelected || activeScope?.Committing == true)
            {
                foreach (var snapshot in snapshots) RetainEntry(snapshot.Method);
                foreach (var snapshot in snapshots) NativeRuntime.Retain(snapshot.Method, snapshot.Address, snapshot.Expected);
                return snapshots.Length;
            }
            if (InInstallScope)
            {
                foreach (var snapshot in snapshots)
                {
                    RetainEntry(snapshot.Method);
                    activeScope.DeferredRetains.Add(snapshot);
                }
                return snapshots.Length;
            }
            using (var scope = InstallScope(isolateFailures: false))
            {
                foreach (var snapshot in snapshots)
                {
                    RetainEntry(snapshot.Method);
                    activeScope.DeferredRetains.Add(snapshot);
                }
                scope.Commit();
            }
            return snapshots.Length;
        }

        private static void RetainEntry(MethodInfo original)
        {
            LibraryCapabilities.Require(LibraryCapability.IlDispatch);
            LibraryCapabilities.RequirePublicationThread();
            original = Definition(original);
            if (entries.ContainsKey(original)) return;
            if (InInstallScope)
            {
                var entry = new Entry(original, new IlBoundaryPipeline(null));
                entries.Add(original, entry);
                QueuePending(activeScope, original, entry, isNew: true);
                return;
            }
            var pipeline = new IlBoundaryPipeline(IndependentIl.Clone(original));
            PublishEntry(new Entry(original, pipeline));
        }

        internal static void RegisterLayer(MethodBase original, string id, int order, Func<MethodInfo, DynamicMethod> decorate, bool consumerLayer = false)
        {
            LibraryCapabilities.Require(LibraryCapability.IlDispatch);
            LibraryCapabilities.RequirePublicationThread();
            bool validCallback = consumerLayer
                ? CodePublicationAuthority.DispatchMetadata(decorate?.Method)
                : CodePublicationAuthority.Callback(decorate?.Method);
            if (decorate == null || !validCallback) throw new ArgumentException("Transform owner is not registered.");
            if (string.IsNullOrEmpty(id)) throw new ArgumentException("A transform needs an explicit identity.", nameof(id));
            original = Key(original);
            if (NuclearModeBoundary.IsNeutralized(original?.DeclaringType?.Assembly)) return;
            if (InInstallScope)
            {
                if (entries.TryGetValue(original, out Entry scopedExisting))
                {
                    if (scopedExisting.Pipeline == null) throw new InvalidOperationException("An exclusive control cannot accept gameplay transforms: " + original);
                    scopedExisting.Pipeline.Add(id, order, decorate, consumerLayer);
                    PendingEntryState state = QueuePending(activeScope, original, scopedExisting, isNew: false);
                    state.AddedLayerIds.Add(id);
                    return;
                }
                var scopedPipeline = new IlBoundaryPipeline(null);
                scopedPipeline.Add(id, order, decorate, consumerLayer);
                var scopedEntry = new Entry(original, scopedPipeline);
                entries.Add(original, scopedEntry);
                QueuePending(activeScope, original, scopedEntry, isNew: true);
                return;
            }
            if (entries.TryGetValue(original, out Entry existing))
            {
                if (existing.Pipeline == null) throw new InvalidOperationException("An exclusive control cannot accept gameplay transforms: " + original);
                DynamicMethod previous = existing.Current;
                existing.Pipeline.Add(id, order, decorate, consumerLayer);
                try { existing.Publish(existing.Compose()); }
                catch
                {
                    existing.Pipeline.Remove(id);
                    existing.Publish(previous);
                    throw;
                }
                return;
            }
            var pipeline = new IlBoundaryPipeline(Dispatching.NativeDispatcher.Source(original));
            pipeline.Add(id, order, decorate, consumerLayer);
            PublishEntry(new Entry(original, pipeline));
        }

        private static void PublishEntry(Entry entry)
        {
            lock (HarmonyBodyPublication.ProtocolLock)
            {
                try
                {
                    entry.Publish(entry.Compose());
                    entries.Add(entry.Original, entry);
                    PatchIntegrity.RefreshExisting(entry.Original);
                }
                catch
                {
                    entries.Remove(entry.Original);
                    entry.Publisher.Rollback();
                    throw;
                }
            }
        }

        internal static void RefreshBody(MethodBase original)
        {
            LibraryCapabilities.RequirePublicationThread();
            original = Key(original);
            if (!entries.TryGetValue(original, out Entry entry) || entry.Pipeline == null)
                throw new InvalidOperationException("No composable native entry: " + original);
            if (InInstallScope)
            {
                PendingEntryState state = QueuePending(activeScope, original, entry, isNew: false);
                state.NeedsRefreshSource = true;
                return;
            }
            if (Integrations.HarmonyRegistrations.ReadPatches(original) != null) { PatchIntegrity.RefreshExisting(original); return; }
            MethodInfo previous = entry.Pipeline.Source;
            entry.Pipeline.Source = entry.Shared?.Continuation ?? Dispatching.NativeDispatcher.Source(original);
            try { entry.Publish(entry.Compose()); }
            catch { entry.Pipeline.Source = previous; throw; }
        }

        internal static bool RemoveTransform(MethodBase original, string id)
        {
            LibraryCapabilities.RequirePublicationThread();
            original = Key(original);
            if (!entries.TryGetValue(original, out Entry entry) || entry.Pipeline == null) return false;
            IlBoundaryPipeline.Layer layer = entry.Pipeline.Find(id);
            if (layer == null) return false;
            DynamicMethod previous = entry.Current;
            entry.Pipeline.Remove(id);
            try { entry.Publish(entry.Compose()); }
            catch
            {
                entry.Pipeline.Add(layer.Id, layer.Order, layer.Build);
                entry.Publish(previous);
                throw;
            }
            return true;
        }

        internal static void ReleaseRetained(MethodInfo original)
        {
            LibraryCapabilities.RequirePublicationThread();
            original = Definition(original);
            if (!entries.TryGetValue(original, out Entry entry)) return;
            if (entry.Pipeline == null || entry.Pipeline.Count != 0)
                throw new InvalidOperationException("Cannot release an entry with active protection layers.");
            lock (HarmonyBodyPublication.ProtocolLock)
            {
                entries.Remove(original);
                try { entry.Publisher.Rollback(); }
                catch
                {
                    if (NativeRuntime.Status(original).State != NativeIlState.Missing) entries.Add(original, entry);
                    throw;
                }
            }
        }

        internal static bool PublishHarmony(MethodBase original, MethodInfo source, object definition, out MethodInfo replacement)
        {
            replacement = source;
            if (Dispatching.NativeDispatcher.GenericControl(original) != null) return true;
            MethodBase key = Key(original);
            if (!entries.TryGetValue(key, out Entry entry)) return false;
            if (activeScope != null && !activeScope.Committing && activeScope.Pending.Remove(key))
            {
                activeScope.Dirty.Remove(key);
                if (entry.Pipeline != null && entry.Pipeline.Source == null)
                    entry.Pipeline.Source = entry.Shared?.Continuation ?? Dispatching.NativeDispatcher.Source(entry.Original);
            }
            if (entry.Pipeline == null) { replacement = entry.Current; return true; }
            if (entry.Original is MethodInfo target && (entry.Shared != null || HarmonyForwarder.ReturnsTo(source, target)))
            {
                // A forwarding handle invokes the public entry. Harmony's supplied body belongs at that entry.
                var harmony = new HarmonyPublishedBody(target, source, definition);
                SharedHarmonyEntry shared = entry.Shared ?? new SharedHarmonyEntry(target);
                DynamicMethod call = entry.Shared != null ? entry.Current : shared.Bind(entry.Pipeline.Compose(shared.Continuation));
                entry.Publish(call, shared, harmony);
                entry.Shared = shared;
                entry.Pipeline.Source = shared.Continuation;
            }
            else
            {
                entry.Publish(entry.Pipeline.Compose(source));
                entry.Pipeline.Source = source;
            }
            replacement = entry.Current;
            return true;
        }
    }
}
