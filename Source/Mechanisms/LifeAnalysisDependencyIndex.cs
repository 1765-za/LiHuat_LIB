using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeAnalysisDependencyIndex
    {
        // A method usually belongs to only a few roots. Keep those inline and reuse vacated
        // slots in the same order as HashSet so invalidation order survives remove/add cycles.
        private sealed class Owners
        {
            private const int Capacity = 6;
            [InlineArray(Capacity)] private struct Keys { private LifeAnalysisKey first; }
            [InlineArray(Capacity)] private struct Holes { private byte first; }
            private Keys keys;
            private Holes free;
            private int length, holes;
            private HashSet<LifeAnalysisKey> shared;

            internal void Add(LifeAnalysisKey key)
            {
                if (shared != null) { shared.Add(key); return; }
                if (holes != 0) { keys[free[--holes]] = key; return; }
                if (length < Capacity) { keys[length++] = key; return; }
                shared = new HashSet<LifeAnalysisKey>(Capacity + 1);
                for (int i = 0; i < Capacity; i++) shared.Add(keys[i]);
                keys = default;
                shared.Add(key);
            }

            internal bool RemoveAndIsEmpty(LifeAnalysisKey key)
            {
                if (shared != null) { shared.Remove(key); return shared.Count == 0; }
                for (int i = 0; i < length; i++)
                {
                    if (!keys[i].Equals(key)) continue;
                    keys[i] = default;
                    free[holes++] = (byte)i;
                    return holes == length;
                }
                throw new InvalidOperationException("Analysis dependency index is inconsistent.");
            }

            internal LifeAnalysisKey[] Snapshot()
            {
                if (shared != null) return shared.ToArray();
                var result = new LifeAnalysisKey[length - holes];
                for (int i = 0, next = 0; i < length; i++)
                    if (keys[i].Root != null) result[next++] = keys[i];
                return result;
            }
        }

        private readonly Dictionary<LifeAnalysisKey, HashSet<MethodInfo>> byRoot = new Dictionary<LifeAnalysisKey, HashSet<MethodInfo>>();
        private readonly Dictionary<MethodInfo, Owners> byMethod = new();
        internal int Edges { get; private set; }

        internal LifeAnalysisKey[] Roots(MethodInfo method) => byMethod.TryGetValue(MethodIdentity.Declaration(method), out Owners roots)
            ? roots.Snapshot() : Array.Empty<LifeAnalysisKey>();

        internal IReadOnlySet<MethodInfo> Replace(LifeAnalysisKey root, IEnumerable<MethodInfo> methods)
        {
            if (methods is MethodInfo[] array) return ReplaceDeclared(root, array);
            var current = new HashSet<MethodInfo>();
            foreach (MethodInfo method in methods) current.Add(MethodIdentity.Declaration(method));
            return ReplaceCore(root, current);
        }

        internal IReadOnlySet<MethodInfo> ReplaceDeclared(LifeAnalysisKey root, MethodInfo[] methods)
        {
            var current = new HashSet<MethodInfo>(methods.Length);
            for (int i = 0; i < methods.Length; i++) current.Add(MethodIdentity.Declaration(methods[i]));
            return ReplaceCore(root, current);
        }

        private IReadOnlySet<MethodInfo> ReplaceCore(LifeAnalysisKey root, HashSet<MethodInfo> current)
        {
            if (byRoot.TryGetValue(root, out HashSet<MethodInfo> previous))
                foreach (MethodInfo method in previous)
                {
                    if (current.Contains(method)) continue;
                    if (byMethod[method].RemoveAndIsEmpty(root)) byMethod.Remove(method);
                    Edges--;
                }
            foreach (MethodInfo method in current)
            {
                if (previous != null && previous.Contains(method)) continue;
                ref var owners = ref CollectionsMarshal.GetValueRefOrAddDefault(byMethod, method, out bool found);
                if (!found) owners = new Owners();
                owners.Add(root);
                Edges++;
            }
            if (current.Count == 0) byRoot.Remove(root); else byRoot[root] = current;
            return current;
        }

        internal bool IsCurrent(LifeAnalysisKey root, IReadOnlySet<MethodInfo> registered)
            => byRoot.TryGetValue(root, out HashSet<MethodInfo> current)
                ? ReferenceEquals(current, registered) : registered.Count == 0;
    }
}
