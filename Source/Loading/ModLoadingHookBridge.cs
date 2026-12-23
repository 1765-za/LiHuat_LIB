using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using UnityStubs;
using Verse;

namespace LihuatLib.Loading
{
    internal static class ModLoadingHookBridge
    {
        private sealed class OrderedSnapshot(
            Action<IReadOnlyList<Assembly>> combined,
            Action<IReadOnlyList<Assembly>> before,
            Action<IReadOnlyList<Assembly>> after)
        {
            internal readonly Action<IReadOnlyList<Assembly>> Combined = combined;
            internal readonly Action<IReadOnlyList<Assembly>> Before = before;
            internal readonly Action<IReadOnlyList<Assembly>> After = after;
        }

        private static readonly ConcurrentDictionary<Action<IReadOnlyList<Assembly>>, Action<IReadOnlyList<Assembly>>> guardedWrappers = new();
        private static int registered;
        private static Action<IReadOnlyList<Assembly>> trackedBeforeHost;
        private static Action<IReadOnlyList<Assembly>> trackedAfterHost;
        private static OrderedSnapshot lastOrdered;

        internal static bool Registered => Volatile.Read(ref registered) != 0;

        internal static bool AfterHostActive()
        {
            Action<IReadOnlyList<Assembly>> after = Volatile.Read(ref trackedAfterHost);
            if (after == null) return false;
            try
            {
                Action<IReadOnlyList<Assembly>> current = Volatile.Read(ref ModLoadingHooks.AfterAssembliesLoaded);
                if (current == null) return false;
                Delegate[] list = current.GetInvocationList();
                for (int i = 0; i < list.Length; i++)
                    if (Equals(list[i], after)) return true;
                return false;
            }
            catch { return false; }
        }

        internal static void Install(Action<IReadOnlyList<Assembly>> beforeHost, Action<IReadOnlyList<Assembly>> afterHost)
        {
            if (beforeHost == null && afterHost == null) return;
            try
            {
                Action<IReadOnlyList<Assembly>> guardedBefore = beforeHost == null ? null : guardedWrappers.GetOrAdd(beforeHost, WrapSafe);
                Action<IReadOnlyList<Assembly>> guardedAfter = afterHost == null ? null : guardedWrappers.GetOrAdd(afterHost, WrapSafe);
                if (guardedBefore != null) Volatile.Write(ref trackedBeforeHost, guardedBefore);
                if (guardedAfter != null) Volatile.Write(ref trackedAfterHost, guardedAfter);
                InstallCore(guardedBefore, guardedAfter);
            }
            catch
            {
                // Standalone tools without UnityStubs runtime skip mod-loading hook registration.
            }
        }

        internal static void Prepend(Action<IReadOnlyList<Assembly>> callback)
        {
            if (callback == null) return;
            Install(callback, null);
        }

        internal static bool EnsureOrdered()
        {
            Action<IReadOnlyList<Assembly>> before = Volatile.Read(ref trackedBeforeHost);
            Action<IReadOnlyList<Assembly>> after = Volatile.Read(ref trackedAfterHost);
            if (before == null && after == null) return false;
            try
            {
                Action<IReadOnlyList<Assembly>> current = Volatile.Read(ref ModLoadingHooks.AfterAssembliesLoaded);
                if (IsOrdered(current, before, after)) return false;
                InstallCore(before, after);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static Action<IReadOnlyList<Assembly>> WrapSafe(Action<IReadOnlyList<Assembly>> callback)
        {
            return assemblies =>
            {
                try { callback(assemblies); }
                catch (Exception error)
                {
                    ModLoadingBootstrap.RecordEarlyFailure("ModLoadingHooks.AfterAssembliesLoaded", error);
                    try { Log.Error("[LihuatLib.Loading] Early hook failed (isolated so mod loading continues): " + error); }
                    catch { }
                }
            };
        }

        private static void InstallCore(Action<IReadOnlyList<Assembly>> beforeHost, Action<IReadOnlyList<Assembly>> afterHost)
        {
            while (true)
            {
                Action<IReadOnlyList<Assembly>> current = Volatile.Read(ref ModLoadingHooks.AfterAssembliesLoaded);
                OrderedSnapshot cached = Volatile.Read(ref lastOrdered);
                if (cached != null
                    && ReferenceEquals(current, cached.Combined)
                    && ReferenceEquals(beforeHost, cached.Before)
                    && ReferenceEquals(afterHost, cached.After))
                {
                    Volatile.Write(ref registered, 1);
                    return;
                }
                if (IsOrdered(current, beforeHost, afterHost))
                {
                    Volatile.Write(ref lastOrdered, new OrderedSnapshot(current, beforeHost, afterHost));
                    Volatile.Write(ref registered, 1);
                    return;
                }
                var host = new List<Delegate>();
                var others = new List<Delegate>();
                if (current != null)
                {
                    Delegate[] list = current.GetInvocationList();
                    for (int i = 0; i < list.Length; i++)
                    {
                        Delegate item = list[i];
                        if (item == null || Equals(item, beforeHost) || Equals(item, afterHost)) continue;
                        if (IsHostDelegate(item)) host.Add(item);
                        else others.Add(item);
                    }
                }
                Delegate combined = null;
                if (beforeHost != null) combined = Delegate.Combine(combined, beforeHost);
                for (int i = 0; i < host.Count; i++) combined = Delegate.Combine(combined, host[i]);
                if (afterHost != null) combined = Delegate.Combine(combined, afterHost);
                for (int i = 0; i < others.Count; i++) combined = Delegate.Combine(combined, others[i]);
                var next = (Action<IReadOnlyList<Assembly>>)combined;
                if (ReferenceEquals(Interlocked.CompareExchange(ref ModLoadingHooks.AfterAssembliesLoaded, next, current), current))
                {
                    Volatile.Write(ref lastOrdered, new OrderedSnapshot(next, beforeHost, afterHost));
                    Volatile.Write(ref registered, 1);
                    return;
                }
            }
        }

        private static bool IsOrdered(Action<IReadOnlyList<Assembly>> current, Action<IReadOnlyList<Assembly>> beforeHost, Action<IReadOnlyList<Assembly>> afterHost)
        {
            if (current == null) return beforeHost == null && afterHost == null;
            Delegate[] list = current.GetInvocationList();
            int index = 0;
            if (beforeHost != null)
            {
                if (index >= list.Length || !Equals(list[index], beforeHost)) return false;
                index++;
            }
            while (index < list.Length && IsHostDelegate(list[index])) index++;
            if (afterHost != null)
            {
                if (index >= list.Length || !Equals(list[index], afterHost)) return false;
                index++;
            }
            for (; index < list.Length; index++)
            {
                if (Equals(list[index], beforeHost) || Equals(list[index], afterHost) || IsHostDelegate(list[index]))
                    return false;
            }
            return true;
        }

        private static bool IsHostDelegate(Delegate entry)
        {
            string assembly = entry?.Method?.DeclaringType?.Assembly?.GetName().Name;
            return string.Equals(assembly, "RimWorld", StringComparison.OrdinalIgnoreCase)
                || string.Equals(assembly, "RimWorldWaylith.PrepatcherCompat", StringComparison.OrdinalIgnoreCase)
                || string.Equals(assembly, "Waylith", StringComparison.OrdinalIgnoreCase)
                || string.Equals(assembly, "Waylith.Injection", StringComparison.OrdinalIgnoreCase)
                || string.Equals(assembly, "UnityStubs", StringComparison.OrdinalIgnoreCase);
        }
    }
}
