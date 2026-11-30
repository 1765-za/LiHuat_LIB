using System;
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
        private sealed class Entry
        {
            internal RuntimeDelegateBody Target;
            internal MethodBody Source;
            internal byte[] Body;
            internal bool Applied;
            internal MethodBase HarmonyOwner;
        }
        private static readonly Dictionary<MethodBase, Entry> entries = new Dictionary<MethodBase, Entry>();
        private static volatile bool initialized;
        private static ModuleBuilder publications;
        internal static string Path => NativeEntryBackend.Path;
        internal static string Failure { get; private set; }
        internal static bool Available => initialized;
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
        internal static void Register(MethodBase method, byte[] expected, byte[] replacement, MethodInfo destination)
        {
            method = MethodIdentity.Declaration(method);
            if (!Available && !TryInitialize()) throw new InvalidOperationException(Failure);
            Validate(method);
            lock (Integrations.HarmonyBodyPublication.ProtocolLock)
            {
                if (entries.ContainsKey(method)) throw new InvalidOperationException("Method body already registered: " + method);
                MethodBase provider = Integrations.HarmonyPatchOwnership.DetachProvider(method);
                try
                {
                    if (!expected.SequenceEqual(RuntimeMethodBodies.Read(method)))
                        throw new InvalidOperationException("Method identity or metadata body changed: " + method);
                    var entry = new Entry { Source = method.GetMethodBody(), HarmonyOwner = provider };
                    if (destination != null) entry.Target = new RuntimeDelegateBody(method, RuntimePublicationModules.For(method, publications));
                    else entry.Body = MethodBodyBlob.Create(replacement, entry.Source.MaxStackSize, entry.Source, method);
                    entries.Add(method, entry);
                    RuntimeBodyBoundary.Track(method);
                    if (destination == null) Publish(method, null);
                }
                catch (Exception failure)
                {
                    try
                    {
                        if (entries.Remove(method)) RuntimeBodyBoundary.Release(method);
                        if (provider != null) Integrations.HarmonyPatchOwnership.Restore(method, provider);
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
            => CapturedSourceBody(method) ?? Integrations.HarmonyBodyPublication.ReadSource(MethodIdentity.Declaration(method));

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
                    IntPtr control = CoreClrEntryAddress.Code(method);
                    if (entry.Applied) NativeEntryBackend.Publish(method.MethodHandle.Value, previous, expected, control);
                    else NativeEntryBackend.Register(method.MethodHandle.Value, method.MethodHandle.GetFunctionPointer(), previous, expected, control);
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
                entries.Remove(method);
                Integrations.HarmonyPatchOwnership.Restore(method, entry.HarmonyOwner);
                return true;
            }
        }
        internal static void FlushCompiled() => NativeEntryBackend.Flush(IntPtr.Zero);
    }
}
