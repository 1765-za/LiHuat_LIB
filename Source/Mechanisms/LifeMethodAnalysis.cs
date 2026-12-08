using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;
using State = LihuatLib.Mechanisms.LifeFlowState;

namespace LihuatLib.Mechanisms
{
    internal sealed class LifeMethodAnalysis
    {
        private sealed class CallSummary
        {
            public LifeFlowValue Returned;
            public LifeDeathEffect[] Deaths;
            public LifeDependency[] Dependencies;
            public HashSet<MethodInfo> Context;
            public HashSet<MethodInfo> Traversed;
            public long Incomplete;
        }
        private static readonly LifeFlowValue deadStateConstant = new LifeFlowValue(constant: (int)PawnHealthState.Dead);
        private static readonly LifeFlowValue healthStateNameConstant = new LifeFlowValue(constant: "healthState");
        private static readonly LifeFlowValue healthTrackerTypeConstant = new LifeFlowValue(constant: typeof(Pawn_HealthTracker));
        private readonly Type rootType;
        private readonly bool useWorklist = LibraryMod.UseDualNative;
        private readonly LifeIlReader reader;
        private readonly LifeObjectPath recordOwner;
        private readonly LifeObjectPath componentOwner;
        private readonly LifeCallRelevance relevance;
        private readonly Dictionary<MethodInfo, LifeControlFlow> methods = new Dictionary<MethodInfo, LifeControlFlow>();
        private readonly HashSet<MethodInfo> executionRoots = new HashSet<MethodInfo>();
        private readonly Dictionary<MethodInfo, Dictionary<LifeFlowMemo, CallSummary>> summaries = new Dictionary<MethodInfo, Dictionary<LifeFlowMemo, CallSummary>>();
        private readonly Dictionary<MethodInfo, Dictionary<LifeFlowMemo, List<CallSummary>>> recursiveSummaries = new Dictionary<MethodInfo, Dictionary<LifeFlowMemo, List<CallSummary>>>();
        private long incompletePaths;
        private readonly HashSet<MethodInfo> limitedMethods = new();
        private readonly HashSet<MethodInfo> unreadableMethods = new();
        private readonly Stack<HashSet<MethodInfo>> traversal = new();
        private bool boundCallback;
        public int Unreadable;
        public int Limited;
        internal MethodInfo CurrentMethod;
        internal int CurrentInstruction = -1;
        internal long VisitedStates;
        internal int GraphMethods => relevance.VisitedMethods;
        public readonly List<LifeDependency> Dependencies = new List<LifeDependency>();
        public readonly List<LifeExecutionSite> ExecutionSites = new List<LifeExecutionSite>();
        public readonly List<LifeDeferredSite> DeferredSites = new List<LifeDeferredSite>();
        public IEnumerable<MethodInfo> ReadMethods => executionRoots;
        public LifeMethodAnalysis(Type rootType, LifeIlReader reader)
        {
            this.rootType = rootType; this.reader = reader;
            relevance = new LifeCallRelevance(rootType, reader);
            recordOwner = LifeOwnerPath.ForRecord(rootType); componentOwner = LifeOwnerPath.ForComponent(rootType);
        }

        public void Inspect(MethodInfo method, bool boundCallback = false)
        {
            this.boundCallback = boundCallback;
            CurrentMethod = method; CurrentInstruction = -1;
            if (!relevance.HasEffects(method)) return;
            var args = new LifeFlowValue[method.GetParameters().Length + (method.IsStatic ? 0 : 1)];
            for (int i = 0; i < args.Length; i++) args[i] = new LifeFlowValue(paths: new[] { LifeObjectPath.Symbol(Tuple.Create(method, i)) });
            if (!method.IsStatic) args[0] = new LifeFlowValue(paths: new[] { new LifeObjectPath() });
            Walk(method, args, LifeFlowValue.Empty, new HashSet<MethodInfo>(), new List<LifeDeathEffect>());
            Limited = limitedMethods.Count;
        }

        private LifeControlFlow Read(MethodInfo method)
        {
            if (methods.TryGetValue(method, out LifeControlFlow result)) return result;
            methods[method] = null;
            try
            {
                List<CodeInstruction> instructions = reader.Read(method);
                if (instructions == null) { MarkUnreadable(method); return null; }
                if (instructions.Any(IsExecutionEntry)) executionRoots.Add(method);
                result = reader.ControlFlow(method, instructions);
                methods[method] = result;
                return result;
            }
            catch (Exception) { MarkUnreadable(method); return null; }
        }

        private void MarkUnreadable(MethodInfo method)
        {
            unreadableMethods.Add(method);
            Unreadable = unreadableMethods.Count;
            MarkLimited(method);
        }

        private void MarkLimited(MethodInfo method)
        {
            limitedMethods.Add(method);
            incompletePaths++;
        }

        private static bool IsExecutionEntry(CodeInstruction instruction)
        {
            if (instruction.opcode == OpCodes.Calli) return true;
            if (instruction.opcode == OpCodes.Stfld && instruction.operand is FieldInfo field)
                return field.DeclaringType == typeof(Pawn_HealthTracker) && field.Name == "healthState";
            if (!(instruction.operand is MethodInfo method)) return false;
            if (instruction.opcode == OpCodes.Ldftn || instruction.opcode == OpCodes.Ldvirtftn) return true;
            return IsDeath(method) || typeof(Delegate).IsAssignableFrom(method.DeclaringType) && method.Name == "Invoke"
                || typeof(MethodBase).IsAssignableFrom(method.DeclaringType) && method.Name == "Invoke"
                || typeof(FieldInfo).IsAssignableFrom(method.DeclaringType) && method.Name == "SetValue";
        }

        private LifeFlowValue Walk(MethodInfo method, LifeFlowValue[] args, LifeFlowValue inherited, HashSet<MethodInfo> callers,
            List<LifeDeathEffect> deaths, Dictionary<LifeObjectPath, LifeFlowValue> captures = null)
        {
            if (traversal.Count > 0) traversal.Peek().Add(method);
            if (callers.Contains(method)) { MarkLimited(method); return LifeFlowValue.Empty; }
            Dictionary<LifeFlowMemo, CallSummary> group = null;
            LifeFlowMemo callKey = null;
            if (callers.Count > 0)
            {
                if (!summaries.TryGetValue(method, out group)) summaries[method] = group = new Dictionary<LifeFlowMemo, CallSummary>();
                callKey = new LifeFlowMemo(0, args, inherited, captures);
                if (group.TryGetValue(callKey, out CallSummary cached) && !cached.Traversed.Overlaps(callers))
                {
                    if (traversal.Count > 0) traversal.Peek().UnionWith(cached.Traversed);
                    deaths.AddRange(cached.Deaths); Dependencies.AddRange(cached.Dependencies);
                    return cached.Returned;
                }
                if (recursiveSummaries.TryGetValue(method, out var recursive) && recursive.TryGetValue(callKey, out var candidates))
                    foreach (CallSummary candidate in candidates)
                        if (candidate.Context.SetEquals(callers.Where(candidate.Traversed.Contains)))
                        {
                            if (traversal.Count > 0) traversal.Peek().UnionWith(candidate.Traversed);
                            incompletePaths += candidate.Incomplete;
                            deaths.AddRange(candidate.Deaths); Dependencies.AddRange(candidate.Dependencies);
                            return candidate.Returned;
                        }
            }
            int dependencyStart = Dependencies.Count;
            long incompleteStart = incompletePaths;
            LifeControlFlow flow = Read(method);
            if (flow == null) { MarkLimited(method); return LifeFlowValue.Empty; }
            var traversed = new HashSet<MethodInfo> { method };
            traversal.Push(traversed);
            HashSet<MethodInfo> parentCallers = callers;
            callers = new HashSet<MethodInfo>(callers) { method };
            var pending = useWorklist ? new PriorityQueue<(int Pc, State Direct), int>() : null;
            var depthFirst = useWorklist ? null : new Stack<State>();
            var queuedAtCheckpoint = useWorklist ? new State[flow.CheckpointCount] : null;
            var inQueue = useWorklist ? new bool[flow.CheckpointCount] : null;
            void Enqueue(State nextState)
            {
                if (!useWorklist) { depthFirst.Push(nextState); return; }
                int nextPc = nextState.Position;
                if (nextPc < 0 || nextPc >= flow.Code.Count) return;
                nextState.EndGuards(nextPc);
                int cp = flow.Checkpoint[nextPc];
                if (cp >= 0)
                {
                    queuedAtCheckpoint[cp] = queuedAtCheckpoint[cp] == null
                        ? nextState
                        : State.Merge(queuedAtCheckpoint[cp], nextState, flow.LiveLocals[nextPc]);
                    if (!inQueue[cp])
                    {
                        inQueue[cp] = true;
                        pending.Enqueue((nextPc, null), flow.RpoRank[nextPc]);
                    }
                }
                else pending.Enqueue((nextPc, nextState), flow.RpoRank[nextPc]);
            }
            Enqueue(new State { Captures = LifeClosureFlow.Copy(captures) });
            var reached = new State[flow.CheckpointCount];
            var visited = new LifeFlowMemo[flow.CheckpointCount];
            LifeFlowValue returned = LifeFlowValue.Empty;
            while ((pending?.Count ?? depthFirst.Count) > 0)
            {
                State state;
                if (!useWorklist) state = depthFirst.Pop();
                else
                {
                    var queued = pending.Dequeue();
                    if (queued.Direct != null) state = queued.Direct;
                    else
                    {
                        int cp = flow.Checkpoint[queued.Pc];
                        inQueue[cp] = false;
                        state = queuedAtCheckpoint[cp];
                        queuedAtCheckpoint[cp] = null;
                    }
                }
                while (state.Position < flow.Code.Count)
                {
                    int pc = state.Position;
                    CurrentMethod = method; CurrentInstruction = pc; VisitedStates++;
                    state.EndGuards(pc);
                    int checkpoint = flow.Checkpoint[pc];
                    if (checkpoint >= 0)
                    {
                        if (reached[checkpoint] != null) state = State.Merge(reached[checkpoint], state, flow.LiveLocals[pc]);
                        var memo = new LifeFlowMemo(pc, state.Stack, state.Locals, flow.LiveLocals[pc], state.Guards, state.Captures);
                        if (memo.Equals(visited[checkpoint])) break;
                        visited[checkpoint] = memo;
                        reached[checkpoint] = state.Fork(pc);
                    }
                    LifeFlowValue condition = state.Condition(inherited);
                    CodeInstruction line = flow.Code[pc];
                    string op = line.opcode.Name;
                    if (op.StartsWith("ldarg", StringComparison.Ordinal)) { int i = Index(line, method); state.Stack.Add(i < args.Length ? args[i] : LifeFlowValue.Empty); }
                    else if (op.StartsWith("ldloca", StringComparison.Ordinal))
                    {
                        int i = Index(line, method);
                        LifeFlowValue v = state.Locals.TryGetValue(i, out LifeFlowValue local) ? local : LifeFlowValue.Empty;
                        state.Stack.Add(new LifeFlowValue(v.Fields, v.Paths, counterOwners: v.CounterOwners, indexedOwners: v.IndexedOwners,
                            address: i, stateFields: v.StateFields, constants: v.Constants, hasUnknownConstant: v.HasUnknownConstant,
                            constantsTruncated: v.ConstantsTruncated));
                    }
                    else if (op.StartsWith("ldloc", StringComparison.Ordinal)) { int i = Index(line, method); state.Stack.Add(state.Locals.TryGetValue(i, out LifeFlowValue v) ? v : LifeFlowValue.Empty); }
                    else if (op.StartsWith("stloc", StringComparison.Ordinal)) state.Locals[Index(line, method)] = state.Pop();
                    else if (op == "ldfld" || op == "ldflda")
                    {
                        FieldInfo field = (FieldInfo)line.operand;
                        LifeFlowValue receiver = state.Pop();
                        bool ownField = field.DeclaringType.IsAssignableFrom(rootType) && receiver.Paths.Any(p => p.Root == null && p.Fields.Length == 0);
                        bool identity = field.DeclaringType == typeof(Thing) && field.Name == "thingIDNumber";
                        state.Stack.Add(typeof(Corpse).IsAssignableFrom(field.FieldType) ? LifePostMortemFlow.CorpseValue
                            : LifeClosureFlow.Read(state.Captures, receiver, field, out LifeFlowValue capture) ? capture
                            : LifeResourceEvidence.ScalarState(field.FieldType) && !identity
                            ? new LifeFlowValue(ownField && LifeResourceEvidence.Numeric(field.FieldType) ? new[] { field } : null,
                                counterOwners: receiver.IndexedOwners, stateFields: ownField ? new[] { field } : null)
                            : new LifeFlowValue(paths: identity ? receiver.Paths : receiver.Paths.Select(p => p.Append(field)), indexedOwners: receiver.IndexedOwners));
                    }
                    else if (op == "stfld")
                    {
                        if (callers.Count == 1 && !boundCallback) AddDeferredSite(method, flow, pc, condition, args, state.Locals);
                        LifeFlowValue stored = state.Pop(), receiver = state.Pop();
                        LifeClosureFlow.Store(ref state.Captures, receiver, line.operand as FieldInfo, stored);
                        FieldInfo storedField = line.operand as FieldInfo;
                        if (HasDeadState(storedField, stored))
                        {
                            deaths.Add(new LifeDeathEffect(receiver.Paths));
                            if (condition.Fields.Count > 0) Dependencies.Add(new LifeDependency(condition.Fields, receiver.Paths));
                            if (callers.Count == 1) AddSite(method, flow, pc, condition, receiver.Paths, new[] { receiver, stored });
                        }
                        else if (storedField?.DeclaringType == typeof(Pawn_HealthTracker) && storedField.Name == "healthState" && stored.ConstantsTruncated)
                            MarkLimited(method);
                    }
                    else if (op is "ldstr" or "ldtoken")
                    {
                        LifeFlowValue value = LifeFlowValue.Empty;
                        if (!useWorklist) value = new LifeFlowValue(constant: line.operand);
                        else if (op == "ldstr" && Equals(line.operand, "healthState")) value = healthStateNameConstant;
                        else if (op == "ldtoken" && line.operand is Type type && typeof(Pawn_HealthTracker).IsAssignableFrom(type))
                            value = type == typeof(Pawn_HealthTracker) ? healthTrackerTypeConstant : new LifeFlowValue(constant: type);
                        state.Stack.Add(value);
                    }
                    else if (op == "ldftn" || op == "ldvirtftn")
                    {
                        if (op == "ldvirtftn") state.Pop();
                        if (line.operand is MethodInfo callback && LifeResourceEvidence.IsCustom(callback.DeclaringType)) Read(callback);
                        state.Stack.Add(new LifeFlowValue(constant: line.operand));
                    }
                    else if (op.StartsWith("ldc.i4", StringComparison.Ordinal))
                    {
                        int number = op == "ldc.i4.m1" ? -1 : line.operand != null ? Convert.ToInt32(line.operand) : (op[op.Length - 1] - '0');
                        LifeFlowValue value = number == (int)PawnHealthState.Dead ? deadStateConstant : LifeFlowValue.Empty;
                        state.Stack.Add(useWorklist ? value : new LifeFlowValue(constant: number));
                    }
                    else if (op == "ldsfld" || op == "ldsflda") state.Stack.Add(new LifeFlowValue(paths: new[] { LifeObjectPath.Symbol(line.operand) }));
                    else if (op == "ldnull" || op.StartsWith("ldc.", StringComparison.Ordinal)) state.Stack.Add(LifeFlowValue.Empty);
                    else if (op == "dup") { LifeFlowValue value = state.Pop(); state.Stack.Add(value); state.Stack.Add(value); }
                    else if (op == "stsfld")
                    {
                        if (callers.Count == 1 && !boundCallback) AddDeferredSite(method, flow, pc, condition, args, state.Locals);
                        state.Pop();
                    }
                    else if (op == "pop" || op == "initobj") state.Pop();
                    else if (op == "call" || op == "callvirt" || op == "newobj" || op == "calli")
                    {
                        CallSiteSignature signature = op == "calli" ? CallSiteSignature.Read(method, (byte[])line.operand) : null;
                        LifeFlowValue indirectTarget = signature != null ? state.Pop() : null;
                        MethodBase directCalled = signature == null ? (MethodBase)line.operand : null;
                        int argumentCount = signature?.ArgumentCount
                            ?? directCalled.GetParameters().Length + (!directCalled.IsStatic && op != "newobj" ? 1 : 0);
                        var values = new LifeFlowValue[argumentCount];
                        for (int i = values.Length - 1; i >= 0; i--) values[i] = state.Pop();
                        if (callers.Count == 1 && !boundCallback && op != "newobj")
                            AddDeferredSite(method, flow, pc, condition, args, state.Locals);
                        if (signature != null)
                        {
                            bool hasUnknown = indirectTarget.HasUnknownConstant || indirectTarget.ConstantsTruncated || indirectTarget.Constants.Length == 0;
                            LifeFlowValue mergedReturn = null;
                            for (int ci = 0; ci < indirectTarget.Constants.Length; ci++)
                            {
                                if (indirectTarget.Constants[ci] is MethodInfo indirectCallee && signature.Matches(indirectCallee))
                                {
                                    LifeFlowValue ret = InvokeCallee(method, flow, pc, condition, callers, state, deaths, indirectCallee, values);
                                    if (signature.ReturnType != typeof(void))
                                    {
                                        LifeFlowValue pushed = LifePostMortemFlow.ReturnsCorpse(indirectCallee) ? LifePostMortemFlow.CorpseValue : ret;
                                        mergedReturn = mergedReturn == null ? pushed : LifeFlowValue.Merge(mergedReturn, pushed);
                                    }
                                }
                                else hasUnknown = true;
                            }
                            if (hasUnknown)
                            {
                                MarkLimited(method);
                                if (signature.ReturnType != typeof(void))
                                {
                                    LifeFlowValue dep = LifeFlowValue.Dependencies(values);
                                    mergedReturn = mergedReturn == null ? dep : LifeFlowValue.Merge(mergedReturn, dep);
                                }
                            }
                            if (signature.ReturnType != typeof(void)) state.Stack.Add(mergedReturn ?? LifeFlowValue.Empty);
                        }
                        else if (directCalled is MethodInfo callee)
                        {
                            LifeFlowValue value = InvokeCallee(method, flow, pc, condition, callers, state, deaths, callee, values);
                            if (callee.ReturnType != typeof(void)) state.Stack.Add(LifePostMortemFlow.ReturnsCorpse(callee)
                                ? LifePostMortemFlow.CorpseValue : value);
                        }
                        else if (op == "newobj") state.Stack.Add(LifeClosureFlow.Construct((ConstructorInfo)directCalled, values, method, pc));
                    }
                    else if ((op == "isinst" || op == "castclass") && line.operand is Type castType && typeof(Corpse).IsAssignableFrom(castType))
                    {
                        state.Pop(); state.Stack.Add(LifePostMortemFlow.CorpseValue);
                    }
                    else if (line.opcode.FlowControl == FlowControl.Cond_Branch)
                    {
                        LifeFlowValue predicate = state.Pop();
                        if (line.opcode.StackBehaviourPop != StackBehaviour.Pop1 && line.opcode.StackBehaviourPop != StackBehaviour.Popi)
                        {
                            LifeFlowValue other = state.Pop();
                            if (!useWorklist) predicate = LifeFlowValue.Union(predicate, other);
                            else if (!predicate.HasDependencies && !other.HasDependencies) predicate = LifeFlowValue.Empty;
                            else if (!predicate.HasDependencies) predicate = other.DependencyProjection();
                            else if (!other.HasDependencies) predicate = predicate.DependencyProjection();
                            else predicate = LifeFlowValue.Dependencies(new[] { predicate, other });
                        }
                        if ((predicate.CounterOwners.Length > 0 || predicate.Fields.Count > 0 || predicate.StateFields.Count > 0)
                            && relevance.HasEffects(method)) executionRoots.Add(method);
                        state.Branch(pc, flow.Join[pc], predicate);
                        foreach (int next in flow.Next[pc]) Enqueue(state.Fork(next));
                        break;
                    }
                    else if (line.opcode.FlowControl == FlowControl.Return)
                    {
                        if (method.ReturnType != typeof(void)) returned = LifeFlowValue.Return(returned, state.Pop(), condition);
                        break;
                    }
                    else if (line.opcode.FlowControl == FlowControl.Throw) break;
                    else if (line.opcode.StackBehaviourPush != StackBehaviour.Push0 && (op == "ceq" || op.StartsWith("cgt", StringComparison.Ordinal) || op.StartsWith("clt", StringComparison.Ordinal)
                        || line.opcode.StackBehaviourPop == StackBehaviour.Pop1_pop1 || line.opcode.StackBehaviourPop == StackBehaviour.Popi_popi))
                    {
                        LifeFlowValue right = state.Pop(), left = state.Pop();
                        state.Stack.Add(!left.HasDependencies && !right.HasDependencies ? LifeFlowValue.Empty
                            : !left.HasDependencies ? right.DependencyProjection()
                            : !right.HasDependencies ? left.DependencyProjection()
                            : LifeFlowValue.Dependencies(new[] { left, right }));
                    }
                    else if (op == "leave" || op == "leave.s") state.Stack.Clear();
                    else if (!LifeStackEffects.Apply(state, line.opcode)) { MarkUnreadable(method); break; }
                    int nextPc = flow.Next[pc][0];
                    if (nextPc >= flow.Code.Count) break;
                    if (useWorklist && flow.Checkpoint[nextPc] >= 0)
                    {
                        state.Position = nextPc;
                        Enqueue(state);
                        break;
                    }
                    state.Position = nextPc;
                }
            }
            traversal.Pop();
            if (traversal.Count > 0) traversal.Peek().UnionWith(traversed);
            if (group != null)
            {
                var summary = new CallSummary { Returned = returned, Deaths = deaths.ToArray(), Dependencies = Dependencies.Skip(dependencyStart).ToArray(),
                    Traversed = traversed, Incomplete = incompletePaths - incompleteStart };
                if (summary.Incomplete == 0) group[callKey] = summary;
                else
                {
                    // Only ancestors reached by this summary can change where its recursive expansion stops.
                    summary.Context = new HashSet<MethodInfo>(parentCallers.Where(traversed.Contains));
                    if (!recursiveSummaries.TryGetValue(method, out var recursive))
                        recursiveSummaries[method] = recursive = new Dictionary<LifeFlowMemo, List<CallSummary>>();
                    if (!recursive.TryGetValue(callKey, out var candidates)) recursive[callKey] = candidates = new List<CallSummary>();
                    candidates.Add(summary);
                }
            }
            return returned;
        }

        private void AddSite(MethodInfo method, LifeControlFlow flow, int pc, LifeFlowValue condition, LifeObjectPath[] receivers, LifeFlowValue[] args)
        {
            if (flow.Code[pc].operand is not MemberInfo) return;
            if (receivers.Length == 0 || receivers.Select(p => p.PawnIdentity()).Distinct().Count() != 1) return;
            bool indexed = condition.CounterOwners.Any(key => key.PawnIdentity().Equals(receivers[0].PawnIdentity()));
            bool stateOwned = !boundCallback && condition.StateFields.Count > 0 && !method.IsStatic && LifeOwnerPath.Matches(recordOwner, receivers);
            if (!indexed && !stateOwned && ((!boundCallback && condition.Fields.Count == 0) || method.IsStatic || receivers.Any(p => p.Root != null))) return;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Paths.Length != 1 || !receivers.All(p => p.StartsWith(args[i].Paths[0]))) continue;
                var site = new LifeExecutionSite
                {
                    Method = method, Operation = (MemberInfo)flow.Code[pc].operand,
                    Occurrence = flow.Code.Take(pc).Count(c => Equals(c.operand, flow.Code[pc].operand)),
                    ReceiverArgument = i, ReceiverFields = receivers[0].Fields.Skip(args[i].Paths[0].Fields.Length).ToArray(),
                    Receivers = receivers, Indexed = indexed, StateOwned = stateOwned, OriginalCode = flow.Code
                };
                if (!ExecutionSites.Any(s => s.SameLocation(site))) ExecutionSites.Add(site);
                break;
            }
        }

        private void AddDeferredSite(MethodInfo method, LifeControlFlow flow, int pc, LifeFlowValue condition,
            LifeFlowValue[] args, Dictionary<int, LifeFlowValue> locals)
        {
            if (!(flow.Code[pc].operand is MemberInfo called)) return;
            Type[] operands = LifeDeferredSite.OperandTypes(called);
            if (operands == null || !operands.Any(t => typeof(Delegate).IsAssignableFrom(t))) return;
            LifeObjectPath[] owners = condition.CounterOwners;
            if (owners.Length == 0 && !method.IsStatic)
            {
                LifeObjectPath own = condition.StateFields.Count > 0 ? recordOwner : null;
                if (own == null && condition.Fields.Count > 0) own = componentOwner;
                if (own != null) owners = new[] { own };
            }
            LifeValueSource owner = LifeValueSource.ResolveOwner(method, owners, args, locals, reader.Locals(method));
            if (owner == null) return;
            for (int i = 0; i < operands.Length; i++)
            {
                if (!typeof(Delegate).IsAssignableFrom(operands[i])) continue;
                var site = new LifeDeferredSite { Method = method, Operation = called,
                    Occurrence = flow.Code.Take(pc).Count(c => Equals(c.operand, called)), DelegateArgument = i,
                    Owner = owner, OriginalCode = flow.Code };
                if (!DeferredSites.Any(s => s.SameLocation(site))) DeferredSites.Add(site);
            }
        }

        private static bool DictionaryRead(MethodInfo method, LifeFlowValue[] args, State state, out LifeFlowValue value)
        {
            value = LifeFlowValue.Empty;
            Type type = method.DeclaringType;
            if (!type.IsGenericType) return false;
            Type generic = type.GetGenericTypeDefinition();
            if (generic == typeof(Dictionary<,>) || generic == typeof(IDictionary<,>))
            {
                if (method.Name == "GetEnumerator") { value = new LifeFlowValue(paths: args[0].Paths); return true; }
                if ((method.Name != "get_Item" && method.Name != "TryGetValue") || args.Length < 2) return false;
                LifeObjectPath[] owners = args[1].Paths.Select(p => p.PawnIdentity()).ToArray();
                Type item = type.GetGenericArguments()[1];
                var read = LifeResourceEvidence.ScalarState(item) ? new LifeFlowValue(counterOwners: owners)
                    : new LifeFlowValue(indexedOwners: owners);
                if (method.Name == "get_Item") value = read;
                else if (args.Length == 3 && args[2].Address >= 0) state.Locals[args[2].Address] = read;
                return true;
            }
            if (generic == typeof(KeyValuePair<,>) && args.Length == 1)
            {
                FieldInfo key = AccessTools.Field(type, "key");
                if (key == null) return false;
                LifeObjectPath[] keys = args[0].Paths.Select(p => p.Append(key)).ToArray();
                if (method.Name == "get_Key") value = new LifeFlowValue(paths: keys);
                else if (method.Name == "get_Value") value = LifeResourceEvidence.ScalarState(type.GetGenericArguments()[1])
                    ? new LifeFlowValue(counterOwners: keys) : new LifeFlowValue(indexedOwners: keys);
                else return false;
                return true;
            }
            if (method.Name == "get_Current" && method.ReturnType.IsGenericType && method.ReturnType.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            {
                if (args.Length == 0 || args[0].Paths.Length != 1) return false;
                value = new LifeFlowValue(paths: new[] { LifeObjectPath.Symbol(Tuple.Create(method, args[0].Paths[0])) });
                return true;
            }
            return false;
        }

        private LifeFlowValue InvokeCallee(MethodInfo method, LifeControlFlow flow, int pc, LifeFlowValue condition,
            HashSet<MethodInfo> callers, State state, List<LifeDeathEffect> deaths, MethodInfo callee, LifeFlowValue[] values)
        {
            if (IsDeath(callee) && values.Length > 0 && !LifePostMortemFlow.IsCorpse(values[0]))
            {
                deaths.Add(new LifeDeathEffect(values[0].Paths));
                if (condition.Fields.Count > 0) Dependencies.Add(new LifeDependency(condition.Fields, values[0].Paths));
                if (callers.Count == 1) AddSite(method, flow, pc, condition, values[0].Paths, values);
                return LifeFlowValue.Empty;
            }
            if (callee.DeclaringType == typeof(Type) && callee.Name == "GetTypeFromHandle" && values.Length == 1)
                return values[0];
            if ((callee.DeclaringType == typeof(Type) && callee.Name == "GetField"
                || callee.DeclaringType == typeof(AccessTools) && callee.Name == "Field")
                && values.Length >= 2 && (values[0].Constants.Length > 0 && values[1].Constants.Length > 0
                    || values[0].ConstantsTruncated || values[1].ConstantsTruncated))
            {
                List<object> resolvedFields = null;
                bool unknown = values[0].HasUnknownConstant || values[1].HasUnknownConstant;
                bool truncated = values[0].ConstantsTruncated || values[1].ConstantsTruncated;
                for (int ti = 0; ti < values[0].Constants.Length; ti++)
                {
                    if (values[0].Constants[ti] is not Type reflectedType) { unknown = true; continue; }
                    for (int ni = 0; ni < values[1].Constants.Length; ni++)
                    {
                        if (values[1].Constants[ni] is not string fieldName) { unknown = true; continue; }
                        FieldInfo resolved = reflectedType.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (resolved != null)
                        {
                            resolvedFields ??= new List<object>();
                            if (!resolvedFields.Contains(resolved))
                            {
                                if (resolvedFields.Count >= LifeFlowValue.MaxMergedConstants) { unknown = true; truncated = true; }
                                else resolvedFields.Add(resolved);
                            }
                        }
                        else unknown = true;
                    }
                }
                return resolvedFields != null || truncated
                    ? new LifeFlowValue(constants: resolvedFields?.ToArray() ?? Array.Empty<object>(), hasUnknownConstant: unknown, constantsTruncated: truncated)
                    : LifeFlowValue.Empty;
            }
            if (typeof(FieldInfo).IsAssignableFrom(callee.DeclaringType) && callee.Name == "SetValue" && values.Length >= 3)
            {
                if (HasReflectedDeadState(values[0], values[2]))
                {
                    deaths.Add(new LifeDeathEffect(values[1].Paths));
                    if (condition.Fields.Count > 0) Dependencies.Add(new LifeDependency(condition.Fields, values[1].Paths));
                    if (callers.Count == 1) AddSite(method, flow, pc, condition, values[1].Paths, values);
                    return LifeFlowValue.Empty;
                }
                if (values[0].ConstantsTruncated || values[2].ConstantsTruncated)
                    MarkLimited(method);
            }
            if (callee.DeclaringType == typeof(Hediff) && callee.Name == "get_Severity"
                && values.Length > 0 && values[0].Paths.Any(p => p.Root == null && p.Fields.Length == 0))
                return new LifeFlowValue(new[] { AccessTools.Field(typeof(Hediff), "severityInt") });
            if (callee.DeclaringType == typeof(HediffComp) && callee.Name == "get_Pawn" && values.Length > 0)
                return new LifeFlowValue(paths: values[0].Paths.Select(p => p.Append(AccessTools.Field(typeof(HediffComp), "parent")).Append(AccessTools.Field(typeof(Hediff), "pawn"))));
            if (callee.DeclaringType == typeof(Thing) && (callee.Name == "get_ThingID" || callee.Name == "GetUniqueLoadID") && values.Length > 0)
                return new LifeFlowValue(paths: values[0].Paths.Select(p => p.PawnIdentity()));
            if (DictionaryRead(callee, values, state, out LifeFlowValue indexed)) return indexed;
            if (typeof(Delegate).IsAssignableFrom(callee.DeclaringType) && callee.Name == "Invoke" && values.Length > 0)
            {
                if (values[0].ConstantsTruncated) MarkLimited(method);
                if (values[0].Constants.Length > 0)
                {
                    LifeFlowValue merged = null;
                    bool matchedDelegate = false;
                    for (int di = 0; di < values[0].Constants.Length; di++)
                    {
                        if (values[0].Constants[di] is not LifeDelegateCall work) continue;
                        matchedDelegate = true;
                        LifeFlowValue[] input = work.Method.IsStatic ? values.Skip(1).ToArray()
                            : new[] { work.Target }.Concat(values.Skip(1)).ToArray();
                        var effects = new List<LifeDeathEffect>();
                        var calleeCaptures = !useWorklist || state.Captures != null && PassesClosure(input) ? state.Captures : null;
                        LifeFlowValue walked = Walk(work.Method, input, condition, callers, effects, calleeCaptures);
                        deaths.AddRange(effects);
                        merged = merged == null ? walked : LifeFlowValue.Merge(merged, walked);
                    }
                    if (matchedDelegate)
                    {
                        if (values[0].HasUnknownConstant && LifePlatformAssemblies.Contains(callee.Module.Assembly))
                            merged = LifeFlowValue.Merge(merged, LifeFlowValue.Dependencies(values));
                        return merged;
                    }
                }
            }
            if (LifeResourceEvidence.IsCustom(callee.DeclaringType) && !callee.ContainsGenericParameters && relevance.Needed(callee))
            {
                var calleeCaptures = !useWorklist || state.Captures != null && PassesClosure(values) ? state.Captures : null;
                bool resultDiscarded = useWorklist && calleeCaptures == null
                    && !relevance.HasEffects(callee)
                    && !relevance.HasFunctionPointers(callee)
                    && pc + 1 < flow.Code.Count
                    && flow.Code[pc + 1].opcode == OpCodes.Pop
                    && flow.Checkpoint[pc + 1] < 0
                    && flow.Code[pc + 1].labels.Count == 0;
                if (resultDiscarded) return LifeFlowValue.Empty;
                var effects = new List<LifeDeathEffect>();
                long incomplete = incompletePaths;
                LifeFlowValue walked = Walk(callee, values, condition, callers, effects, calleeCaptures);
                deaths.AddRange(effects);
                if (callers.Count == 1 && incompletePaths == incomplete && effects.Count > 0 && effects.All(e => e.Receivers.Length == 1))
                {
                    LifeObjectPath[] recipients = effects.SelectMany(e => e.Receivers).Distinct().ToArray();
                    if (recipients.Select(p => p.PawnIdentity()).Distinct().Count() == 1)
                        AddSite(method, flow, pc, condition, recipients.OrderBy(p => p.Fields.Length).Take(1).ToArray(), values);
                }
                return walked;
            }
            if (LifePlatformAssemblies.Contains(callee.Module.Assembly))
                return LifeFlowValue.Dependencies(values);
            return LifeFlowValue.Empty;
        }

        private static bool PassesClosure(LifeFlowValue[] values)
        {
            for (int i = 0; i < values.Length; i++)
            {
                LifeFlowValue value = values[i];
                for (int c = 0; c < value.Constants.Length; c++)
                    if (value.Constants[c] is LifeDelegateCall) return true;
                LifeObjectPath[] paths = value.Paths;
                for (int j = 0; j < paths.Length; j++)
                    if (paths[j].Root is LifeClosureAllocation) return true;
            }
            return false;
        }

        private static int Index(CodeInstruction line, MethodInfo method)
        {
            string op = line.opcode.Name;
            char last = op[op.Length - 1];
            if (last >= '0' && last <= '3') return last - '0';
            if (line.operand is LocalBuilder local) return local.LocalIndex;
            if (line.operand is LocalVariableInfo variable) return variable.LocalIndex;
            if (line.operand is ParameterInfo parameter) return parameter.Position + (method.IsStatic ? 0 : 1);
            return Convert.ToInt32(line.operand);
        }
        private static bool IsDeath(MethodInfo method) =>
            typeof(Entity).IsAssignableFrom(method.DeclaringType) && (method.Name == "Kill" || method.Name == "Destroy" || method.Name == "Discard" || method.Name == "DeSpawn")
            || method.DeclaringType == typeof(Pawn_HealthTracker) && method.Name == "SetDead";
        private static bool IsDeadState(FieldInfo field, object value) => field?.DeclaringType == typeof(Pawn_HealthTracker)
            && field.Name == "healthState" && value is int state && state == (int)PawnHealthState.Dead;
        private static bool HasDeadState(FieldInfo field, LifeFlowValue stored)
        {
            if (field?.DeclaringType != typeof(Pawn_HealthTracker) || field.Name != "healthState") return false;
            for (int i = 0; i < stored.Constants.Length; i++)
                if (stored.Constants[i] is int state && state == (int)PawnHealthState.Dead) return true;
            return false;
        }
        private static bool HasReflectedDeadState(LifeFlowValue fieldValue, LifeFlowValue stored)
        {
            for (int fi = 0; fi < fieldValue.Constants.Length; fi++)
                if (fieldValue.Constants[fi] is FieldInfo field && HasDeadState(field, stored)) return true;
            return false;
        }
    }
}
