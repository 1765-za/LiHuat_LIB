using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;

namespace LihuatLib.Mechanisms
{
    public enum NativeIlState { Missing, Pending, Applied, SourceMismatch, WriteFailed, EntryFailed, JitFailed }

    public readonly struct NativeIlStatus
    {
        public NativeIlState State { get; }
        public uint Publications { get; }
        public uint CodeSites { get; }
        public bool Intact { get; }
        internal NativeIlStatus(NativeRuntime.Snapshot value)
        {
            State = (NativeIlState)value.State;
            Publications = value.Publications; CodeSites = value.Sites; Intact = value.Intact != 0;
        }
    }

    internal static class NativeRuntime
    {
        internal struct Snapshot { internal uint State, Publications, Sites, Intact; }
        internal sealed class Entry
        {
            internal RuntimeDelegateBody Target;
            internal MethodBody Source;
            internal byte[] Body;
            internal bool Applied;
            internal MethodBase HarmonyOwner;
        }
        internal sealed class PendingRegistration
        {
            internal readonly MethodBase Method;
            internal Entry Entry;
            internal MethodBase HarmonyOwner;
            internal IntPtr Key;
            internal IntPtr Precode;
            internal IntPtr Previous;
            internal long Expected;
            internal IntPtr Control;
            internal bool TrackedInEntries;
            internal bool TrackedInBoundary;
            internal bool HarmonyDetached;
            internal bool BodyReplaced;
            internal bool AppliedInNative;

            internal PendingRegistration(MethodBase method) => Method = MethodIdentity.Declaration(method);
        }
        private static readonly ConcurrentDictionary<MethodBase, Entry> entries = new ConcurrentDictionary<MethodBase, Entry>();
        [ThreadStatic] private static HashSet<MethodBase> restoringHarmony;
        private static volatile bool initialized;
        private static ModuleBuilder publications;
        private static int replaceBatchCalls, replaceBatchItems, replaceBatchFallbacks;
        private static string replaceBatchLastError;
        internal static string FormatReplaceBatchStats() =>
            "repBatch=" + System.Threading.Volatile.Read(ref replaceBatchCalls)
            + "(" + System.Threading.Volatile.Read(ref replaceBatchItems) + ")"
            + " repFallback=" + System.Threading.Volatile.Read(ref replaceBatchFallbacks)
            + (string.IsNullOrEmpty(replaceBatchLastError) ? "" : " err=" + replaceBatchLastError);
        internal static string Path => NativeEntryBackend.Path;
        internal static string Failure { get; private set; }
        internal static bool Available => initialized;
        internal static bool OwnsPublication(Module module) => RuntimePublicationModules.Owns(module, publications);
        internal static ModuleBuilder PublicationModule(MethodBase method)
        {
            if (!Available && !TryInitialize()) throw new InvalidOperationException(Failure);
            return RuntimePublicationModules.For(method, publications);
        }

        internal static bool TryInitialize()
        {
            LibraryCapabilities.Require(LibraryCapability.RuntimeIl);
            if (initialized) return true;
            if (Failure != null) return false;
            LibraryCapabilities.RequirePublicationThread();
            try
            {
                if (!RuntimeMethodBodies.Supported) throw new PlatformNotSupportedException("Waylith method body updates are unavailable.");
                NativeEntryBackend.Initialize();
                publications = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("LihuatPublications"), AssemblyBuilderAccess.Run).DefineDynamicModule("Entries");
                initialized = true; Failure = null;
                return true;
            }
            catch (Exception error) { Failure = error.ToString(); return false; }
        }
        internal static void Validate(MethodBase method)
        {
            if (method == null) throw new ArgumentNullException(nameof(method));
            if (method.ContainsGenericParameters || method.IsGenericMethod || method.DeclaringType?.IsGenericType == true
                || method.Module.Assembly.IsDynamic || method.IsAbstract
                || (method.GetMethodImplementationFlags() & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL)
                throw new NotSupportedException("Method body updates require a non-generic metadata method: " + method);
        }
        private static MethodBase DetachForRegistration(MethodBase method)
        {
            if (entries.ContainsKey(method)) throw new InvalidOperationException("Method body already registered: " + method);
            if (restoringHarmony?.Contains(method) == true)
                throw new InvalidOperationException("Cannot register a method during its Harmony rollback: " + method);
            return Integrations.HarmonyPatchOwnership.DetachProvider(method);
        }

        private static void RestoreHarmony(MethodBase method, MethodBase provider)
        {
            // Rebuild calls back synchronously. Unrelated methods may roll back on the same thread.
            var active = restoringHarmony ??= new HashSet<MethodBase>();
            if (!active.Add(method)) throw new InvalidOperationException("Recursive Harmony rollback: " + method);
            try { Integrations.HarmonyPatchOwnership.Restore(method, provider); }
            finally { active.Remove(method); }
        }

        internal static void Register(MethodBase method, byte[] expected, byte[] replacement, MethodInfo destination)
        {
            method = MethodIdentity.Declaration(method);
            if (!Available && !TryInitialize()) throw new InvalidOperationException(Failure);
            Validate(method);
            lock (Integrations.HarmonyBodyPublication.ProtocolLock)
            {
                MethodBase provider = DetachForRegistration(method);
                bool attemptedPublish = false;
                try
                {
                    if (!expected.SequenceEqual(RuntimeMethodBodies.Read(method)))
                        throw new InvalidOperationException("Method identity or metadata body changed: " + method);
                    var entry = new Entry { Source = method.GetMethodBody(), HarmonyOwner = provider };
                    if (destination != null) entry.Target = new RuntimeDelegateBody(method, RuntimePublicationModules.For(method, publications));
                    else entry.Body = MethodBodyBlob.Create(replacement, entry.Source.MaxStackSize, entry.Source, method);
                    entries[method] = entry;
                    RuntimeBodyBoundary.Track(method);
                    if (destination == null) { attemptedPublish = true; Publish(method, null); }
                }
                catch (Exception failure)
                {
                    try
                    {
                        if (entries.TryRemove(method, out _)) RuntimeBodyBoundary.Release(method);
                        if (provider != null || attemptedPublish) RestoreHarmony(method, provider);
                    }
                    catch (Exception rollback) { throw new AggregateException("Native method registration and rollback failed.", failure, rollback); }
                    throw;
                }
            }
        }
        internal static void Publish(MethodBase method, MethodInfo destination)
        {
            method = MethodIdentity.Declaration(method);
            Entry entry = entries[method];
            entry.Target?.Publish(destination);
            Apply(method, entry);
        }
        internal static void PublishShared(MethodBase method, MethodInfo destination, SharedHarmonyEntry shared,
            Integrations.HarmonyPublishedBody harmony)
        {
            method = MethodIdentity.Declaration(method);
            Entry entry = entries[method];
            RuntimeDelegateBody previousTarget = entry.Target;
            byte[] previousBody = entry.Body;
            RuntimeDelegateBody target = previousTarget;
            if (previousBody == null)
            {
                target = new RuntimeDelegateBody(method, RuntimePublicationModules.For(method, publications));
                target.Publish(destination);
            }
            byte[] combined = SharedHarmonyMethodBody.Compose(method, shared, harmony.Body, target.Body);
            if (previousBody != null && combined.AsSpan().SequenceEqual(previousBody)) { harmony.Commit(); return; }
            entry.Target = target;
            entry.Body = combined;
            try { Apply(method, entry, true); harmony.Commit(); }
            catch (Exception failure)
            {
                entry.Target = previousTarget;
                entry.Body = previousBody;
                try { Apply(method, entry, true); }
                catch (Exception rollback) { throw new AggregateException("Shared method publication and rollback failed.", failure, rollback); }
                throw;
            }
        }
        internal static MethodBody SourceBody(MethodBase method)
        {
            using var _ = ScannerSuppressionRegistry.EnterInternalRead();
            return CapturedSourceBody(method) ?? Integrations.HarmonyBodyPublication.ReadSource(MethodIdentity.Declaration(method));
        }

        internal static MethodBody CapturedSourceBody(MethodBase method)
        {
            method = MethodIdentity.Declaration(method);
            return (GenericMethodIdentity.Applies(method) ? GenericBodyPublication.Source((MethodInfo)method) : null)
                ?? (entries.TryGetValue(method, out Entry entry) && entry.Target != null ? entry.Source : null);
        }
        internal static void Retain(MethodInfo method, IntPtr address, long expected)
        {
            method = MethodIdentity.Declaration(method);
            LibraryCapabilities.RequirePublicationThread();
            if (!entries.TryGetValue(method, out Entry entry) || !entry.Applied) throw new InvalidOperationException("Method entry has not been published.");
            ExecutableWriteProtection.Run(() =>
            {
                _ = CoreClrEntryAddress.Code(method);
                NativeEntryBackend.Flush(method.MethodHandle.Value);
                try { NativeEntryBackend.Retain(method.MethodHandle.Value, address, expected); }
                catch (InvalidOperationException error) { throw new InvalidOperationException("Snapshot retention failed for " + method, error); }
            });
        }
        internal static void RetainBatch(IReadOnlyList<(MethodInfo Method, IntPtr Address, long Expected)> snapshots)
        {
            Exception[] errors = RetainBatchChecked(snapshots);
            for (int i = 0; i < errors.Length; i++)
                if (errors[i] != null) throw errors[i];
        }
        internal static Exception[] RetainBatchChecked(IReadOnlyList<(MethodInfo Method, IntPtr Address, long Expected)> snapshots)
        {
            if (snapshots == null || snapshots.Count == 0) return Array.Empty<Exception>();
            LibraryCapabilities.RequirePublicationThread();
            var methods = new MethodInfo[snapshots.Count];
            var errors = new Exception[snapshots.Count];
            var activeIndices = new List<int>(snapshots.Count);
            for (int i = 0; i < snapshots.Count; i++)
            {
                MethodInfo method = MethodIdentity.Declaration(snapshots[i].Method);
                methods[i] = method;
                if (!entries.TryGetValue(method, out Entry entry) || !entry.Applied)
                {
                    errors[i] = new InvalidOperationException("Method entry has not been published: " + method);
                    continue;
                }
                activeIndices.Add(i);
            }
            if (activeIndices.Count == 0) return errors;
            var batchItems = new NativeEntryBackend.BatchRetainItem[activeIndices.Count];
            for (int k = 0; k < activeIndices.Count; k++)
            {
                int i = activeIndices[k];
                batchItems[k] = new NativeEntryBackend.BatchRetainItem
                {
                    Key = methods[i].MethodHandle.Value,
                    Address = snapshots[i].Address,
                    Expected = snapshots[i].Expected
                };
            }
            ExecutableWriteProtection.Run(() =>
            {
                for (int k = 0; k < activeIndices.Count; k++) _ = CoreClrEntryAddress.Code(methods[activeIndices[k]]);
                NativeEntryBackend.Flush(IntPtr.Zero);
                NativeEntryBackend.RetainBatch(batchItems, batchItems.Length);
                for (int k = 0; k < activeIndices.Count; k++)
                {
                    if (batchItems[k].Result == 1) continue;
                    int i = activeIndices[k];
                    NativeEntryBackend.Snapshot snapshot = NativeEntryBackend.Status(batchItems[k].Key);
                    errors[i] = new InvalidOperationException("Snapshot retention failed for " + methods[i]
                        + ": result=" + batchItems[k].Result + " state=" + snapshot.State
                        + " sites=" + snapshot.Sites + " publications=" + snapshot.Publications
                        + " address=" + batchItems[k].Address.ToString("X") + " expected=" + batchItems[k].Expected.ToString("X16"));
                }
            });
            return errors;
        }
        internal static void PrepareBatchEntry(PendingRegistration pending, byte[] expected, MethodInfo destination)
        {
            MethodBase method = pending.Method;
            if (!Available && !TryInitialize()) throw new InvalidOperationException(Failure);
            Validate(method);
            pending.Key = method.MethodHandle.Value;
            pending.HarmonyOwner = DetachForRegistration(method);
            pending.HarmonyDetached = pending.HarmonyOwner != null;
            if (!expected.SequenceEqual(RuntimeMethodBodies.Read(method)))
                throw new InvalidOperationException("Method identity or metadata body changed: " + method);
            using var internalRead = ScannerSuppressionRegistry.EnterInternalRead();
            var entry = new Entry
            {
                Source = method.GetMethodBody(),
                HarmonyOwner = pending.HarmonyOwner,
                Target = new RuntimeDelegateBody(method, RuntimePublicationModules.For(method, publications))
            };
            entry.Target.Publish(destination);
            entries[method] = entry;
            pending.Entry = entry;
            pending.TrackedInEntries = true;
        }
        internal static void MarkBatchBoundaryTracked(IReadOnlyList<PendingRegistration> items)
        {
            if (items == null || items.Count == 0) return;
            var methods = new MethodBase[items.Count];
            for (int i = 0; i < items.Count; i++) methods[i] = items[i].Method;
            RuntimeBodyBoundary.TrackBatch(methods);
            for (int i = 0; i < items.Count; i++) items[i].TrackedInBoundary = true;
        }
        internal static bool TryReplaceBatchBodies(IReadOnlyList<PendingRegistration> items)
        {
            if (items == null || items.Count <= 1 || !RuntimeMethodBodies.BatchReplaceSupported) return false;
            int count = items.Count;
            var methods = new MethodBase[count];
            var bodies = new byte[count][];
            for (int i = 0; i < count; i++)
            {
                methods[i] = items[i].Method;
                bodies[i] = items[i].Entry.Body ?? items[i].Entry.Target.Body;
            }
            try
            {
                Integrations.HarmonyPatchOwnership.ReplaceBatch(methods, bodies, out IntPtr[] previous, out long[] expected);
                for (int i = 0; i < count; i++)
                {
                    PendingRegistration p = items[i];
                    p.BodyReplaced = true;
                    p.HarmonyDetached = true;
                    p.Previous = previous[i];
                    p.Expected = expected[i];
                }
                for (int i = 0; i < count; i++)
                {
                    PendingRegistration p = items[i];
                    using var publication = new ClrCompilationScope(p.Method);
                    p.Control = CoreClrEntryAddress.CompileControl(p.Method);
                    p.Precode = CoreClrEntryAddress.Precode(p.Method);
                }
                System.Threading.Interlocked.Increment(ref replaceBatchCalls);
                System.Threading.Interlocked.Add(ref replaceBatchItems, count);
                return true;
            }
            catch (Exception error)
            {
                System.Threading.Interlocked.Increment(ref replaceBatchFallbacks);
                replaceBatchLastError = error.GetType().Name + ":" + error.Message;
                for (int i = 0; i < count; i++)
                {
                    if (items[i].BodyReplaced)
                    {
                        try
                        {
                            RuntimeMethodBodies.Revert(items[i].Method);
                            items[i].BodyReplaced = false;
                        }
                        catch (Exception revertError)
                        {
                            throw new AggregateException("Batch method body handoff and revert failed for " + items[i].Method, error, revertError);
                        }
                    }
                }
                return false;
            }
        }
        internal static void ReplaceBatchBody(PendingRegistration pending)
        {
            using var publication = new ClrCompilationScope(pending.Method);
            Integrations.HarmonyPatchOwnership.Replace(pending.Method, pending.Entry.Body ?? pending.Entry.Target.Body,
                out IntPtr previous, out long expected);
            pending.BodyReplaced = true;
            pending.HarmonyDetached = true;
            pending.Previous = previous;
            pending.Expected = expected;
            pending.Control = CoreClrEntryAddress.CompileControl(pending.Method);
            pending.Precode = CoreClrEntryAddress.Precode(pending.Method);
        }
        internal static int[] CommitBatchRegister(IReadOnlyList<PendingRegistration> items)
        {
            if (items == null || items.Count == 0) return Array.Empty<int>();
            var nativeItems = new NativeEntryBackend.BatchRegisterItem[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                PendingRegistration p = items[i];
                nativeItems[i] = new NativeEntryBackend.BatchRegisterItem
                {
                    Key = p.Key,
                    Precode = p.Precode,
                    Previous = p.Previous,
                    Expected = p.Expected,
                    Control = p.Control
                };
            }
            NativeEntryBackend.RegisterBatch(nativeItems, nativeItems.Length);
            var results = new int[items.Count];
            // Pass 1: record all native registrations before any retry that could throw.
            for (int i = 0; i < items.Count; i++)
            {
                PendingRegistration p = items[i];
                int code = nativeItems[i].Result;
                results[i] = code;
                if (code == 1)
                {
                    p.Entry.Applied = true;
                    p.AppliedInNative = true;
                }
            }
            // Pass 2: retry entries rejected with -2 using a refreshed control entry address.
            for (int i = 0; i < items.Count; i++)
            {
                if (results[i] != -2) continue;
                PendingRegistration p = items[i];
                try
                {
                    IntPtr freshControl = CoreClrEntryAddress.Code(p.Method);
                    if (freshControl != IntPtr.Zero && freshControl != p.Control && freshControl != p.Previous)
                    {
                        NativeEntryBackend.Register(p.Key, p.Precode, p.Previous, p.Expected, freshControl);
                        p.Control = freshControl;
                        p.Entry.Applied = true;
                        p.AppliedInNative = true;
                        results[i] = 1;
                    }
                }
                catch { results[i] = -2; }
            }
            return results;
        }
        internal static void RevertPending(PendingRegistration pending)
        {
            if (pending == null) return;
            bool restoreHarmony = pending.BodyReplaced || pending.HarmonyDetached || pending.HarmonyOwner != null;
            List<Exception> errors = null;
            void Record(Exception error) => (errors ??= new List<Exception>()).Add(error);
            if (pending.AppliedInNative)
            {
                try
                {
                    if (NativeEntryBackend.Remove(pending.Key) || NativeEntryBackend.Status(pending.Key).State == 0)
                    {
                        pending.AppliedInNative = false;
                        if (pending.Entry != null) pending.Entry.Applied = false;
                    }
                    else Record(new InvalidOperationException("Native entry rollback failed: " + pending.Method));
                }
                catch (Exception error) { Record(error); }
            }
            if (!pending.AppliedInNative && pending.BodyReplaced)
            {
                try
                {
                    RuntimeMethodBodies.Revert(pending.Method);
                    pending.BodyReplaced = false;
                }
                catch (Exception error) { Record(error); }
            }
            if (!pending.AppliedInNative && !pending.BodyReplaced && pending.TrackedInEntries)
            {
                entries.TryRemove(pending.Method, out _);
                pending.TrackedInEntries = false;
            }
            if (!pending.AppliedInNative && !pending.BodyReplaced && pending.TrackedInBoundary)
            {
                try
                {
                    RuntimeBodyBoundary.Release(pending.Method);
                    pending.TrackedInBoundary = false;
                }
                catch (Exception error) { Record(error); }
            }
            if (restoreHarmony && !pending.AppliedInNative && !pending.BodyReplaced)
            {
                MethodBase owner = pending.HarmonyOwner;
                pending.HarmonyOwner = null;
                pending.HarmonyDetached = false;
                try { RestoreHarmony(pending.Method, owner); }
                catch (Exception error) { Record(error); }
            }
            if (errors != null)
            {
                if (errors.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
                throw new AggregateException("Native pending registration rollback failed for " + pending.Method, errors);
            }
        }
        private static void Apply(MethodBase method, Entry entry, bool replaceBody = false)
        {
            NativeEntryBackend.Flush(method.MethodHandle.Value);
            if (entry.Applied && !replaceBody && NativeEntryBackend.Status(method.MethodHandle.Value).Intact != 0) return;
            using var publication = new ClrCompilationScope(method);
            lock (Integrations.HarmonyBodyPublication.ProtocolLock)
            {
                Integrations.HarmonyPatchOwnership.Replace(method, entry.Body ?? entry.Target.Body, out IntPtr previous, out long expected);
                try
                {
                    IntPtr control = CoreClrEntryAddress.CompileControl(method);
                    if (entry.Applied) NativeEntryBackend.Publish(method.MethodHandle.Value, previous, expected, control);
                    else
                    {
                        NativeEntryBackend.Register(method.MethodHandle.Value, CoreClrEntryAddress.Precode(method), previous, expected, control);
                        NativeCounterDefense.TrackVTable(method);
                    }
                    entry.Applied = true;
                }
                catch
                {
                    if (!entry.Applied) RuntimeMethodBodies.Revert(method);
                    throw;
                }
            }
        }
        internal static NativeIlStatus Status(MethodBase method)
        {
            method = MethodIdentity.Declaration(method);
            if (GenericMethodIdentity.Applies(method)) return GenericBodyPublication.Status((MethodInfo)method);
            if (method == null || !Available || !entries.TryGetValue(method, out Entry entry)) return default;
            if (!entry.Applied) return new NativeIlStatus(new Snapshot { State = (uint)NativeIlState.Pending });
            NativeEntryBackend.Snapshot status = NativeEntryBackend.Status(method.MethodHandle.Value);
            return new NativeIlStatus(new Snapshot { State = status.State, Publications = status.Publications, Sites = status.Sites,
                Intact = status.Intact != 0 && (entry.Target == null || entry.Target.Intact) ? 1u : 0u });
        }
        internal static bool Remove(MethodBase method)
        {
            method = MethodIdentity.Declaration(method);
            if (!entries.TryGetValue(method, out Entry entry)) return false;
            lock (Integrations.HarmonyBodyPublication.ProtocolLock)
            {
                if (entry.Applied)
                {
                    if (!NativeEntryBackend.Remove(method.MethodHandle.Value)) return false;
                    RuntimeMethodBodies.Revert(method);
                }
                RuntimeBodyBoundary.Release(method);
                entries.TryRemove(method, out _);
                RestoreHarmony(method, entry.HarmonyOwner);
                return true;
            }
        }
        internal static void FlushCompiled() => NativeEntryBackend.Flush(IntPtr.Zero);
    }
}
