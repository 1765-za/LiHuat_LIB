using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using LihuatLib.Mechanisms;

namespace LihuatLib.Integrations
{
    internal static class HarmonyPatchOwnership
    {
        private sealed class RuntimeProvider
        {
            private readonly IDictionary targets;
            private readonly Func<MethodBase, RuntimeMethodHandle> definitionHandle;
            internal readonly Action<MethodBase> Rebuild;
            internal readonly MethodInfo Install;

            internal RuntimeProvider()
            {
                Assembly assembly = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "HarmonyMod.RuntimeIL");
                Type provider = assembly.GetType("HarmonyMod.RuntimeILProvider", true);
                Type patching = assembly.GetType("HarmonyMod.RuntimeILPatching", true);
                targets = (IDictionary)AccessTools.DeclaredField(patching, "targets").GetValue(null);
                definitionHandle = AccessTools.DeclaredMethod(typeof(object).Assembly.GetType("WaylithClr.MethodBodyUpdater", true),
                    "GetDefinitionHandle", new[] { typeof(MethodBase) }).CreateDelegate<Func<MethodBase, RuntimeMethodHandle>>();
                Rebuild = AccessTools.DeclaredMethod(provider, "Rebuild", new[] { typeof(MethodBase) }).CreateDelegate<Action<MethodBase>>();
                Install = AccessTools.DeclaredMethod(patching, "Install");
            }

            internal bool HasTarget(MethodBase original) => targets.Contains(definitionHandle(original));
        }

        private static readonly Type patchTools = typeof(Harmony).Assembly.GetType("HarmonyLib.PatchTools", true);
        private static readonly FieldInfo detours = patchTools.GetField("detours", BindingFlags.NonPublic | BindingFlags.Static);
        private static readonly Func<IDictionary> reverseOwners = AccessTools.PropertyGetter(
            typeof(Harmony).Assembly.GetType("HarmonyLib.PatchFunctions", true), "ReverseOwners").CreateDelegate<Func<IDictionary>>();
        private static readonly Type coreDetour = typeof(Harmony).Assembly.GetType("MonoMod.Core.ICoreDetourBase", true);
        private static readonly PropertyInfo detourTarget = typeof(Harmony).Assembly.GetType("MonoMod.Core.ICoreDetour", true).GetProperty("Target");
        private static readonly MethodInfo undo = coreDetour.GetMethod("Undo"), apply = coreDetour.GetMethod("Apply");
        private static RuntimeProvider runtime;
        [ThreadStatic] private static MethodBase transferring;

        internal static bool AllowRebuild(MethodBase method) =>
            transferring == null || !Equals(transferring, HarmonyBodyPublication.Declared(method));

        internal static bool IsProviderInstall(MethodBase method) =>
            method != null && Equals((runtime ??= new RuntimeProvider()).Install, method);

        internal static MethodBase DetachProvider(MethodBase method)
        {
            method = HarmonyBodyPublication.Declared(method);
            method = HarmonyBodyPublication.FamilyOwner(method) ?? method;
            if (!HarmonyBodyPublication.IsProviderTarget(method)) return null;
            runtime ??= new RuntimeProvider();
            if (!runtime.HasTarget(method)) return null;

            // A provider rebase removes its active generation before asking Harmony to publish again.
            MethodBase previous = transferring;
            transferring = method;
            try { runtime.Rebuild(method); }
            finally { transferring = previous; }
            return method;
        }

        internal static void Restore(MethodBase method, MethodBase providerOwner = null)
        {
            MethodBase view = HarmonyRegistrations.TargetView(method);
            MethodBase declared = HarmonyBodyPublication.Declared(view);
            if (providerOwner != null)
            {
                if (Harmony.GetPatchInfo(declared) != null || reverseOwners().Contains(declared)
                    || Harmony.GetPatchInfo(providerOwner) != null)
                    HarmonyBodyPublication.Rebuild(providerOwner);
                return;
            }
            if (HarmonyBodyPublication.RebuildView(view)) return;
            if (Harmony.GetPatchInfo(declared) != null || reverseOwners().Contains(declared))
                HarmonyBodyPublication.Rebuild(declared);
        }

        internal static MethodBase ActiveView(MethodBase[] views)
        {
            if (views.Length == 1) return views[0];
            MethodBase declared = HarmonyBodyPublication.Declared(views[0]);
            var registry = (IDictionary)detours.GetValue(null);
            lock (registry)
            {
                if (TryResolveDetourView(registry, declared, views, out MethodBase detourView))
                    return detourView;
            }
            if (TryResolveRuntimeView(declared, views, out MethodBase runtimeView))
                return runtimeView;
            MethodBase fallback = SelectFallbackView(declared, views, views);
            WarnAmbiguousViews(declared, fallback, "without a unique active wrapper");
            return fallback;
        }

        private static bool TryResolveDetourView(IDictionary registry, MethodBase declared, MethodBase[] views, out MethodBase resolved)
        {
            // Harmony 3 keys DetourMethodDefault by Declared(method); unwrap the active detour's target replacement to find the exact view.
            if (registry[declared] is object declaredDetour && HarmonyDetourState.Active(declaredDetour))
            {
                if (detourTarget?.GetValue(declaredDetour) is MethodInfo replacement)
                {
                    MethodBase owner = Harmony.GetOriginalMethod(replacement);
                    if (owner != null && Array.IndexOf(views, owner) >= 0)
                    {
                        resolved = owner;
                        return true;
                    }
                }
                if (Array.IndexOf(views, declared) >= 0
                    && !views.Any(view => !Equals(view, declared) && registry[view] is object other && HarmonyDetourState.Active(other)))
                {
                    resolved = declared;
                    return true;
                }
            }
            MethodBase[] active = views.Where(view => registry[view] is object detour && HarmonyDetourState.Active(detour)).ToArray();
            if (active.Length == 1)
            {
                resolved = active[0];
                return true;
            }
            resolved = null;
            return false;
        }

        private static bool TryResolveRuntimeView(MethodBase declared, MethodBase[] views, out MethodBase resolved)
        {
            if (!RuntimeMethodBodies.Supported) { resolved = null; return false; }
            byte[] currentIl = null;
            byte[] defaultIl = null;
            try
            {
                currentIl = RuntimeMethodBodies.ReadCurrent(declared);
                defaultIl = RuntimeMethodBodies.Read(declared);
            }
            catch { }
            if (currentIl == null || currentIl.Length == 0) { resolved = null; return false; }
            HashSet<MethodInfo> liveCalls = ReadCalledMethods(declared, currentIl);
            if (liveCalls == null) { resolved = null; return false; }
            bool bodyModified = defaultIl != null && !currentIl.AsSpan().SequenceEqual(defaultIl);
            var candidates = new List<(MethodBase View, bool HasPatches, int MatchedCount)>(views.Length);
            foreach (MethodBase view in views)
            {
                HarmonyLib.Patches info = Harmony.GetPatchInfo(view);
                if (info == null) continue;
                int totalPatches = info.Prefixes.Count + info.Postfixes.Count + info.Transpilers.Count + info.Finalizers.Count
                    + info.InnerPrefixes.Count + info.InnerPostfixes.Count + info.InnerFinalizers.Count;
                bool allDirectPresent = true;
                int matched = 0;
                foreach (Patch patch in info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers))
                {
                    MethodInfo callback = NormalizeCallback(patch.PatchMethod);
                    if (callback == null) continue;
                    if (!liveCalls.Contains(callback)) { allDirectPresent = false; break; }
                    matched++;
                }
                if (!allDirectPresent) continue;
                foreach (Patch patch in info.InnerPrefixes.Concat(info.InnerPostfixes).Concat(info.InnerFinalizers))
                {
                    MethodInfo callback = NormalizeCallback(patch.PatchMethod);
                    if (callback != null && liveCalls.Contains(callback)) matched++;
                }
                candidates.Add((view, totalPatches > 0, matched));
            }
            if (candidates.Count == 0) { resolved = null; return false; }
            if (candidates.Count == 1) { resolved = candidates[0].View; return true; }

            var narrowed = candidates;
            if (bodyModified)
            {
                var modified = narrowed.Where(c => c.HasPatches).ToList();
                if (modified.Count > 0) narrowed = modified;
                int bestMatch = narrowed.Max(c => c.MatchedCount);
                if (bestMatch > 0) narrowed = narrowed.Where(c => c.MatchedCount == bestMatch).ToList();
            }
            else
            {
                var empty = narrowed.Where(c => !c.HasPatches).ToList();
                if (empty.Count > 0) narrowed = empty;
            }
            if (narrowed.Count == 1) { resolved = narrowed[0].View; return true; }
            resolved = SelectFallbackView(declared, views, narrowed.Select(c => c.View).ToArray());
            WarnAmbiguousViews(declared, resolved, "tied on live IL");
            return true;
        }

        private static HashSet<MethodInfo> ReadCalledMethods(MethodBase declared, byte[] il)
        {
            var called = new HashSet<MethodInfo>();
            try
            {
                LifeIlReader.Decode(il, (kind, token) =>
                {
                    if (kind != OperandType.InlineMethod) return null;
                    try
                    {
                        if (RuntimeMethodBodies.ResolveToken(declared, token) is MethodInfo method)
                            called.Add(NormalizeCallback(method));
                    }
                    catch { }
                    return null;
                });
            }
            catch { return null; }
            return called;
        }

        private static MethodInfo NormalizeCallback(MethodInfo method)
        {
            if (method == null) return null;
            if (method.IsGenericMethod && !method.IsGenericMethodDefinition)
                method = method.GetGenericMethodDefinition();
            return MethodIdentity.Declaration(method);
        }

        private static MethodBase SelectFallbackView(MethodBase declared, MethodBase[] allViews, MethodBase[] pool)
        {
            MethodBase[] source = pool is { Length: > 0 } ? pool : allViews;
            foreach (MethodBase view in source)
                if (Equals(view, declared) && Harmony.GetPatchInfo(view) != null) return view;
            for (int i = source.Length - 1; i >= 0; i--)
                if (Harmony.GetPatchInfo(source[i]) != null) return source[i];
            return source[source.Length - 1];
        }

        private static void WarnAmbiguousViews(MethodBase declared, MethodBase selected, string reason)
        {
            try
            {
                Verse.Log.Warning("[LihuatLib.Harmony] Multiple inherited Harmony views share " + declared
                    + " (" + reason + "); selected " + (selected?.ReflectedType?.FullName ?? "<null>") + ".");
            }
            catch { }
        }

        internal static void Replace(MethodBase method, byte[] body, out IntPtr previous, out long expected)
        {
            MethodBase[] views = HarmonyRegistrations.TargetViews(method);
            var registry = (IDictionary)detours.GetValue(null);
            lock (registry)
            {
                var existing = views.Select(view => (View: view, Detour: registry[view]))
                    .Where(entry => entry.Detour != null).ToArray();
                var applied = existing.Where(entry => HarmonyDetourState.Applied(entry.Detour))
                    .OrderBy(entry => HarmonyDetourState.Active(entry.Detour)).ToArray();
                int detached = 0;
                try
                {
                    for (; detached < applied.Length; detached++) undo.Invoke(applied[detached].Detour, null);
                    previous = CoreClrEntryAddress.Code(method);
                    expected = Marshal.ReadInt64(previous);
                    RuntimeMethodBodies.Replace(method, body);
                }
                catch (Exception failure)
                {
                    try { for (int i = 0; i < detached; i++) apply.Invoke(applied[i].Detour, null); }
                    catch (Exception rollback) { throw new AggregateException("Harmony handoff and rollback failed.", failure, rollback); }
                    throw;
                }
                foreach (var entry in existing)
                {
                    registry.Remove(entry.View);
                    ((IDisposable)entry.Detour).Dispose();
                }
            }
        }

        internal static void ReplaceBatch(MethodBase[] methods, byte[][] bodies, out IntPtr[] previous, out long[] expected)
        {
            int count = methods.Length;
            previous = new IntPtr[count];
            expected = new long[count];
            var handles = new RuntimeMethodHandle[count];
            var lengths = new int[count];
            int totalBytes = 0;
            for (int i = 0; i < count; i++)
            {
                handles[i] = methods[i].MethodHandle;
                lengths[i] = bodies[i].Length;
                totalBytes += lengths[i];
            }
            var blob = new byte[totalBytes];
            int offset = 0;
            for (int i = 0; i < count; i++)
            {
                Buffer.BlockCopy(bodies[i], 0, blob, offset, lengths[i]);
                offset += lengths[i];
            }

            var registry = (IDictionary)detours.GetValue(null);
            lock (registry)
            {
                var existing = new System.Collections.Generic.List<(MethodBase View, object Detour)>();
                var seenViews = new System.Collections.Generic.HashSet<MethodBase>();
                for (int i = 0; i < count; i++)
                {
                    foreach (MethodBase view in HarmonyRegistrations.TargetViews(methods[i]))
                    {
                        if (!seenViews.Add(view)) continue;
                        object detour = registry[view];
                        if (detour != null) existing.Add((view, detour));
                    }
                }
                var applied = existing.Where(entry => HarmonyDetourState.Applied(entry.Detour))
                    .OrderBy(entry => HarmonyDetourState.Active(entry.Detour)).ToArray();
                int detached = 0;
                try
                {
                    for (; detached < applied.Length; detached++) undo.Invoke(applied[detached].Detour, null);
                    for (int i = 0; i < count; i++)
                    {
                        previous[i] = CoreClrEntryAddress.Code(methods[i]);
                        expected[i] = Marshal.ReadInt64(previous[i]);
                    }
                    int started = 0;
                    try
                    {
                        for (; started < count; started++) RuntimeBodyEvents.NotifyWriting(methods[started]);
                        RuntimeMethodBodies.ReplaceBatch(handles, blob, lengths);
                    }
                    finally { for (int i = 0; i < started; i++) RuntimeBodyEvents.NotifyWritten(methods[i]); }
                }
                catch (Exception failure)
                {
                    try { for (int i = 0; i < detached; i++) apply.Invoke(applied[i].Detour, null); }
                    catch (Exception rollback) { throw new AggregateException("Harmony batch handoff and rollback failed.", failure, rollback); }
                    throw;
                }
                foreach (var entry in existing)
                {
                    registry.Remove(entry.View);
                    ((IDisposable)entry.Detour).Dispose();
                }
            }
        }

        internal static void Release(MethodBase method)
        {
            DetachProvider(method);
            MethodBase[] views = HarmonyRegistrations.TargetViews(method);
            var registry = (IDictionary)detours.GetValue(null);
            lock (registry)
            {
                foreach (MethodBase view in views)
                {
                    object detour = registry[view];
                    if (detour == null) continue;
                    if (HarmonyDetourState.Applied(detour)) undo.Invoke(detour, null);
                    registry.Remove(view);
                    ((IDisposable)detour).Dispose();
                }
            }
        }
    }
}
