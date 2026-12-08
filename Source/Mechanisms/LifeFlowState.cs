using System;
using System.Collections.Generic;
using System.Linq;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeFlowState
    {
        internal sealed class Guard
        {
            public int Start;
            public int End;
            public LifeFlowValue Condition;
        }
        public int Position;
        public List<LifeFlowValue> Stack = new List<LifeFlowValue>();
        public Dictionary<int, LifeFlowValue> Locals = new Dictionary<int, LifeFlowValue>();
        public Dictionary<LifeObjectPath, LifeFlowValue> Captures;
        public List<Guard> Guards = new List<Guard>();
        private LifeFlowValue condition;
        private LifeFlowValue inherited;
        public LifeFlowState Fork(int position) => new LifeFlowState { Position = position, Stack = new List<LifeFlowValue>(Stack),
            Locals = new Dictionary<int, LifeFlowValue>(Locals), Captures = LifeClosureFlow.Copy(Captures),
            Guards = Guards.Count == 0 ? new List<Guard>() : new List<Guard>(Guards), condition = condition, inherited = inherited };
        internal void EndGuards(int position)
        {
            for (int i = Guards.Count - 1; i >= 0; i--)
                if (Guards[i].End == position) { Guards.RemoveAt(i); condition = null; }
        }
        internal void Branch(int start, int end, LifeFlowValue value)
        {
            for (int i = Guards.Count - 1; i >= 0; i--)
                if (Guards[i].Start == start) { Guards.RemoveAt(i); condition = null; }
            if (LibraryMod.UseDualNative)
            {
                if (!value.HasDependencies) return;
                value = value.DependencyProjection();
            }
            Guards.Add(new Guard { Start = start, End = end, Condition = value });
            condition = null;
        }
        internal LifeFlowValue Condition(LifeFlowValue parent)
        {
            if (Guards.Count == 0) return parent;
            if (condition == null || !ReferenceEquals(inherited, parent))
            {
                inherited = parent;
                var all = new LifeFlowValue[Guards.Count + 1];
                for (int i = 0; i < Guards.Count; i++) all[i] = Guards[i].Condition;
                all[Guards.Count] = parent;
                condition = LifeFlowValue.Dependencies(all);
            }
            return condition;
        }
        public LifeFlowValue Pop()
        {
            if (Stack.Count == 0) return LifeFlowValue.Empty;
            int last = Stack.Count - 1;
            LifeFlowValue value = Stack[last]; Stack.RemoveAt(last); return value;
        }
        internal static LifeFlowState Merge(LifeFlowState left, LifeFlowState right, IReadOnlyCollection<int> live)
        {
            int stackCount = Math.Max(left.Stack.Count, right.Stack.Count);
            var result = new LifeFlowState { Position = right.Position, Captures = LifeClosureFlow.Merge(left.Captures, right.Captures) };
            result.Stack.EnsureCapacity(stackCount);
            result.Locals.EnsureCapacity(Math.Min(live.Count, left.Locals.Count + right.Locals.Count));
            for (int i = 0; i < stackCount; i++)
                result.Stack.Add(LifeFlowValue.Merge(i < left.Stack.Count ? left.Stack[i] : LifeFlowValue.Empty,
                    i < right.Stack.Count ? right.Stack[i] : LifeFlowValue.Empty));
            foreach (int index in live)
            {
                left.Locals.TryGetValue(index, out LifeFlowValue a);
                right.Locals.TryGetValue(index, out LifeFlowValue b);
                if (a != null || b != null) result.Locals[index] = LifeFlowValue.Merge(a ?? LifeFlowValue.Empty, b ?? LifeFlowValue.Empty);
            }
            if (left.Guards.Count == 0 && right.Guards.Count == 0) return result;
            foreach (var group in left.Guards.Concat(right.Guards).GroupBy(g => ((long)g.Start << 32) | (uint)g.End).OrderBy(g => g.Key))
            {
                Guard first = group.First();
                result.Guards.Add(new Guard { Start = first.Start, End = first.End,
                    Condition = LifeFlowValue.Dependencies(group.Select(g => g.Condition)) });
            }
            return result;
        }
    }
}
