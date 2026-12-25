using System;
using System.Collections.Concurrent;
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
        private static readonly ConcurrentDictionary<MethodBase, byte> protectedHubs = new ConcurrentDictionary<MethodBase, byte>();
        private static readonly ConcurrentDictionary<MethodBase, byte> anchoredTranspilers = new ConcurrentDictionary<MethodBase, byte>();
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
            if (Configuration.HighMechanismPolicy.NativeProtection)
            {
                foreach (MethodBase entry in integrityEntries)
                    Integrations.HarmonyNativeDetourBoundary.TrackNativeBody(entry);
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

        internal static void RegisterProtectedHub(MethodBase method)
        {
            if (method == null || !Configuration.HighMechanismPolicy.NativeProtection) return;
            MethodBase key = MethodIdentity.Declaration(method);
            if (key != null) protectedHubs.TryAdd(key, 0);
        }

        internal static bool IsProtectedHub(MethodBase method)
            => method != null && protectedHubs.ContainsKey(MethodIdentity.Declaration(method));

        internal static bool IsAnchoredTranspiler(MethodBase method)
            => method != null && anchoredTranspilers.ContainsKey(method);

        internal static bool IsDetourBlocked(MethodBase source, MethodBase target)
        {
            if (source == null || !Configuration.HighMechanismPolicy.NativeProtection) return false;
            if (!ProtectedDestination(source) && !InfrastructureMethodProtection.Contains(source)) return false;
            return !HarmonyBodyPublication.AuthorizedDefault(source, target);
        }

        internal static void RecordRejectedDetour() => RejectedDetours++;

        private static bool ProtectedDestination(MethodBase method) => method != null
            && (GeneratedIntegrity.Owns(method) || integrityEntries.Contains(MethodIdentity.Declaration(method))
                || protectedHubs.ContainsKey(MethodIdentity.Declaration(method))
                || anchors.ContainsKey(MethodIdentity.Declaration(method)) || NativeIlGuards.Contains(method));

        // Strictly infrastructure & runtime/patching targets (excludes anchored/guarded RimWorld gameplay methods).
        private static bool IsProtectedInfrastructureDestination(MethodBase declared) => declared != null
            && (GeneratedIntegrity.Owns(declared)
                || integrityEntries.Contains(declared)
                || protectedHubs.ContainsKey(declared)
                || ScannerSuppressionPolicy.IsProtectedInternalTarget(declared)
                || ScannerSuppressionPolicy.IsRuntimeOrPatchingInfrastructure(declared));

        private static bool BeforeReverse(MethodInfo standin, MethodBase original, ref MethodInfo __result)
        {
            if (!Configuration.HighMechanismPolicy.NativeProtection) return true;
            if (ProtectedDestination(standin))
            {
                RejectedCopies++;
                ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.InfrastructureDetour, standin);
                __result = standin;
                return false;
            }
            if (ScannerSuppressionRegistry.IsActive && ScannerSuppressionPolicy.IsProtectedInternalTarget(original))
            {
                Assembly caller = ScannerSuppressionRegistry.FindExternalCaller(out _);
                if (caller != null)
                {
                    RejectedCopies++;
                    ScannerSuppressionRegistry.RecordViolation(caller, TamperKind.InfrastructureDetour, original, "ReversePatchSource");
                    __result = standin;
                    return false;
                }
            }
            if (ScannerSuppressionRegistry.IsActive && ScannerSuppressionRegistry.HasSuppressedAssemblies
                && IsProtectedInfrastructureDestination(MethodIdentity.Declaration(original)))
            {
                Assembly caller = ScannerSuppressionRegistry.FindExternalCaller(out _);
                if (caller != null && ScannerSuppressionRegistry.IsSuppressed(caller))
                {
                    RejectedCopies++;
                    ScannerSuppressionRegistry.RecordSuppressedOperation(caller, "ReversePatchSource", original);
                    __result = standin;
                    return false;
                }
            }
            return true;
        }

        private static bool AllowDetour(MethodBase method, MethodBase replacement)
        {
            if (!Configuration.HighMechanismPolicy.NativeProtection) return true;
            if (NuclearModeBoundary.Active)
            {
                Assembly replAsm = replacement?.Module?.Assembly;
                if (replAsm != null && !NuclearModeBoundary.IsWhitelistedAssembly(replAsm))
                {
                    RejectedDetours++;
                    return false;
                }
                Assembly caller = ScannerSuppressionRegistry.FindExternalCaller(out _);
                if (caller != null && !NuclearModeBoundary.IsWhitelistedAssembly(caller))
                {
                    RejectedDetours++;
                    return false;
                }
            }
            if (!ProtectedDestination(method) || HarmonyBodyPublication.AuthorizedDefault(method, replacement)) return true;
            RejectedDetours++;
            ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.InfrastructureDetour, method);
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
            else HarmonyBodyPublication.InstallRegistered(method, replacement, body, ref keepPin, ProtectedDestination(method));
            return replacement;
        }

        private static void CommitReverse(MethodBase method, MethodInfo replacement, object body, ref bool keepPin, MethodInfo source)
        {
            if (!ReferenceEquals(replacement, source)) HarmonyBodyPublication.InstallGuardedReverse(method, replacement, ref keepPin);
            else HarmonyBodyPublication.InstallRegistered(method, replacement, body, ref keepPin, ProtectedDestination(method));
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
            MethodBase declared = MethodIdentity.Declaration(original);
            MethodInfo control = NativeIlGuards.Control(original);
            if (control != null)
            {
                TamperKind kind = IsProtectedInfrastructureDestination(declared)
                    ? TamperKind.ProtectedHubTamper
                    : TamperKind.PatchRejected;
                RecordRejectedPatchOffenders(declared ?? original, patchInfo, kind);
                Rejected += CountPatches(patchInfo);
                ClearPatches(patchInfo);
                result = control;
                return false;
            }
            if (protectedHubs.ContainsKey(declared) && !HasAnyAnchor(patchInfo))
            {
                int rejectedCount = CountPatches(patchInfo);
                if (rejectedCount > 0)
                {
                    RecordRejectedPatchOffenders(declared, patchInfo, TamperKind.ProtectedHubTamper);
                    Rejected += rejectedCount;
                    NoteHubRejection(declared, patchInfo);
                }
                ClearPatches(patchInfo);
                MethodInfo hubEntry = NativeIlGuards.CurrentEntry(declared);
                if (hubEntry != null)
                {
                    result = hubEntry;
                    return false;
                }
                if (original is MethodInfo originalInfo)
                {
                    result = originalInfo;
                    return false;
                }
            }
            ScannerSuppressionRegistry.HarmonyRequester(declared);
            if (((ScannerSuppressionRegistry.IsActive && ScannerSuppressionRegistry.HasSuppressedAssemblies) || NuclearModeBoundary.Active)
                && StripSuppressedPatches(declared, patchInfo)
                && CountPatches(patchInfo) == 0
                && Harmony.GetPatchInfo(original) == null)
            {
                MethodInfo hubEntry = NativeIlGuards.CurrentEntry(declared);
                if (hubEntry != null)
                {
                    result = hubEntry;
                    return false;
                }
                if (original is MethodInfo originalInfo)
                {
                    result = originalInfo;
                    return false;
                }
            }
            BeforeRebuild(original, patchInfo);
            WrapperPreparing?.Invoke(declared, patchInfo);
            return true;
        }

        private static int CountPatches(PatchInfo info) => info.prefixes.Length + info.postfixes.Length + info.transpilers.Length
            + info.finalizers.Length + info.innerprefixes.Length + info.innerpostfixes.Length + info.innerfinalizers.Length;

        private static void ClearPatches(PatchInfo info) => info.prefixes = info.postfixes = info.transpilers = info.finalizers
            = info.innerprefixes = info.innerpostfixes = info.innerfinalizers = Array.Empty<Patch>();

        private static bool HasAnyAnchor(PatchInfo info)
            => info.prefixes.Any(Anchor) || info.postfixes.Any(Anchor) || info.transpilers.Any(Anchor) || info.finalizers.Any(Anchor)
                || info.innerprefixes.Any(Anchor) || info.innerpostfixes.Any(Anchor) || info.innerfinalizers.Any(Anchor);

        private static void NoteHubRejection(MethodBase original, PatchInfo info)
        {
            Patch first = info.prefixes.FirstOrDefault() ?? info.postfixes.FirstOrDefault() ?? info.transpilers.FirstOrDefault()
                ?? info.finalizers.FirstOrDefault() ?? info.innerprefixes.FirstOrDefault()
                ?? info.innerpostfixes.FirstOrDefault() ?? info.innerfinalizers.FirstOrDefault();
            if (first != null) Note(original, first, "reject-hub");
        }

        private static void RecordRejectedPatchOffenders(MethodBase original, PatchInfo info, TamperKind kind)
        {
            foreach (Patch[] group in new[] { info.prefixes, info.postfixes, info.transpilers, info.finalizers,
                info.innerprefixes, info.innerpostfixes, info.innerfinalizers })
            {
                for (int i = 0; i < group.Length; i++)
                {
                    Assembly offender = group[i]?.PatchMethod?.Module?.Assembly;
                    if (offender != null) ScannerSuppressionRegistry.RecordViolation(offender, kind, original);
                }
            }
        }

        private static bool StripSuppressedPatches(MethodBase declared, PatchInfo info)
        {
            bool nuclear = NuclearModeBoundary.Active;
            // Outside Nuclear Mode, scope suppression strictly to protected infrastructure and runtime/patching hubs;
            // inside Nuclear Mode, strip ALL non-whitelisted Harmony patches across every target method.
            if (!nuclear && !IsProtectedInfrastructureDestination(declared)) return false;
            bool stripped = false;
            info.prefixes = FilterSuppressed(declared, info.prefixes, nuclear, ref stripped);
            info.postfixes = FilterSuppressed(declared, info.postfixes, nuclear, ref stripped);
            info.transpilers = FilterSuppressed(declared, info.transpilers, nuclear, ref stripped);
            info.finalizers = FilterSuppressed(declared, info.finalizers, nuclear, ref stripped);
            info.innerprefixes = FilterSuppressed(declared, info.innerprefixes, nuclear, ref stripped);
            info.innerpostfixes = FilterSuppressed(declared, info.innerpostfixes, nuclear, ref stripped);
            info.innerfinalizers = FilterSuppressed(declared, info.innerfinalizers, nuclear, ref stripped);
            return stripped;
        }

        private static Patch[] FilterSuppressed(MethodBase original, Patch[] incoming, bool nuclear, ref bool stripped)
        {
            if (incoming == null || incoming.Length == 0) return incoming;
            List<Patch> kept = null;
            for (int i = 0; i < incoming.Length; i++)
            {
                Patch patch = incoming[i];
                Assembly ownerAsm = patch?.PatchMethod?.Module?.Assembly;
                bool nuclearBlock = nuclear && ownerAsm != null && !NuclearModeBoundary.IsWhitelistedAssembly(ownerAsm);
                bool suppressBlock = !nuclearBlock && ownerAsm != null && ScannerSuppressionRegistry.IsSuppressed(ownerAsm)
                    && (original?.Module.Assembly != ownerAsm || IsProtectedInfrastructureDestination(MethodIdentity.Declaration(original)));
                if (nuclearBlock || suppressBlock)
                {
                    if (kept == null)
                    {
                        kept = new List<Patch>(incoming.Length - 1);
                        for (int k = 0; k < i; k++) kept.Add(incoming[k]);
                    }
                    stripped = true;
                    Rejected++;
                    ScannerSuppressionRegistry.RecordSuppressedOperation(ownerAsm, nuclearBlock ? "NuclearHarmonyBlock" : "HarmonyPatch", original);
                    Note(original, patch, nuclearBlock ? "nuclear-block" : "suppress");
                }
                else if (kept != null)
                {
                    kept.Add(patch);
                }
            }
            return kept == null ? incoming : kept.ToArray();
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
            anchoredTranspilers.Clear();
            foreach (Patch[][] groups in anchors.Values)
            {
                if (groups == null || groups.Length <= 2 || groups[2] == null) continue;
                for (int i = 0; i < groups[2].Length; i++)
                    if (groups[2][i]?.PatchMethod != null) anchoredTranspilers.TryAdd(groups[2][i].PatchMethod, 0);
            }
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
                        && !merged.Any(p => p.PatchMethod == patch.PatchMethod && p.owner == patch.owner))
                    {
                        merged.Add(Clone(patch));
                        if (i == 2 && patch.PatchMethod != null) anchoredTranspilers.TryAdd(patch.PatchMethod, 0);
                    }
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
                {
                    Rejected++;
                    Note(original, patch, "reject");
                    Assembly offender = patch?.PatchMethod?.Module?.Assembly;
                    if (offender != null) ScannerSuppressionRegistry.RecordViolation(offender, TamperKind.PatchRejected, original);
                    continue;
                }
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
            bool owned = GeneratedIntegrity.Owns(original) || integrityEntries.Contains(original) || protectedHubs.ContainsKey(original);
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
