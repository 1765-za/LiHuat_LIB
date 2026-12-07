using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Configuration;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeControlFlow
    {
        public readonly List<CodeInstruction> Code;
        public readonly int[][] Next;
        public readonly int[] Join;
        public readonly IReadOnlyCollection<int>[] LiveLocals;
        public readonly int[] Checkpoint;
        public readonly int CheckpointCount;

        public LifeControlFlow(List<CodeInstruction> code) : this(code, AnalysisScanner.Normal) { }

        internal LifeControlFlow(List<CodeInstruction> code, AnalysisScanner scanner)
        {
            Code = code;
            int count = code.Count;
            var labels = new Dictionary<Label, int>();
            for (int i = 0; i < count; i++) foreach (Label label in code[i].labels) labels[label] = i;
            Next = new int[count][];
            for (int i = 0; i < count; i++)
            {
                CodeInstruction line = code[i];
                if (line.opcode.FlowControl == FlowControl.Return || line.opcode.FlowControl == FlowControl.Throw) Next[i] = new[] { count };
                else if (line.operand is Label destination)
                    Next[i] = line.opcode.FlowControl == FlowControl.Cond_Branch ? new[] { labels[destination], i + 1 } : new[] { labels[destination] };
                else if (line.operand is Label[] choices) Next[i] = choices.Select(x => labels[x]).Concat(new[] { i + 1 }).ToArray();
                else Next[i] = new[] { i + 1 };
            }
            var predecessors = new List<int>[count + 1];
            for (int i = 0; i <= count; i++) predecessors[i] = new List<int>();
            var incoming = new int[count];
            var backward = new bool[count];
            for (int i = 0; i < count; i++) foreach (int target in Next[i])
            {
                predecessors[target].Add(i);
                if (target < count) { incoming[target]++; if (target <= i) backward[target] = true; }
            }
            Join = LifePostDominance.Joins(Next, predecessors);
            Checkpoint = new int[count];
            for (int i = 0; i < count; i++)
                Checkpoint[i] = i == 0 || incoming[i] > 1 || backward[i] ? CheckpointCount++ : -1;
            LiveLocals = scanner == AnalysisScanner.Lab
                ? LifeLocalLiveness.Analyze(code, Next, predecessors)
                : AnalyzeNormal();
        }

        private HashSet<int>[] AnalyzeNormal()
        {
            int count = Code.Count;
            var locals = new HashSet<int>[count + 1];
            for (int i = 0; i <= count; i++) locals[i] = new HashSet<int>();
            var live = new HashSet<int>();
            bool changed;
            do
            {
                changed = false;
                for (int i = count - 1; i >= 0; i--)
                {
                    live.Clear();
                    foreach (int next in Next[i]) live.UnionWith(locals[next]);
                    string op = Code[i].opcode.Name;
                    if (op.StartsWith("ldloc") || op.StartsWith("stloc"))
                    {
                        char last = op[op.Length - 1];
                        int index = last >= '0' && last <= '3' ? last - '0'
                            : Code[i].operand is LocalBuilder local ? local.LocalIndex
                            : Code[i].operand is System.Reflection.LocalVariableInfo variable ? variable.LocalIndex
                            : System.Convert.ToInt32(Code[i].operand);
                        if (op.StartsWith("stloc")) live.Remove(index); else live.Add(index);
                    }
                    if (!live.SetEquals(locals[i]))
                    {
                        (locals[i], live) = (live, locals[i]);
                        changed = true;
                    }
                }
            } while (changed);
            return locals;
        }

        internal long StorageBytes()
        {
            long total = 192 + 56L * Code.Count;
            foreach (int[] edges in Next) total += 4L * edges.Length;
            var counted = new HashSet<IReadOnlyCollection<int>>(ReferenceEqualityComparer.Instance);
            foreach (IReadOnlyCollection<int> locals in LiveLocals)
                if (locals.Count != 0 && counted.Add(locals)) total += 24 + 4L * locals.Count;
            return total;
        }
    }
}
