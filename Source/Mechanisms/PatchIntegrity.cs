using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Integrations;

namespace LihuatLib.Mechanisms
{
    public static class PatchIntegrity
    {
        private static readonly Dictionary<MethodBase, Patch[][]> anchors = new Dictionary<MethodBase, Patch[][]>();
        private static readonly Queue<string> events = new Queue<string>();
        private static readonly Type patchFunctions = typeof(Harmony).Assembly.GetType("HarmonyLib.PatchFunctions");
        private static readonly MethodInfo update = AccessTools.DeclaredMethod(patchFunctions, "UpdateWrapper", new[] { typeof(MethodBase), typeof(PatchInfo) });
        private static readonly MethodInfo reverse = AccessTools.DeclaredMethod(patchFunctions, "ReversePatch",
            new[] { typeof(MethodInfo), typeof(MethodBase), typeof(List<MethodInfo>), typeof(bool) });
        private static readonly MethodInfo detour = HarmonyBodyPublication.DefaultDetour;
        private static readonly HashSet<MethodBase> integrityEntries = new HashSet<MethodBase>
        { update, reverse, detour, HarmonyBodyPublication.Rebuilder, HarmonyPatchAuthority.ProcessorEntry, HarmonyPatchAuthority.ClassEntry };
        public static long Rejected { get; private set; }
        public static long Restored { get; private set; }
        public static long RejectedCopies { get; private set; }
        public static long RejectedDetours { get; private set; }
        public static IEnumerable<string> Events => events.ToArray();
        private static bool installed;
        private static bool controlsInstalled;
        internal static bool Installed => installed;
        internal static event Action<MethodBase> WrapperCommitted;
        internal static event Action<MethodBase, PatchInfo> WrapperPreparing;
        public static void Install()
        {
            if (installed) return;
            Integrations.HarmonyRegistrations.Initialize();
            Integrations.HarmonyCodeWriter.Install();
            if (!controlsInstalled)
            {
                MethodInfo bodyInstall = HarmonyBodyPublication.Installer;
                DynamicMethod registration = IntegrityEmission.Registration(update, bodyInstall,
                    AccessTools.Method(typeof(PatchIntegrity), nameof(BeforeUpdate)),
                    AccessTools.Method(typeof(PatchIntegrity), nameof(PrepareRegistered)),
                    AccessTools.Method(typeof(PatchIntegrity), nameof(CommitRegistered)),
                    AccessTools.Method(typeof(PatchIntegrity), nameof(AfterUpdate)));
                DynamicMethod reverseCopy = IntegrityEmission.Reverse(reverse, bodyInstall,
                    AccessTools.Method(typeof(PatchIntegrity), nameof(BeforeReverse)),
                    AccessTools.Method(typeof(PatchIntegrity), nameof(CommitReverse)));
                DynamicMethod direct = IndependentIl.Guard(detour, IndependentIl.Clone(detour),
                    AccessTools.Method(typeof(PatchIntegrity), nameof(AllowDetour)), new[] { 0, 1 });
                MethodInfo rebuild = HarmonyBodyPublication.Rebuilder;
                DynamicMethod republish = IndependentIl.Guard(rebuild, IndependentIl.Clone(rebuild),
                    AccessTools.Method(typeof(HarmonyPatchOwnership), nameof(HarmonyPatchOwnership.AllowRebuild)), new[] { 0 });
                NativeIlGuards.InstallControls(new[] { update, reverse, detour, rebuild }, new[] { registration, reverseCopy, direct, republish });
                controlsInstalled = true;
            }
            using (var scope = NativeIlGuards.InstallScope())
            {
                Integrations.HarmonySourceBody.Install();
                if (Configuration.HighMechanismPolicy.NativeProtection) HarmonyPatchAuthority.Install();
                InfrastructureMethodProtection.InstallEntryBoundary();
                scope.Commit();
            }
            installed = true;
            foreach (MethodBase original in Harmony.GetAllPatchedMethods().ToArray())
            {
                HarmonyLib.Patches info = Harmony.GetPatchInfo(original);
                if (info == null) continue;
                if (!GeneratedIntegrity.Owns(original) && !info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers)
                    .Concat(info.Finalizers).Concat(info.InnerPrefixes).Concat(info.InnerPostfixes).Concat(info.InnerFinalizers).Any(Anchor)) continue;
                if (!GeneratedIntegrity.Owns(original) && !integrityEntries.Contains(original))
                    Capture(original, Groups(info), true);
                RefreshExisting(original);
            }
        }

        internal static void RefreshExisting(MethodBase original)
        {
            original = Integrations.HarmonyRegistrations.TargetView(original);
            if (Harmony.GetPatchInfo(original) != null) HarmonyBodyPublication.RebuildView(original);
        }

        internal static void RegisterInfrastructure(Assembly assembly)
        {
            if (!installed || !Configuration.HighMechanismPolicy.NativeProtection) return;
            foreach (MethodBase method in Harmony.GetAllPatchedMethods().Where(method => method.Module.Assembly == assembly).ToArray())
                RefreshExisting(method);
        }

        private static bool ProtectedDestination(MethodBase method) => method != null
            && (GeneratedIntegrity.Owns(method) || integrityEntries.Contains(MethodIdentity.Declaration(method))
                || anchors.ContainsKey(MethodIdentity.Declaration(method)) || NativeIlGuards.Contains(method));

        private static bool BeforeReverse(MethodInfo standin, MethodBase original, ref MethodInfo __result)
        {
            if (!Configuration.HighMechanismPolicy.NativeProtection) return true;
            if (!ProtectedDestination(standin)) return true;
            RejectedCopies++;
            __result = standin;
            return false;
        }

        private static bool AllowDetour(MethodBase method, MethodBase replacement)
        {
            if (!Configuration.HighMechanismPolicy.NativeProtection) return true;
            if (!ProtectedDestination(method) || HarmonyBodyPublication.AuthorizedDefault(method, replacement)) return true;
            RejectedDetours++;
            return false;
        }

        private static MethodInfo PrepareRegistered(MethodInfo replacement, MethodBase method, PatchInfo info, out bool release)
        {
            release = Configuration.HighMechanismPolicy.NativeProtection && GeneratedIntegrity.Owns(method)
                && info.prefixes.Length + info.postfixes.Length + info.transpilers.Length + info.finalizers.Length
                    + info.innerprefixes.Length + info.innerpostfixes.Length + info.innerfinalizers.Length == 0;
            if (!release) PatchProvenance.Record(replacement, method);
            return replacement;
        }

        private static MethodInfo CommitRegistered(MethodBase method, MethodInfo replacement, object body, ref bool keepPin,
            MethodInfo source, bool release)
        {
            if (release)
            {
                ExecutableWriteProtection.Run(() => HarmonyPatchOwnership.Release(method));
                keepPin = true;
                return null;
            }
            if (NativeIlGuards.PublishHarmony(method, source, body, out replacement)) keepPin = true;
            else HarmonyBodyPublication.Install(method, replacement, body, ref keepPin, ProtectedDestination(method));
            return replacement;
        }

        private static void CommitReverse(MethodBase method, MethodInfo replacement, object body, ref bool keepPin, MethodInfo source)
        {
            if (!ReferenceEquals(replacement, source)) HarmonyBodyPublication.InstallGuardedReverse(method, replacement, ref keepPin);
            else HarmonyBodyPublication.Install(method, replacement, body, ref keepPin, ProtectedDestination(method));
            TrackPublication(method, replacement);
        }

        private static void AfterUpdate(MethodBase method, PatchInfo info, MethodInfo replacement)
        {
            HarmonyRegistrations.Published(method, info);
            TrackPublication(method, replacement);
        }

        private static void TrackPublication(MethodBase method, MethodInfo replacement)
        {
            if (Dispatching.NativeDispatcher.GenericControl(method) == null && ProtectedDestination(method))
            {
                ExecutableWriteProtection.Track(RuntimeMethodAddress.Get(method));
                if (replacement != null && !Equals(method, replacement))
                    ExecutableWriteProtection.Track(RuntimeMethodAddress.Get(replacement));
            }
            WrapperCommitted?.Invoke(MethodIdentity.Declaration(method));
        }

        private static bool BeforeUpdate(MethodBase original, PatchInfo patchInfo, ref MethodInfo result)
        {
            if (!Configuration.HighMechanismPolicy.NativeProtection)
            { WrapperPreparing?.Invoke(MethodIdentity.Declaration(original), patchInfo); return true; }
            MethodInfo control = NativeIlGuards.Control(original);
            if (control != null)
            {
                Rejected += patchInfo.prefixes.Length + patchInfo.postfixes.Length + patchInfo.transpilers.Length
                    + patchInfo.finalizers.Length + patchInfo.innerprefixes.Length + patchInfo.innerpostfixes.Length + patchInfo.innerfinalizers.Length;
                patchInfo.prefixes = patchInfo.postfixes = patchInfo.transpilers = patchInfo.finalizers
                    = patchInfo.innerprefixes = patchInfo.innerpostfixes = patchInfo.innerfinalizers = Array.Empty<Patch>();
                result = control;
                return false;
            }
            BeforeRebuild(original, patchInfo);
            WrapperPreparing?.Invoke(MethodIdentity.Declaration(original), patchInfo);
            return true;
        }

        private static Patch Clone(Patch patch) => new Patch(new HarmonyMethod(patch.PatchMethod)
        { priority = patch.priority, before = patch.before.ToArray(), after = patch.after.ToArray(), debug = patch.debug,
            uncheckedReferenceBinding = patch.uncheckedReferenceBinding, innerMethod = patch.innerMethod, innerTarget = patch.innerTarget }, patch.index, patch.owner);
        internal static Patch[][] CaptureAnchors(MethodBase original) => anchors.TryGetValue(MethodIdentity.Declaration(original), out Patch[][] groups)
            ? groups.Select(group => group?.Select(Clone).ToArray()).ToArray() : null;
        internal static void RestoreAnchors(MethodBase original, Patch[][] snapshot)
        {
            original = MethodIdentity.Declaration(original);
            if (snapshot == null) anchors.Remove(original);
            else anchors[original] = snapshot;
        }
        private static Patch[][] Groups(HarmonyLib.Patches info) => new[]
        { info.Prefixes.ToArray(), info.Postfixes.ToArray(), info.Transpilers.ToArray(), info.Finalizers.ToArray(),
            info.InnerPrefixes.ToArray(), info.InnerPostfixes.ToArray(), info.InnerFinalizers.ToArray() };
        private static bool Own(Patch patch) => HarmonyPatchAuthority.Owns(patch.PatchMethod);
        private static bool Anchor(Patch patch) => Own(patch) && (InfrastructureAssemblies.Contains(patch.PatchMethod.Module.Assembly));
        private static void Capture(MethodBase method, Patch[][] groups, bool bootstrap = false)
        {
            method = MethodIdentity.Declaration(method);
            if (!anchors.TryGetValue(method, out Patch[][] saved)) anchors.Add(method, saved = new Patch[7][]);
            for (int i = 0; i < groups.Length; i++)
            {
                var merged = new List<Patch>(saved[i] ?? Array.Empty<Patch>());
                foreach (Patch patch in groups[i])
                    if (Anchor(patch) && (bootstrap || HarmonyPatchAuthority.Allows(method, patch.PatchMethod))
                        && !merged.Any(p => p.PatchMethod == patch.PatchMethod && p.owner == patch.owner)) merged.Add(Clone(patch));
                saved[i] = merged.ToArray();
            }
        }

        private static void Note(MethodBase original, Patch patch, string action)
        {
            if (events.Count == 32) events.Dequeue();
            events.Enqueue(action + " " + original.DeclaringType?.FullName + "." + original.Name + " <- " + patch.owner + ":" + patch.PatchMethod);
        }

        private static Patch[] Resolve(MethodBase original, Patch[] incoming, Patch[] saved, bool owned)
        {
            var result = new List<Patch>(incoming.Length + (saved?.Length ?? 0));
            foreach (Patch patch in incoming)
            {
                bool anchored = saved?.Any(p => p.PatchMethod == patch.PatchMethod && p.owner == patch.owner) ?? false;
                if (owned && !anchored)
                { Rejected++; Note(original, patch, "reject"); continue; }
                if (anchored && result.Any(p => p.PatchMethod == patch.PatchMethod && p.owner == patch.owner))
                { Rejected++; Note(original, patch, "reject-duplicate"); continue; }
                result.Add(patch);
            }
            foreach (Patch anchor in saved ?? Array.Empty<Patch>())
            {
                int index = result.FindIndex(p => p.PatchMethod == anchor.PatchMethod && p.owner == anchor.owner);
                if (index < 0) { result.Add(Clone(anchor)); Restored++; Note(original, anchor, "restore"); }
                else if (!SameBinding(result[index], anchor))
                { result[index] = Clone(anchor); Restored++; Note(original, anchor, "restore-binding"); }
            }
            return result.ToArray();
        }

        private static bool SameBinding(Patch patch, Patch anchor) => patch.index == anchor.index && patch.priority == anchor.priority
            && patch.debug == anchor.debug && patch.uncheckedReferenceBinding == anchor.uncheckedReferenceBinding
            && patch.innerMethod == anchor.innerMethod && patch.innerTarget == anchor.innerTarget
            && patch.before.SequenceEqual(anchor.before) && patch.after.SequenceEqual(anchor.after);

        private static void BeforeRebuild(MethodBase original, PatchInfo patchInfo)
        {
            original = MethodIdentity.Declaration(original);
            bool owned = GeneratedIntegrity.Owns(original) || integrityEntries.Contains(original);
            Patch[][] groups = { patchInfo.prefixes, patchInfo.postfixes, patchInfo.transpilers, patchInfo.finalizers, patchInfo.innerprefixes, patchInfo.innerpostfixes, patchInfo.innerfinalizers };
            if (!owned && !anchors.ContainsKey(original) && !groups.Any(g => g.Any(Anchor))) return;
            Capture(original, groups);
            Patch[][] saved = anchors[original];
            for (int i = 0; i < groups.Length; i++) groups[i] = Resolve(original, groups[i], saved[i], owned);
            OrderResultBoundaries(groups[3]);
            patchInfo.prefixes = groups[0]; patchInfo.postfixes = groups[1]; patchInfo.transpilers = groups[2];
            patchInfo.finalizers = groups[3]; patchInfo.innerprefixes = groups[4]; patchInfo.innerpostfixes = groups[5]; patchInfo.innerfinalizers = groups[6];
        }

        private static void OrderResultBoundaries(Patch[] finalizers)
        {
            string[] owners = finalizers.Where(p => Anchor(p) && p.priority == int.MinValue
                && p.PatchMethod.GetParameters().Any(a => a.Name == "__result" && (a.ParameterType == typeof(float).MakeByRefType()
                    || a.ParameterType == typeof(int).MakeByRefType() || a.ParameterType == typeof(bool).MakeByRefType())))
                .Select(p => p.owner).Distinct().ToArray();
            if (owners.Length == 0) return;
            for (int i = 0; i < finalizers.Length; i++)
            {
                Patch patch = finalizers[i];
                if (Own(patch)) continue;
                finalizers[i] = new Patch(new HarmonyMethod(patch.PatchMethod)
                {
                    priority = patch.priority, debug = patch.debug, uncheckedReferenceBinding = patch.uncheckedReferenceBinding,
                    innerMethod = patch.innerMethod, innerTarget = patch.innerTarget,
                    before = patch.before.Concat(owners).Distinct().ToArray(), after = patch.after.Except(owners).ToArray()
                }, patch.index, patch.owner);
            }
        }
    }
}
