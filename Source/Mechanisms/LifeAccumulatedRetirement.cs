using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class LifeAccumulatedRetirement
    {
        private readonly record struct State(MemberInfo Member, MethodInfo OwnerProvider);

        internal static bool Proves(MethodInfo root, LifeIlReader reader, Dictionary<MethodInfo, List<CodeInstruction>> bodies,
            Dictionary<CodeInstruction, MethodInfo> resolved, HashSet<MethodInfo> retirement)
        {
            if (root.ReturnType != typeof(void) && root.ReturnType != typeof(bool)) return false;
            var visited = new HashSet<MethodInfo>();
            var pending = new Stack<MethodInfo>();
            pending.Push(root);
            HashSet<MethodInfo> terminal = null;
            while (pending.TryPop(out MethodInfo method))
            {
                if (!visited.Add(method) || !bodies.TryGetValue(method, out var body)) continue;
                var target = new LifeEntryTarget(method, body);
                if (!target.Stable) continue;
                int argument = LifeEntryTarget.Argument(method);
                LifeControlFlow flow = null;
                for (int at = 0; at < body.Count - 1; at++)
                {
                    MethodInfo call = DirectCall(body[at]);
                    int recipient = call == null ? -1 : LifeEntryTarget.Argument(call);
                    bool receives = recipient >= 0 && target.Receives(at, call, recipient);
                    if (receives && bodies.ContainsKey(call)) pending.Push(call);
                    if (!Update(body, at, receives ? call : null, target, bodies, out State state)) continue;
                    for (int branch = at + 1; branch < body.Count; branch++)
                    {
                        if (!Compares(body, branch, state, target)) continue;
                        flow ??= reader.ControlFlow(method, body);
                        if (Reaches(flow, 0, index => index == branch, at)) continue;
                        terminal ??= TerminalMethods(bodies, resolved, retirement);
                        bool Retires(int index)
                        {
                            MethodInfo destination = Call(body[index], resolved);
                            if (destination == null) return false;
                            int input = LifeEntryBlocking.TerminalInput(destination);
                            if (input < 0 && terminal.Contains(destination))
                                input = LifeEntryTarget.Argument(destination);
                            return input >= 0 && AvailabilityIlPatterns.TargetInput(body, index, destination, input, argument);
                        }
                        int[] choices = flow.Next[branch];
                        if (choices.Length == 2 && Reaches(flow, choices[0], Retires) != Reaches(flow, choices[1], Retires))
                            return true;
                    }
                }
            }
            return false;
        }

        private static bool Update(List<CodeInstruction> code, int at, MethodInfo writer, LifeEntryTarget target,
            Dictionary<MethodInfo, List<CodeInstruction>> bodies, out State state)
        {
            state = default;
            if (code[at].opcode == OpCodes.Stfld && code[at].operand is FieldInfo field && LifeResourceEvidence.Numeric(field.FieldType)
                && Owner(code, at, 1, target, out MethodInfo provider))
            {
                state = new State(field, provider);
                return UpdatedState(code, AvailabilityIlPatterns.StackValue(code, at, 0), target) == state;
            }
            if (writer?.ReturnType != typeof(void)) return false;
            ParameterInfo[] parameters = writer.GetParameters();
            for (int i = 0; i < parameters.Length; i++)
            {
                if (!LifeResourceEvidence.Numeric(parameters[i].ParameterType)) continue;
                int value = AvailabilityIlPatterns.Input(code, at, writer, i + (writer.IsStatic ? 0 : 1));
                if (UpdatedState(code, value, target) is State read && read.Member is MethodInfo getter
                    && SharesStorage(getter, writer, bodies))
                { state = read; return true; }
            }
            return false;
        }

        private static State? UpdatedState(List<CodeInstruction> code, int value, LifeEntryTarget target)
        {
            int add = AvailabilityIlPatterns.Origin(code, value);
            if (add < 0 || (code[add].opcode != OpCodes.Add && code[add].opcode != OpCodes.Add_Ovf
                && code[add].opcode != OpCodes.Add_Ovf_Un)) return null;
            return Read(code, add, 0, target) ?? Read(code, add, 1, target);
        }

        private static bool Compares(List<CodeInstruction> code, int branch, State state, LifeEntryTarget target)
        {
            CodeInstruction line = code[branch];
            if (line.opcode.FlowControl != FlowControl.Cond_Branch || line.operand is not Label) return false;
            int compare = branch;
            if (AvailabilityIlPatterns.Count(line.opcode.StackBehaviourPop) == 1)
            {
                compare = AvailabilityIlPatterns.Origin(code, AvailabilityIlPatterns.StackValue(code, branch, 0));
                if (compare < 0) return false;
                OpCode op = code[compare].opcode;
                if (op != OpCodes.Cgt && op != OpCodes.Cgt_Un && op != OpCodes.Clt && op != OpCodes.Clt_Un && op != OpCodes.Ceq)
                    return false;
            }
            return Read(code, compare, 0, target) == state || Read(code, compare, 1, target) == state;
        }

        private static State? Read(List<CodeInstruction> code, int at, int depth, LifeEntryTarget target)
        {
            int source = AvailabilityIlPatterns.Origin(code, AvailabilityIlPatterns.StackValue(code, at, depth));
            if (source < 0) return null;
            if (code[source].opcode == OpCodes.Ldfld && code[source].operand is FieldInfo field
                && LifeResourceEvidence.Numeric(field.FieldType) && Owner(code, source, 0, target, out MethodInfo provider))
                return new State(field, provider);
            MethodInfo call = DirectCall(code[source]);
            int recipient = call == null ? -1 : LifeEntryTarget.Argument(call);
            return recipient >= 0 && LifeResourceEvidence.Numeric(call.ReturnType) && target.Receives(source, call, recipient)
                ? new State(call, null) : null;
        }

        private static bool Owner(List<CodeInstruction> code, int at, int depth, LifeEntryTarget target, out MethodInfo provider)
        {
            provider = null;
            int source = AvailabilityIlPatterns.Origin(code, AvailabilityIlPatterns.StackValue(code, at, depth));
            while (source >= 0 && code[source].opcode == OpCodes.Dup)
                source = AvailabilityIlPatterns.Origin(code, AvailabilityIlPatterns.StackValue(code, source, 0));
            if (source < 0) return false;
            if (target.MatchesSource(source)) return true;
            MethodInfo call = DirectCall(code[source]);
            int recipient = call == null ? -1 : LifeEntryTarget.Argument(call);
            if (recipient < 0 || !StateProvider(call) || !target.Receives(source, call, recipient)) return false;
            provider = call;
            return true;
        }

        private static bool SharesStorage(MethodInfo getter, MethodInfo writer, Dictionary<MethodInfo, List<CodeInstruction>> bodies)
        {
            if (!bodies.TryGetValue(getter, out var read) || !bodies.TryGetValue(writer, out var write)) return false;
            foreach (CodeInstruction line in read)
                if ((line.opcode == OpCodes.Ldfld || line.opcode == OpCodes.Ldsfld) && line.operand is FieldInfo field
                    && write.Any(other => Equals(other.operand, field)
                        && (other.opcode == OpCodes.Stfld || other.opcode == OpCodes.Stsfld || field.FieldType.IsClass)))
                    return true;
                else if (DirectCall(line) is MethodInfo call && StateProvider(call)
                    && LifeEntryTarget.Argument(call) >= 0 && write.Any(other => Equals(DirectCall(other), call))) return true;
            return false;
        }

        private static bool StateProvider(MethodInfo method) => method.ReturnType.IsClass
            && method.ReturnType != typeof(string) && !typeof(Thing).IsAssignableFrom(method.ReturnType);

        private static MethodInfo DirectCall(CodeInstruction line)
        {
            if (line.operand is not MethodInfo method) return null;
            return line.opcode == OpCodes.Call || line.opcode == OpCodes.Callvirt
                && (!method.IsVirtual || method.IsFinal || method.DeclaringType.IsSealed) ? method : null;
        }

        private static MethodInfo Call(CodeInstruction line, Dictionary<CodeInstruction, MethodInfo> resolved)
        {
            if (resolved.TryGetValue(line, out MethodInfo method)) return method;
            if (line.opcode == OpCodes.Callvirt && line.operand is MethodInfo terminal && LifeRetirementFlow.Removes(terminal))
                return terminal;
            return DirectCall(line);
        }

        private static HashSet<MethodInfo> TerminalMethods(Dictionary<MethodInfo, List<CodeInstruction>> bodies,
            Dictionary<CodeInstruction, MethodInfo> resolved, HashSet<MethodInfo> retirement)
        {
            var callers = new Dictionary<MethodInfo, List<MethodInfo>>();
            foreach (var pair in bodies)
                foreach (CodeInstruction line in pair.Value)
                {
                    MethodInfo call = Call(line, resolved);
                    if (call == null || !bodies.ContainsKey(call)) continue;
                    if (!callers.TryGetValue(call, out var parents)) callers[call] = parents = new List<MethodInfo>();
                    parents.Add(pair.Key);
                }
            var terminal = new HashSet<MethodInfo>(retirement);
            var pending = new Queue<MethodInfo>(retirement);
            while (pending.TryDequeue(out MethodInfo child))
                if (callers.TryGetValue(child, out var parents))
                    foreach (MethodInfo parent in parents)
                        if (terminal.Add(parent)) pending.Enqueue(parent);
            return terminal;
        }

        private static bool Reaches(LifeControlFlow flow, int start, Func<int, bool> match, int stop = -1)
        {
            var visited = new HashSet<int>();
            var pending = new Stack<int>();
            pending.Push(start);
            while (pending.TryPop(out int at))
            {
                if (at == stop || at >= flow.Code.Count || !visited.Add(at)) continue;
                if (match(at)) return true;
                foreach (int next in flow.Next[at]) pending.Push(next);
            }
            return false;
        }
    }
}
