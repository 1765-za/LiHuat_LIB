using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using LihuatLib.Configuration;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeCallGraphBuilder
    {
        internal const int MethodLimit = 32768;
        internal const int IlByteLimit = 16 * 1024 * 1024;
        private readonly Assembly assembly;
        private readonly AnalysisScanner scanner;
        private bool missingMetadata;
        internal LifeCallGraphBuilder(Assembly assembly) : this(assembly, LibraryMod.ActiveScanner) { }
        internal LifeCallGraphBuilder(Assembly assembly, AnalysisScanner scanner)
        { this.assembly = assembly; this.scanner = scanner; }
        internal LifeCallGraphAssembly Result { get; private set; }
        internal IEnumerable<object> Build(Func<bool> stopped)
        {
            long revision = RuntimeDynamicVerification.AssemblyRevision(assembly);
            if (scanner == AnalysisScanner.Native
                && NativePePrescan.TryAcquireVerifiedModule(assembly, out NativePeModule peModule) && !peModule.Limited)
            {
                foreach (object step in BuildFromNativePe(peModule, revision, stopped)) yield return step;
                yield break;
            }
            foreach (object step in BuildManaged(revision, stopped)) yield return step;
        }

        private IEnumerable<object> BuildManaged(long revision, Func<bool> stopped)
        {
            var reader = new LifeIlReader();
            var calls = new LifeCallGraphReader();
            LifeCallGraphReader.ScanCalls scan = scanner == AnalysisScanner.Normal ? calls.ScanNormal : calls.Scan;
            var outgoing = new Dictionary<MethodInfo, LifeCallEdge[]>();
            var targets = new Dictionary<MethodInfo, LifeCallKind>();
            int methods = MethodLimit, bytes = IlByteLimit, indirect = 0;
            bool limited = false;
            bool budgetLimited = false;
            long slice = Stopwatch.GetTimestamp();
            foreach (MethodInfo method in Methods(stopped))
            {
                if (stopped()) yield break;
                byte[] body = reader.ReadBody(method);
                if (--methods < 0 || (bytes -= body?.Length ?? 0) < 0) { limited = budgetLimited = true; break; }
                if (!scan(method, body, targets, out int unresolved)) { limited = true; continue; }
                indirect += unresolved;
                var edges = new LifeCallEdge[targets.Count]; int index = 0;
                foreach (var target in targets) edges[index++] = new LifeCallEdge(method, target.Key, target.Value);
                outgoing.Add(NativeIlGuards.Definition(method), edges);
                if (Stopwatch.GetElapsedTime(slice).TotalMilliseconds >= 4)
                { yield return null; slice = Stopwatch.GetTimestamp(); }
            }
            if (!stopped()) Result = new LifeCallGraphAssembly(assembly, outgoing,
                limited || missingMetadata || calls.Limited, indirect, budgetLimited, revision);
        }

        private IEnumerable<object> BuildFromNativePe(NativePeModule peModule, long revision, Func<bool> stopped)
        {
            LifeIlReader fallbackReader = null;
            LifeCallGraphReader fallbackCalls = null;
            LifeCallGraphReader.ScanCalls fallbackScan = null;
            var outgoing = new Dictionary<MethodInfo, LifeCallEdge[]>(Math.Min(peModule.Methods.Length, MethodLimit));
            var targets = new Dictionary<MethodInfo, LifeCallKind>();
            var tokenCache = new Dictionary<int, (MethodInfo Target, bool Failed)>();
            Module manifestModule = assembly.ManifestModule;
            int methods = MethodLimit, bytes = IlByteLimit, indirect = 0;
            bool limited = false;
            bool budgetLimited = false;
            long slice = Stopwatch.GetTimestamp();
            foreach (MethodInfo method in Methods(stopped))
            {
                if (stopped()) yield break;
                PeMethodRecord rec = default;
                bool usePe = method.Module == manifestModule
                    && peModule.TryGetMethod(method.MetadataToken, out rec)
                    && (rec.Flags & (uint)PeMethodFlags.EdgesTruncated) == 0
                    && RuntimeDynamicVerification.VerifyMethodAgainstPe(method, in rec);
                if (!usePe)
                {
                    fallbackReader ??= new LifeIlReader();
                    fallbackCalls ??= new LifeCallGraphReader();
                    fallbackScan ??= fallbackCalls.Scan;
                    byte[] body = RuntimeDynamicVerification.IsMethodMutated(method)
                        ? fallbackReader.ReadEffectiveBody(method)
                        : fallbackReader.ReadBody(method);
                    if (--methods < 0 || (bytes -= body?.Length ?? 0) < 0) { limited = budgetLimited = true; break; }
                    if (!fallbackScan(method, body, targets, out int unresolved)) { limited = true; continue; }
                    indirect += unresolved;
                }
                else
                {
                    if (--methods < 0 || (bytes -= (int)rec.IlSize) < 0) { limited = budgetLimited = true; break; }
                    if ((rec.Flags & (uint)PeMethodFlags.InvalidIl) != 0) { limited = true; continue; }
                    targets.Clear();
                    indirect += (int)rec.IndirectCalls;
                    if (rec.EdgeCount > 0)
                    {
                        Type[] typeArgs = method.DeclaringType?.IsGenericType == true ? method.DeclaringType.GetGenericArguments() : null;
                        Type[] methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
                        bool genericContext = typeArgs != null || methodArgs != null;
                        uint end = rec.EdgeStart + rec.EdgeCount;
                        for (uint e = rec.EdgeStart; e < end; e++)
                        {
                            PeCallEdgeRecord edge = peModule.Edges[e];
                            int token = unchecked((int)edge.TargetToken);
                            MethodInfo resolved;
                            if (!genericContext)
                            {
                                if (!tokenCache.TryGetValue(token, out var cached))
                                {
                                    cached = ResolveToken(manifestModule, token, null, null);
                                    tokenCache[token] = cached;
                                }
                                if (cached.Failed) limited = true;
                                resolved = cached.Target;
                            }
                            else
                            {
                                var current = ResolveToken(manifestModule, token, typeArgs, methodArgs);
                                if (current.Failed) limited = true;
                                resolved = current.Target;
                            }
                            if (resolved == null) continue;
                            LifeCallKind kind = (LifeCallKind)edge.CallKind;
                            targets.TryGetValue(resolved, out LifeCallKind previous);
                            targets[resolved] = previous | kind;
                        }
                    }
                }
                var edges = targets.Count == 0 ? Array.Empty<LifeCallEdge>() : new LifeCallEdge[targets.Count];
                int index = 0;
                foreach (var target in targets) edges[index++] = new LifeCallEdge(method, target.Key, target.Value);
                outgoing.Add(NativeIlGuards.Definition(method), edges);
                if (Stopwatch.GetElapsedTime(slice).TotalMilliseconds >= 4)
                { yield return null; slice = Stopwatch.GetTimestamp(); }
            }
            if (!stopped()) Result = new LifeCallGraphAssembly(assembly, outgoing,
                limited || peModule.Limited || missingMetadata || (fallbackCalls?.Limited ?? false), indirect, budgetLimited, revision);
        }

        private static (MethodInfo Target, bool Failed) ResolveToken(Module module, int token, Type[] types, Type[] arguments)
        {
            try
            {
                MethodBase resolved = module.ResolveMethod(token, types, arguments);
                return resolved is MethodInfo info ? (NativeIlGuards.Definition(info), false) : (null, false);
            }
            catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error) || error is ArgumentException)
            {
                return (null, true);
            }
        }

        private IEnumerable<MethodInfo> Methods(Func<bool> stopped)
        {
            var generic = new List<MethodInfo>();
            Action markUnavailable = () => missingMetadata = true;
            foreach (Type type in StartupMetadataIndex.Types(assembly, markUnavailable))
            {
                if (stopped()) yield break;
                if (type == null) { markUnavailable(); continue; }
                foreach (MethodInfo method in StartupMetadataIndex.DeclaredMethods(type, markUnavailable))
                {
                    if (!LifeIlReader.HasMetadataBody(method)) continue;
                    if (GenericMethodIdentity.Applies(method)) generic.Add(method);
                    else yield return method;
                }
            }
            // Additional definitions must not displace the ordinary methods covered by the existing scan budget.
            foreach (MethodInfo method in generic) { if (stopped()) yield break; yield return method; }
        }
    }
}
