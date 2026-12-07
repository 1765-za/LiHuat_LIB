using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeLocalLiveness
    {
        private readonly record struct Access(int Local, int Slot, bool Write);
        private sealed record LiveSet(ulong[] Mask, int[] Locals);

        private readonly int[][] next;
        private readonly List<int>[] previous;
        private readonly Dictionary<int, int> slots = new();
        private readonly Access?[] accesses;
        private readonly LiveSet[] live;
        private readonly ulong[] scratch;

        private LifeLocalLiveness(List<CodeInstruction> code, int[][] next, List<int>[] previous)
        {
            this.next = next;
            this.previous = previous;
            accesses = new Access?[code.Count];
            live = new LiveSet[code.Count + 1];
            for (int i = 0; i < code.Count; i++)
            {
                string name = code[i].opcode.Name;
                bool write = name.StartsWith("stloc");
                if (!write && !name.StartsWith("ldloc")) continue;
                int local = LocalIndex(code[i], name);
                if (!slots.TryGetValue(local, out int slot)) slots.Add(local, slot = slots.Count);
                accesses[i] = new Access(local, slot, write);
            }
            scratch = new ulong[(slots.Count + 63) / 64];
        }

        internal static int[][] Analyze(List<CodeInstruction> code, int[][] next, List<int>[] previous)
        {
            var analysis = new LifeLocalLiveness(code, next, previous);
            if (analysis.slots.Count != 0) analysis.Propagate();
            var locals = new int[analysis.live.Length][];
            for (int i = 0; i < locals.Length; i++)
                locals[i] = analysis.live[i]?.Locals ?? Array.Empty<int>();
            return locals;
        }

        private static int LocalIndex(CodeInstruction instruction, string opcode)
        {
            char suffix = opcode[^1];
            if (suffix >= '0' && suffix <= '3') return suffix - '0';
            return instruction.operand switch
            {
                LocalBuilder builder => builder.LocalIndex,
                LocalVariableInfo variable => variable.LocalIndex,
                _ => Convert.ToInt32(instruction.operand)
            };
        }

        private void Propagate()
        {
            var current = new PriorityQueue<int, int>();
            var following = new PriorityQueue<int, int>();
            var currentFlags = new bool[next.Length];
            var followingFlags = new bool[next.Length];

            // Preserve the reverse sweep order because owner selection can observe the order of live locals.
            for (int pc = next.Length - 1; pc >= 0; pc--)
                if (Update(pc))
                    foreach (int predecessor in previous[pc])
                        if (predecessor >= pc) Enqueue(following, followingFlags, predecessor);

            while (following.Count != 0)
            {
                (current, following) = (following, current);
                (currentFlags, followingFlags) = (followingFlags, currentFlags);
                while (current.TryDequeue(out int pc, out _))
                {
                    currentFlags[pc] = false;
                    if (!Update(pc)) continue;
                    foreach (int predecessor in previous[pc])
                    {
                        if (predecessor < pc) Enqueue(current, currentFlags, predecessor);
                        else Enqueue(following, followingFlags, predecessor);
                    }
                }
            }
        }

        private static void Enqueue(PriorityQueue<int, int> queue, bool[] queued, int pc)
        {
            if (queued[pc]) return;
            queued[pc] = true;
            queue.Enqueue(pc, -pc);
        }

        private bool Update(int pc)
        {
            int[] successors = next[pc];
            Access? access = accesses[pc];

            if (successors.Length == 1)
            {
                LiveSet successor = live[successors[0]];
                if (!access.HasValue || HasLocal(successor, access.Value.Slot) != access.Value.Write)
                    return Publish(pc, successor);
            }

            Array.Clear(scratch);
            foreach (int target in successors)
            {
                LiveSet successor = live[target];
                if (successor == null) continue;
                for (int word = 0; word < scratch.Length; word++) scratch[word] |= successor.Mask[word];
            }
            if (access is Access local)
            {
                if (local.Write) Clear(scratch, local.Slot);
                else scratch[local.Slot / 64] |= Bit(local.Slot);
            }

            LiveSet prior = live[pc];
            if (prior != null && scratch.AsSpan().SequenceEqual(prior.Mask)) return false;
            int count = 0;
            foreach (ulong word in scratch) count += BitOperations.PopCount(word);
            if (count == 0) return Publish(pc, null);

            var mask = (ulong[])scratch.Clone();
            var ordered = new int[count];
            int index = 0;
            foreach (int target in successors)
            {
                LiveSet successor = live[target];
                if (successor == null) continue;
                foreach (int item in successor.Locals)
                {
                    int slot = slots[item];
                    if (!Clear(scratch, slot)) continue;
                    ordered[index++] = item;
                }
            }
            if (access is Access read && !read.Write && Clear(scratch, read.Slot)) ordered[index++] = read.Local;
            live[pc] = new LiveSet(mask, ordered);
            return true;
        }

        private bool Publish(int pc, LiveSet value)
        {
            LiveSet prior = live[pc];
            if (ReferenceEquals(prior, value)
                || prior != null && value != null && prior.Mask.AsSpan().SequenceEqual(value.Mask)) return false;
            live[pc] = value;
            return true;
        }

        private static bool HasLocal(LiveSet state, int slot) => state != null && (state.Mask[slot / 64] & Bit(slot)) != 0;

        private static ulong Bit(int slot) => 1UL << (slot % 64);

        private static bool Clear(ulong[] mask, int slot)
        {
            int word = slot / 64;
            ulong bit = Bit(slot);
            if ((mask[word] & bit) == 0) return false;
            mask[word] &= ~bit;
            return true;
        }
    }
}
