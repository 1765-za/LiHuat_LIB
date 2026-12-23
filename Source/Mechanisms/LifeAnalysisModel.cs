using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Configuration;

namespace LihuatLib.Mechanisms
{
    internal enum LifeAnalysisKind { Type, Counter, Callback, Retirement, Regeneration, Reconstruction, Availability }

    internal readonly struct LifeAnalysisKey : IEquatable<LifeAnalysisKey>
    {
        public readonly LifeAnalysisKind Kind;
        public readonly MemberInfo Root;
        public LifeAnalysisKey(LifeAnalysisKind kind, MemberInfo root)
        { Kind = kind; Root = root is MethodInfo method ? MethodIdentity.Declaration(method) : root; }
        public Type Type => Root as Type ?? Root.DeclaringType;
        public bool Equals(LifeAnalysisKey other) => Kind == other.Kind && Equals(Root, other.Root);
        public override bool Equals(object value) => value is LifeAnalysisKey other && Equals(other);
        public override int GetHashCode() => unchecked(Root.GetHashCode() * 31 + (int)Kind);
        public override string ToString()
        {
            string suffix = Root is MethodInfo method && method.IsGenericMethod
                ? ":" + string.Join(";", method.GetGenericArguments().Select(t => t.AssemblyQualifiedName)) : string.Empty;
            return $"{Kind}:{Root.Module.ModuleVersionId}:{Root.MetadataToken}:{Type.AssemblyQualifiedName}{suffix}";
        }
    }

    internal sealed class LifeMethodSnapshot
    {
        public readonly byte[] Body;
        public readonly Type[] Locals;
        private List<CodeInstruction> decoded;
        private bool decodedReady;
        private LifeControlFlow controlFlow;
        public LifeMethodSnapshot(byte[] body, Type[] locals)
        {
            Body = body; Locals = locals;
        }
        public bool Matches(LifeMethodSnapshot other) => ReferenceEquals(this, other) || Matches(other.Body, other.Locals);
        internal bool Matches(byte[] body, Type[] locals) => (Body == null) == (body == null)
            && Body.AsSpan().SequenceEqual(body) && Locals.AsSpan().SequenceEqual(locals);
        internal List<CodeInstruction> Code(MethodInfo method)
        {
            lock (this)
            {
                // Analysis consumers read these instructions; patch emitters own separate instruction lists.
                if (!decodedReady) { decoded = LifeIlReader.Decode(method, Body); decodedReady = true; }
                return decoded;
            }
        }

        internal LifeControlFlow ControlFlow(List<CodeInstruction> code)
        {
            lock (this)
            {
                if (controlFlow != null) return controlFlow;
                var flow = new LifeControlFlow(code, AnalysisScanner.Lab);
                if (flow.StorageBytes() <= 256 + Body.LongLength * 64) controlFlow = flow;
                return flow;
            }
        }
    }

    internal sealed class LifeAnalysisResult
    {
        public LifeDependency[] Dependencies = Array.Empty<LifeDependency>();
        public LifeExecutionSite[] Sites = Array.Empty<LifeExecutionSite>();
        public LifeDeferredSite[] Deferred = Array.Empty<LifeDeferredSite>();
        public RegenerationSupplySite[] Supplies = Array.Empty<RegenerationSupplySite>();
        public MethodInfo[] Methods = Array.Empty<MethodInfo>();
        public KeyValuePair<MethodInfo, bool>[] Availability = Array.Empty<KeyValuePair<MethodInfo, bool>>();
        public bool Reconstruction;
        public bool CacheUnavailable;
        public int Unreadable, Limited, Retirement, Regeneration;
        public bool FromCache;
    }

    internal sealed class LifeAnalysisWork
    {
        public readonly LifeAnalysisKey Key;
        public readonly MethodInfo[] Roots;
        public readonly int Generation;
        public readonly Dictionary<MethodInfo, LifeMethodSnapshot> Inputs = new Dictionary<MethodInfo, LifeMethodSnapshot>();
        public readonly HashSet<MethodInfo> Missing = new HashSet<MethodInfo>();
        public readonly HashSet<MethodInfo> Reads = new HashSet<MethodInfo>();
        public LifeAnalysisArtifact Cached;
        public bool CacheChecked;
        public bool Running;
        internal LifeMethodAnalysis ActiveAnalysis;
        private readonly LifeAnalysisSnapshots snapshots;
        private readonly Core.InfrastructureAssemblies.TrustObservation trust = new();
        private readonly bool useControlFlow;
        private LifeIlReader reader;
        private LifeAnalysisTraversal traversal;
        private RegenerationAnalysis regeneration;
        public LifeAnalysisWork(LifeAnalysisKey key, int generation, bool cacheOnly = false, LifeAnalysisSnapshots snapshots = null)
        {
            Key = key; Generation = generation; this.snapshots = snapshots;
            useControlFlow = LibraryMod.ActiveScanner != AnalysisScanner.Normal;
            if (cacheOnly) { Roots = Array.Empty<MethodInfo>(); return; }
            if (key.Root is MethodInfo method) Roots = new[] { method };
            else
            {
                var methods = new List<MethodInfo>();
                using (Core.InfrastructureAssemblies.Observe(trust))
                {
                    for (Type cursor = key.Type; LifeResourceEvidence.IsCustom(cursor); cursor = cursor.BaseType)
                        methods.AddRange(LifeDiscoveryMetadata.Methods(cursor, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                            .Where(LifeIlReader.HasMetadataBody));
                }
                Roots = methods.ToArray();
            }
            Missing.UnionWith(Roots);
        }
        internal bool Available(MethodInfo method)
        {
            method = MethodIdentity.Declaration(method);
            Reads.Add(method);
            if (Inputs.ContainsKey(method)) return true;
            LifeMethodSnapshot shared = snapshots?.Find(method);
            if (shared != null) { Inputs.Add(method, shared); return true; }
            Missing.Add(method); return false;
        }
        public byte[] Read(MethodInfo method)
        {
            method = MethodIdentity.Declaration(method);
            return Available(method) ? Inputs[method].Body : null;
        }
        private List<CodeInstruction> Code(MethodInfo method)
        {
            method = MethodIdentity.Declaration(method);
            return Available(method) ? Inputs[method].Code(method) : null;
        }

        private LifeControlFlow ControlFlow(MethodInfo method, List<CodeInstruction> code)
            => Inputs[MethodIdentity.Declaration(method)].ControlFlow(code);
        public Type[] Locals(MethodInfo method) => Inputs.TryGetValue(MethodIdentity.Declaration(method), out LifeMethodSnapshot input) ? input.Locals : Type.EmptyTypes;
        public LifeAnalysisArtifact Analyze()
        {
            using (Core.InfrastructureAssemblies.Observe(trust))
                return AnalyzeCore();
        }
        private LifeAnalysisArtifact AnalyzeCore()
        {
            reader ??= new LifeIlReader(Read, Locals, Code, useControlFlow ? ControlFlow : null);
            Missing.Clear();
            if (Key.Kind == LifeAnalysisKind.Reconstruction)
            {
                var code = reader.Read((MethodInfo)Key.Root);
                return Artifact(new LifeAnalysisResult { Reconstruction = code != null && code.Any(line =>
                    line.operand is MethodInfo call && call.DeclaringType == typeof(Verse.Scribe_Deep)
                    && call.Name == nameof(Verse.Scribe_Deep.Look)) }, reader);
            }
            if (Key.Kind == LifeAnalysisKind.Regeneration)
            {
                regeneration ??= new RegenerationAnalysis(reader);
                int evidence = (int)regeneration.Inspect((MethodInfo)Key.Root, Available);
                var result = new LifeAnalysisResult { Regeneration = evidence, Unreadable = regeneration.Unreadable };
                if (RegenerationAnalysis.Proven((RegenerationEvidence)evidence, true))
                    result.Supplies = new RegenerationSupplyAnalysis(reader).Find(regeneration.Visited);
                return Artifact(result, reader);
            }
            if (Key.Kind == LifeAnalysisKind.Retirement && Key.Root is MethodInfo retirementRoot
                && NativePePrescan.TryGetVerifiedModuleCached(retirementRoot.Module.Assembly, out NativePeModule pe)
                && pe.TryGetMethod(retirementRoot.MetadataToken, out PeMethodRecord peRecord)
                && peRecord.Flags == 0
                && !RuntimeDynamicVerification.IsMethodMutated(retirementRoot)
                && Available(retirementRoot)
                && Inputs.TryGetValue(retirementRoot, out LifeMethodSnapshot rootSnapshot)
                && rootSnapshot.Body != null
                && (uint)rootSnapshot.Body.Length == peRecord.IlSize
                && RuntimeDynamicVerification.Fnv1a64(rootSnapshot.Body) == peRecord.IlHash64)
            {
                NativePePrescan.RecordPrunedNoEffect();
                return Artifact(new LifeAnalysisResult { Retirement = 0 }, reader);
            }
            traversal ??= new LifeAnalysisTraversal(Roots);
            traversal.Resume(this, reader);
            if (Missing.Count > 0) return Artifact(new LifeAnalysisResult(), reader);
            if (Key.Kind == LifeAnalysisKind.Retirement)
            {
                var retirement = new LifeRetirementAnalysis(reader);
                int effect = retirement.Inspect((MethodInfo)Key.Root);
                return Artifact(new LifeAnalysisResult { Retirement = effect, Unreadable = retirement.Unreadable,
                    Limited = (effect & (int)LifeRetirementEffect.Unknown) == 0 ? 0 : 1 }, reader);
            }
            var analysis = new LifeMethodAnalysis(Key.Type, reader);
            ActiveAnalysis = analysis;
            foreach (MethodInfo method in Roots) analysis.Inspect(method, Key.Kind == LifeAnalysisKind.Callback);
            return Artifact(new LifeAnalysisResult { Dependencies = analysis.Dependencies.ToArray(), Sites = analysis.ExecutionSites.ToArray(),
                Deferred = analysis.DeferredSites.ToArray(), Methods = analysis.ReadMethods.ToArray(),
                Unreadable = analysis.Unreadable, Limited = analysis.Limited }, reader);
        }
        private LifeAnalysisArtifact Artifact(LifeAnalysisResult result, LifeIlReader reader)
        {
            if (reader.Unavailable.Count > 0)
            {
                result.Unreadable = Math.Max(result.Unreadable, reader.Unavailable.Count);
                result.Limited = Math.Max(1, result.Limited);
            }
            bool persistable = Missing.Count == 0 && reader.Unavailable.Count == 0 && !trust.Inconsistent;
            IReadOnlyDictionary<Assembly, bool> observedTrust = persistable && trust.Observed.Count > 0
                ? new Dictionary<Assembly, bool>(trust.Observed) : null;
            return new LifeAnalysisArtifact(result, UsedInputs(), persistable, observedTrust)
            { Unavailable = reader.Unavailable.Count == 0 ? null : reader.Unavailable };
        }
        private Dictionary<MethodInfo, LifeMethodSnapshot> UsedInputs()
        {
            var used = new Dictionary<MethodInfo, LifeMethodSnapshot>(Math.Min(Reads.Count, Inputs.Count));
            foreach (MethodInfo method in Reads)
                if (Inputs.TryGetValue(method, out var snapshot)) used.Add(method, snapshot);
            return used;
        }
    }
}
