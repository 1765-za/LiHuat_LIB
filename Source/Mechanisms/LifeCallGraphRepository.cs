using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeCallGraphRepository
    {
        internal const int MethodLimit = 1048576;
        internal const int EdgeLimit = 4194304;
        private readonly object sync = new();
        private readonly Dictionary<Assembly, LifeCallGraphAssembly> assemblies = new();
        private readonly Dictionary<Assembly, long> invalidatedRevisions = new();
        private readonly Dictionary<Assembly, long> analyzedRevisions = new();
        private readonly HashSet<Assembly> limited = new();
        private readonly HashSet<Assembly> budgetLimited = new();
        private readonly Dictionary<MethodInfo, List<LifeCallGraphAssembly>> incoming = new();
        private int methods, edges, indirect, demands;
        internal int AssemblyCount { get { lock (sync) return assemblies.Count; } }
        internal int MethodCount { get { lock (sync) return methods; } }
        internal int EdgeCount { get { lock (sync) return edges; } }
        internal int LimitedCount { get { lock (sync) return limited.Count; } }
        internal int BudgetLimitedCount { get { lock (sync) return budgetLimited.Count; } }
        internal int IndirectCount { get { lock (sync) return indirect; } }
        internal int DemandBuilds { get { lock (sync) return demands; } }

        private long RequiredRevisionLocked(Assembly assembly)
        {
            long current = RuntimeDynamicVerification.AssemblyRevision(assembly);
            return invalidatedRevisions.TryGetValue(assembly, out long floor) && floor > current ? floor : current;
        }

        private bool IsCurrentLocked(LifeCallGraphAssembly graph)
            => graph != null && graph.Revision >= RequiredRevisionLocked(graph.Assembly);

        internal bool Analyzed(Assembly assembly)
        {
            if (assembly == null) return false;
            lock (sync)
                return analyzedRevisions.TryGetValue(assembly, out long revision) && revision >= RequiredRevisionLocked(assembly);
        }

        internal LifeCallGraphAssembly Find(Assembly assembly)
        {
            if (assembly == null) return null;
            lock (sync)
            {
                return assemblies.TryGetValue(assembly, out LifeCallGraphAssembly graph) && IsCurrentLocked(graph)
                    ? graph : null;
            }
        }

        internal LifeCallGraphCoverage[] Coverage()
        {
            lock (sync) return assemblies.Values.Select(graph => new LifeCallGraphCoverage(graph.Assembly.GetName().Name,
                graph.MethodCount, graph.Edges, graph.Limited, graph.IndirectCalls)).OrderBy(value => value.Assembly, StringComparer.Ordinal).ToArray();
        }

        internal bool Publish(LifeCallGraphAssembly graph)
        {
            if (graph == null) return false;
            lock (sync)
            {
                long required = RequiredRevisionLocked(graph.Assembly);
                if (graph.Revision < required) return false;
                if (assemblies.TryGetValue(graph.Assembly, out LifeCallGraphAssembly existing))
                {
                    if (existing.Revision >= graph.Revision && IsCurrentLocked(existing)) return true;
                    RemovePublishedLocked(graph.Assembly);
                }
                analyzedRevisions[graph.Assembly] = graph.Revision;
                if (graph.BudgetLimited) budgetLimited.Add(graph.Assembly);
                if (methods + graph.MethodCount > MethodLimit || edges + graph.Edges > EdgeLimit)
                { limited.Add(graph.Assembly); budgetLimited.Add(graph.Assembly); return true; }
                assemblies.Add(graph.Assembly, graph);
                methods += graph.MethodCount; edges += graph.Edges; indirect += graph.IndirectCalls;
                if (graph.Limited) limited.Add(graph.Assembly);
                foreach (MethodInfo target in graph.IncomingTargets())
                {
                    if (!incoming.TryGetValue(target, out var sources)) incoming.Add(target, sources = new());
                    sources.Add(graph);
                }
                return true;
            }
        }

        internal bool Invalidate(Assembly assembly) => Invalidate(assembly, RuntimeDynamicVerification.AssemblyRevision(assembly));

        internal bool Invalidate(Assembly assembly, long revision)
        {
            if (assembly == null) return false;
            lock (sync)
            {
                long floor = Math.Max(revision, RuntimeDynamicVerification.AssemblyRevision(assembly));
                if (invalidatedRevisions.TryGetValue(assembly, out long previousFloor))
                    floor = Math.Max(floor, previousFloor);
                invalidatedRevisions[assembly] = floor;
                if (analyzedRevisions.TryGetValue(assembly, out long analyzed) && analyzed >= floor) return false;
                return RemovePublishedLocked(assembly);
            }
        }

        private bool RemovePublishedLocked(Assembly assembly)
        {
            analyzedRevisions.Remove(assembly);
            limited.Remove(assembly);
            budgetLimited.Remove(assembly);
            if (!assemblies.Remove(assembly, out LifeCallGraphAssembly previous)) return false;
            methods = Math.Max(0, methods - previous.MethodCount);
            edges = Math.Max(0, edges - previous.Edges);
            indirect = Math.Max(0, indirect - previous.IndirectCalls);
            foreach (MethodInfo target in previous.IncomingTargets())
            {
                if (!incoming.TryGetValue(target, out var sources)) continue;
                sources.Remove(previous);
                if (sources.Count == 0) incoming.Remove(target);
            }
            return true;
        }

        internal LifeCallGraphAssembly Require(Assembly assembly)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (Find(assembly) is LifeCallGraphAssembly known) return known;
                Core.LibraryCapabilities.RequirePublicationThread();
                var builder = new LifeCallGraphBuilder(assembly);
                foreach (object step in builder.Build(() => false)) { }
                lock (sync) demands++;
                if (builder.Result is LifeCallGraphAssembly graph && Publish(graph)
                    && graph.Revision == RuntimeDynamicVerification.AssemblyRevision(assembly)) return graph;
            }
            return Find(assembly) ?? new LifeCallGraphAssembly(assembly, new Dictionary<MethodInfo, LifeCallEdge[]>(),
                limited: true, indirectCalls: 0, revision: RuntimeDynamicVerification.AssemblyRevision(assembly));
        }

        internal LifeCallEdge[] Callers(MethodInfo method)
        {
            if (method == null) return Array.Empty<LifeCallEdge>();
            method = NativeIlGuards.Definition(method);
            lock (sync)
            {
                if (!incoming.TryGetValue(method, out var sources)) return Array.Empty<LifeCallEdge>();
                var result = new List<LifeCallEdge>();
                foreach (LifeCallGraphAssembly source in sources)
                    if (IsCurrentLocked(source)) source.AppendCallers(method, result);
                return result.ToArray();
            }
        }
        internal LifeCallEdge[] Callees(MethodInfo method)
        {
            if (method == null) return Array.Empty<LifeCallEdge>();
            lock (sync) return assemblies.TryGetValue(method.Module.Assembly, out var assembly) && IsCurrentLocked(assembly)
                ? assembly.Callees(NativeIlGuards.Definition(method)) : Array.Empty<LifeCallEdge>();
        }
        internal MethodInfo[] FindPath(MethodInfo source, MethodInfo target, int maximumDepth)
        {
            if (source == null || target == null) return Array.Empty<MethodInfo>();
            source = NativeIlGuards.Definition(source); target = NativeIlGuards.Definition(target);
            lock (sync)
                if (!assemblies.TryGetValue(source.Module.Assembly, out var assembly) || !IsCurrentLocked(assembly) || !assembly.Contains(source))
                    return Array.Empty<MethodInfo>();
            var previous = new Dictionary<MethodInfo, MethodInfo> { [source] = null };
            var pending = new Queue<(MethodInfo Method, int Depth)>(); pending.Enqueue((source, 0));
            while (pending.Count > 0 && previous.Count <= MethodLimit)
            {
                var item = pending.Dequeue();
                if (item.Method == target)
                {
                    var path = new List<MethodInfo>();
                    for (MethodInfo method = target; method != null; method = previous[method]) path.Add(method);
                    path.Reverse(); return path.ToArray();
                }
                if (item.Depth >= maximumDepth) continue;
                LifeCallGraphAssembly graph;
                lock (sync) graph = assemblies.TryGetValue(item.Method.Module.Assembly, out var found) && IsCurrentLocked(found) ? found : null;
                graph?.VisitCallees(item.Method, item.Depth, previous, pending);
            }
            return Array.Empty<MethodInfo>();
        }
    }
}
