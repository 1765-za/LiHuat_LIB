using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class RegenerationSupplyGuard
    {
        private sealed class Entry
        {
            internal RegenerationSupplySite Site;
            internal readonly HashSet<MethodInfo> Roots = new HashSet<MethodInfo>();
        }
        private static readonly List<Entry> entries = new List<Entry>();
        private static readonly HashSet<MethodInfo> installed = new HashSet<MethodInfo>();
        private static readonly HashSet<MethodInfo> preparations = new HashSet<MethodInfo>();
        private static readonly List<string> installFailures = new();
        internal static int Installed => installed.Count;
        internal static int Rejected { get; private set; }
        internal static int InstallFailureCount { get; private set; }
        internal static IReadOnlyList<string> InstallFailures => installFailures;
        internal static long Denied { get; private set; }

        private static void RecordInstallFailure(string phase, MethodInfo method, Exception error)
        {
            Rejected++;
            InstallFailureCount++;
            string reason = (error?.GetType().Name ?? "Error") + ": " + (error?.Message ?? "");
            string detail = "RegenerationSupplyGuard." + phase + ": " + (method?.DeclaringType?.FullName ?? "<method>") + "." + (method?.Name ?? "?")
                + " (" + reason + ")";
            if (installFailures.Count < 32) installFailures.Add(detail);
            LibraryPreparation.RecordInstallFailure("RegenerationSupplyGuard." + phase, method, reason);
            Log.Warning("[LihuatLib.Regeneration] " + phase + " guard was not installed for " + method + ": " + (error?.Message ?? error?.GetType().Name));
        }

        internal static void Register(MethodInfo root, RegenerationSupplySite[] sites)
        {
            foreach (MethodInfo factory in sites.Select(s => s.Factory).Distinct())
            {
                if (preparations.Contains(factory) || NuclearModeBoundary.IsNeutralized(factory?.DeclaringType?.Assembly)) continue;
                try
                {
                    MethodInfo begin = AccessTools.Method(typeof(RegenerationSupplyGuard), factory.ReturnType == typeof(void)
                        ? nameof(BeginPreparation) : nameof(BeginPreparedPawn));
                    MethodInfo end = AccessTools.Method(typeof(RegenerationSupplyGuard), nameof(End));
                    Action recovered = LibraryPreparation.BeginInstallRetry(nameof(RegenerationSupplyGuard) + ".Preparation", factory);
                    NativeIlGuards.RegisterTransform(factory, "lihuat.lib.regeneration.preparation", 1250,
                        body => IlBoundaryEmitter.Scope(factory, body, begin, Array.Empty<int>(), end, Array.Empty<int>()));
                    preparations.Add(factory);
                    if (NativeIlGuards.InInstallScope)
                    {
                        MethodInfo capturedFactory = factory;
                        NativeIlGuards.OnDeferredFailure(capturedFactory, e =>
                        {
                            preparations.Remove(capturedFactory);
                            RecordInstallFailure("Preparation", capturedFactory, e);
                        });
                    }
                    NativeIlGuards.OnScopeCommitted(recovered);
                }
                catch (Exception e) { RecordInstallFailure("Preparation", factory, e); }
            }
            foreach (var group in sites.GroupBy(s => s.Caller))
            {
                var ids = new List<int>();
                foreach (RegenerationSupplySite site in group)
                {
                    int id = entries.FindIndex(e => e.Site.Same(site));
                    if (id < 0) { id = entries.Count; entries.Add(new Entry { Site = site }); }
                    entries[id].Roots.Add(root); ids.Add(id);
                }
                if (installed.Contains(group.Key) || NuclearModeBoundary.IsNeutralized(group.Key?.DeclaringType?.Assembly)) continue;
                try
                {
                    var patches = Integrations.HarmonyRegistrations.ReadPatches(group.Key);
                    if (NativeIlGuards.Contains(group.Key) || patches != null && patches.Owners.Any())
                        throw new InvalidOperationException("Supply caller already has an execution owner.");
                    var plans = ids.Select(id => entries[id].Site).ToArray();
                    var current = new RegenerationSupplyAnalysis(new LifeIlReader()).FindSites(group.Key, new HashSet<MethodInfo>(plans.Select(p => p.Factory))).ToArray();
                    if (plans.Any(p => !current.Any(p.Same))) throw new InvalidOperationException("Supply caller IL changed after analysis.");
                    var body = RegenerationSupplyEmitter.Rewrite(group.Key, plans, ids.ToArray());
                    Action recovered = LibraryPreparation.BeginInstallRetry(nameof(RegenerationSupplyGuard) + ".Supply", group.Key);
                    NativeIlGuards.InstallControls(new[] { group.Key }, new[] { body });
                    installed.Add(group.Key);
                    if (NativeIlGuards.InInstallScope)
                    {
                        MethodInfo capturedCaller = group.Key;
                        NativeIlGuards.OnDeferredFailure(capturedCaller, e =>
                        {
                            installed.Remove(capturedCaller);
                            RecordInstallFailure("Supply", capturedCaller, e);
                        });
                    }
                    NativeIlGuards.OnScopeCommitted(recovered);
                }
                catch (Exception e)
                {
                    RecordInstallFailure("Supply", group.Key, e);
                }
            }
        }
        internal static bool Begin(int id, Pawn source, out RegenerationFlow.Scope scope)
        {
            scope = default;
            if (source == null || LihuatGame.Current == null) return true;
            bool active = false;
            foreach (MethodInfo root in entries[id].Roots) if (RegenerationGuard.Active(root)) { active = true; break; }
            if (!active) return true;
            bool allowed = LihuatGame.Current.Regeneration.Begin(source, RegenerationKind.Preparation, out scope);
            if (!allowed) Denied++;
            return allowed;
        }
        internal static void End(RegenerationFlow.Scope scope) => scope.Dispose();
        private static bool BeginPreparation(out RegenerationFlow.Scope scope)
        {
            scope = default;
            if (LihuatGame.Current == null || LihuatGame.Current.Regeneration.BeginPreparation(out scope)) return true;
            PawnGenerationBoundary.ThrowIfCancelling();
            return false;
        }
        private static bool BeginPreparedPawn(out RegenerationFlow.Scope scope, out Pawn result)
        { result = null; return BeginPreparation(out scope); }
    }
}
