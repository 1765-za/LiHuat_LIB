using System;
using System.Collections;
using System.Linq;
using System.Reflection;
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

            internal RuntimeProvider()
            {
                Assembly assembly = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "HarmonyMod.RuntimeIL");
                Type provider = assembly.GetType("HarmonyMod.RuntimeILProvider", true);
                Type patching = assembly.GetType("HarmonyMod.RuntimeILPatching", true);
                targets = (IDictionary)AccessTools.DeclaredField(patching, "targets").GetValue(null);
                definitionHandle = AccessTools.DeclaredMethod(typeof(object).Assembly.GetType("WaylithClr.MethodBodyUpdater", true),
                    "GetDefinitionHandle", new[] { typeof(MethodBase) }).CreateDelegate<Func<MethodBase, RuntimeMethodHandle>>();
                Rebuild = AccessTools.DeclaredMethod(provider, "Rebuild", new[] { typeof(MethodBase) }).CreateDelegate<Action<MethodBase>>();
            }

            internal bool HasTarget(MethodBase original) => targets.Contains(definitionHandle(original));
        }

        private static readonly Type patchTools = typeof(Harmony).Assembly.GetType("HarmonyLib.PatchTools", true);
        private static readonly FieldInfo detours = patchTools.GetField("detours", BindingFlags.NonPublic | BindingFlags.Static);
        private static readonly Func<IDictionary> reverseOwners = AccessTools.PropertyGetter(
            typeof(Harmony).Assembly.GetType("HarmonyLib.PatchFunctions", true), "ReverseOwners").CreateDelegate<Func<IDictionary>>();
        private static readonly Type coreDetour = typeof(Harmony).Assembly.GetType("MonoMod.Core.ICoreDetourBase", true);
        private static readonly MethodInfo undo = coreDetour.GetMethod("Undo"), apply = coreDetour.GetMethod("Apply");
        private static RuntimeProvider runtime;
        [ThreadStatic] private static MethodBase transferring;

        internal static bool AllowRebuild(MethodBase method) =>
            transferring == null || !Equals(transferring, HarmonyBodyPublication.Declared(method));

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
            method = HarmonyBodyPublication.Declared(HarmonyRegistrations.TargetView(method));
            if (Harmony.GetPatchInfo(method) != null || reverseOwners().Contains(method))
                HarmonyBodyPublication.Rebuild(providerOwner ?? method);
        }

        internal static MethodBase ActiveView(MethodBase[] views)
        {
            if (views.Length == 1) return views[0];
            var registry = (IDictionary)detours.GetValue(null);
            lock (registry)
            {
                MethodBase[] active = views.Where(view => registry[view] is object detour && HarmonyDetourState.Active(detour)).ToArray();
                if (active.Length != 1) throw new InvalidOperationException("Inherited Harmony views do not identify one active wrapper: " + views[0]);
                return active[0];
            }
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
