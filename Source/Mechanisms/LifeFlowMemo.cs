using System;
using System.Collections.Generic;
using System.Linq;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeFlowMemo : IEquatable<LifeFlowMemo>
    {
        private readonly int position;
        private readonly LifeFlowValue[] values;
        private readonly int[] localIndices;
        private readonly long[] guardLocations;
        private readonly Dictionary<LifeObjectPath, LifeFlowValue> captures;
        private readonly int hash;
        public LifeFlowMemo(int position, IReadOnlyList<LifeFlowValue> stack, Dictionary<int, LifeFlowValue> locals,
            IReadOnlyCollection<int> live, IReadOnlyList<LifeFlowState.Guard> guards,
            Dictionary<LifeObjectPath, LifeFlowValue> captures = null)
        {
            this.position = position;
            this.captures = LifeClosureFlow.Copy(captures);
            int localCount = 0;
            if (locals.Count > 0 && live.Count > 0)
            {
                foreach (int i in live) if (locals.ContainsKey(i)) localCount++;
            }
            if (localCount == 0) localIndices = Array.Empty<int>();
            else
            {
                localIndices = new int[localCount];
                int idx = 0;
                foreach (int i in live) if (locals.ContainsKey(i)) localIndices[idx++] = i;
                if (localCount > 1) Array.Sort(localIndices);
            }
            int guardCount = guards?.Count ?? 0;
            guardLocations = guardCount == 0 ? Array.Empty<long>() : new long[guardCount];
            values = new LifeFlowValue[stack.Count + localCount + guardCount];
            int pos = 0;
            for (int i = 0; i < stack.Count; i++) values[pos++] = stack[i];
            for (int i = 0; i < localCount; i++) values[pos++] = locals[localIndices[i]];
            for (int i = 0; i < guardCount; i++)
            {
                LifeFlowState.Guard g = guards[i];
                guardLocations[i] = ((long)g.Start << 32) | (uint)g.End;
                values[pos++] = g.Condition;
            }
            int code = position;
            for (int i = 0; i < localIndices.Length; i++) code = unchecked(code * 31 + localIndices[i]);
            for (int i = 0; i < guardLocations.Length; i++) code = unchecked(code * 31 + guardLocations[i].GetHashCode());
            for (int i = 0; i < values.Length; i++) code = unchecked(code * 31 + values[i].ShapeHash);
            if (captures != null) foreach (var pair in captures) code ^= unchecked(pair.Key.GetHashCode() * 31 + pair.Value.ShapeHash);
            hash = code;
        }
        public LifeFlowMemo(int position, IReadOnlyList<LifeFlowValue> args, LifeFlowValue inherited,
            Dictionary<LifeObjectPath, LifeFlowValue> captures = null)
        {
            this.position = position;
            this.captures = LifeClosureFlow.Copy(captures);
            localIndices = Array.Empty<int>();
            guardLocations = new long[] { 0 };
            values = new LifeFlowValue[args.Count + 1];
            for (int i = 0; i < args.Count; i++) values[i] = args[i];
            values[args.Count] = inherited;
            int code = unchecked(position * 31);
            for (int i = 0; i < values.Length; i++) code = unchecked(code * 31 + values[i].ShapeHash);
            if (captures != null) foreach (var pair in captures) code ^= unchecked(pair.Key.GetHashCode() * 31 + pair.Value.ShapeHash);
            hash = code;
        }
        public bool Equals(LifeFlowMemo other)
        {
            if (other == null || position != other.position || hash != other.hash || values.Length != other.values.Length
                || !localIndices.SequenceEqual(other.localIndices) || !guardLocations.SequenceEqual(other.guardLocations)) return false;
            for (int i = 0; i < values.Length; i++) if (!LifeFlowValue.Same(values[i], other.values[i])) return false;
            if ((captures?.Count ?? 0) != (other.captures?.Count ?? 0)) return false;
            if (captures != null) foreach (var pair in captures)
                if (!other.captures.TryGetValue(pair.Key, out LifeFlowValue value) || !LifeFlowValue.Same(pair.Value, value)) return false;
            return true;
        }
        public override bool Equals(object obj) => Equals(obj as LifeFlowMemo);
        public override int GetHashCode() => hash;
    }
}
