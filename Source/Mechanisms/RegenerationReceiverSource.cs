using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class RegenerationReceiverSource
    {
        private sealed class RecoveryGraph
        {
            internal readonly Dictionary<MethodInfo, List<MethodInfo>> Callers = new();
            internal readonly HashSet<MethodInfo> ChecksVitality = new();
        }

        private static readonly ConcurrentDictionary<Type, HashSet<FieldInfo>> members = new();
        private static readonly ConcurrentDictionary<Type, RecoveryGraph> recoveryGraphs = new();
        private static readonly ConcurrentDictionary<MethodInfo, (FieldInfo Field, bool ControllerSlot)> receiverCache = new();
        private static volatile bool startupCacheActive = true;

        internal static void ClearStartupCache()
        {
            startupCacheActive = false;
            receiverCache.Clear();
            recoveryGraphs.Clear();
        }

        private static HashSet<FieldInfo> PawnFields(Type type) => members.GetOrAdd(type, static t =>
        {
            var fields = new HashSet<FieldInfo>();
            for (Type cursor = t; LifeResourceEvidence.IsCustom(cursor); cursor = cursor.BaseType)
                foreach (FieldInfo field in cursor.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (typeof(Pawn).IsAssignableFrom(field.FieldType)) fields.Add(field);
            return fields;
        });

        internal static FieldInfo FindReceiver(MethodInfo method, out bool controllerSlot)
        {
            controllerSlot = false;
            Type type = method.DeclaringType;
            if (method.IsStatic || !LifeResourceEvidence.IsCustom(type)) return null;
            HashSet<FieldInfo> fields = PawnFields(type);
            if (fields.Count == 0) return null;
            if (startupCacheActive && !RuntimeDynamicVerification.IsMethodMutated(method)
                && receiverCache.TryGetValue(method, out var cached))
            {
                controllerSlot = cached.ControllerSlot;
                return cached.Field;
            }
            FieldInfo result = ComputeReceiver(method, type, fields, out controllerSlot);
            if (startupCacheActive && !RuntimeDynamicVerification.IsMethodMutated(method))
                receiverCache.TryAdd(method, (result, controllerSlot));
            return result;
        }

        private static FieldInfo ComputeReceiver(MethodInfo method, Type type, HashSet<FieldInfo> fields, out bool controllerSlot)
        {
            controllerSlot = false;
            var reader = new LifeIlReader();
            List<CodeInstruction> code = null;
            if (fields.Count == 1)
            {
                bool hasKindParam = false;
                ParameterInfo[] parameters = method.GetParameters();
                for (int i = 0; i < parameters.Length; i++)
                    if (parameters[i].ParameterType == typeof(PawnKindDef)) { hasKindParam = true; break; }
                if (!hasKindParam)
                {
                    bool canHaveStore = true;
                    if (NativePePrescan.TryGetVerifiedModuleCached(method.Module.Assembly, out NativePeModule pe)
                        && !pe.Limited && method.Module == method.Module.Assembly.ManifestModule
                        && !RuntimeDynamicVerification.IsMethodMutated(method)
                        && pe.TryGetMethod(method.MetadataToken, out PeMethodRecord rec)
                        && (rec.Flags & (uint)(PeMethodFlags.HasStore | PeMethodFlags.InvalidIl)) == 0)
                    {
                        canHaveStore = false;
                    }
                    if (canHaveStore)
                    {
                        code = reader.Read(method);
                        if (code == null) return null;
                        FieldInfo slot = null;
                        foreach (FieldInfo f in fields) { slot = f; break; }
                        if (MatchesSlot(type, slot, method, code, reader))
                        {
                            controllerSlot = true;
                            return slot;
                        }
                    }
                }
            }
            code ??= reader.Read(method);
            return code == null ? null : MatchDirectField(fields, code);
        }

        private static FieldInfo MatchDirectField(HashSet<FieldInfo> fields, List<CodeInstruction> code)
        {
            FieldInfo selected = null, touched = null;
            for (int i = 0; i < code.Count; i++)
            {
                var line = code[i];
                OpCode op = line.opcode;
                if ((op == OpCodes.Starg || op == OpCodes.Starg_S || op == OpCodes.Ldarga || op == OpCodes.Ldarga_S)
                    && Convert.ToInt32(line.operand) == 0) return null;
                if (line.operand is not FieldInfo field || !fields.Contains(field)
                    || op != OpCodes.Ldfld && op != OpCodes.Ldflda && op != OpCodes.Stfld) continue;
                if (op == OpCodes.Stfld) continue;
                if (touched != null && touched != field) return null;
                touched = field;
                int receiver = i - 1;
                while (receiver >= 0 && code[receiver].opcode == OpCodes.Nop) receiver--;
                if (receiver < 0 || MapSpawnSource.LoadedArgument(code[receiver]) != 0 || line.labels.Count != 0) return null;
                selected = field;
            }
            return selected;
        }

        private static bool MatchesSlot(Type type, FieldInfo slot, MethodInfo method, List<CodeInstruction> code, LifeIlReader reader)
        {
            bool writesSlot = false;
            for (int i = 0; i < code.Count; i++)
            {
                CodeInstruction line = code[i];
                OpCode op = line.opcode;
                if ((op == OpCodes.Starg || op == OpCodes.Starg_S || op == OpCodes.Ldarga || op == OpCodes.Ldarga_S)
                    && Convert.ToInt32(line.operand) == 0) return false;
                if (op == OpCodes.Stfld && Equals(line.operand, slot)) writesSlot = true;
            }
            return writesSlot && HasRecoveryTrigger(type, slot, method, code, reader);
        }

        internal static FieldInfo Find(MethodInfo method)
        {
            Type type = method.DeclaringType;
            if (method.IsStatic || !LifeResourceEvidence.IsCustom(type)) return null;
            HashSet<FieldInfo> fields = PawnFields(type);
            if (fields.Count == 0) return null;
            var code = new LifeIlReader().Read(method);
            return code == null ? null : MatchDirectField(fields, code);
        }

        internal static FieldInfo FindSlot(MethodInfo method)
        {
            Type type = method.DeclaringType;
            if (method.IsStatic || !LifeResourceEvidence.IsCustom(type)) return null;
            HashSet<FieldInfo> fields = PawnFields(type);
            if (fields.Count != 1) return null;
            foreach (ParameterInfo parameter in method.GetParameters())
                if (parameter.ParameterType == typeof(PawnKindDef)) return null;
            FieldInfo slot = null;
            foreach (FieldInfo f in fields) { slot = f; break; }
            var reader = new LifeIlReader();
            List<CodeInstruction> code = reader.Read(method);
            return code != null && MatchesSlot(type, slot, method, code, reader) ? slot : null;
        }

        private static bool HasRecoveryTrigger(Type type, FieldInfo slot, MethodInfo target, List<CodeInstruction> targetCode, LifeIlReader reader)
        {
            if (ChecksSlotVitality(targetCode, slot)) return true;
            RecoveryGraph graph = GetRecoveryGraph(type, slot, reader);
            MethodInfo root = MethodIdentity.Declaration(target);
            var visited = new HashSet<MethodInfo> { root };
            var queue = new Queue<(MethodInfo Method, int Depth)>();
            queue.Enqueue((root, 0));
            while (queue.Count > 0)
            {
                var (current, depth) = queue.Dequeue();
                if (depth >= 3 || !graph.Callers.TryGetValue(current, out List<MethodInfo> callers)) continue;
                for (int i = 0; i < callers.Count; i++)
                {
                    MethodInfo caller = callers[i];
                    if (graph.ChecksVitality.Contains(caller)) return true;
                    if (visited.Add(caller)) queue.Enqueue((caller, depth + 1));
                }
            }
            return false;
        }

        private static RecoveryGraph GetRecoveryGraph(Type type, FieldInfo slot, LifeIlReader reader)
        {
            if (recoveryGraphs.TryGetValue(type, out RecoveryGraph cached)) return cached;
            var graph = new RecoveryGraph();
            var hierarchy = new HashSet<Type>();
            for (Type cursor = type; LifeResourceEvidence.IsCustom(cursor); cursor = cursor.BaseType) hierarchy.Add(cursor);
            foreach (Type cursor in hierarchy)
            {
                foreach (MethodInfo method in StartupMetadataIndex.DeclaredMethods(cursor))
                {
                    if (method.IsStatic || method.ContainsGenericParameters || !LifeIlReader.HasMetadataBody(method)) continue;
                    List<CodeInstruction> code = reader.Read(method);
                    if (code == null) continue;
                    MethodInfo caller = MethodIdentity.Declaration(method);
                    if (ChecksSlotVitality(code, slot)) graph.ChecksVitality.Add(caller);
                    for (int i = 0; i < code.Count; i++)
                    {
                        OpCode op = code[i].opcode;
                        if (op != OpCodes.Call && op != OpCodes.Callvirt || code[i].operand is not MethodInfo called) continue;
                        if (called.DeclaringType == null || !hierarchy.Contains(called.DeclaringType)) continue;
                        MethodInfo callee = MethodIdentity.Declaration(called);
                        if (!graph.Callers.TryGetValue(callee, out List<MethodInfo> list))
                            graph.Callers.Add(callee, list = new List<MethodInfo>());
                        if (!list.Contains(caller)) list.Add(caller);
                    }
                }
            }
            recoveryGraphs.TryAdd(type, graph);
            return graph;
        }

        private static bool ChecksSlotVitality(List<CodeInstruction> code, FieldInfo slot)
        {
            bool readsSlot = false;
            bool checksAbsenceOrLife = false;
            for (int i = 0; i < code.Count; i++)
            {
                CodeInstruction line = code[i];
                if (line.opcode == OpCodes.Ldfld && Equals(line.operand, slot))
                {
                    readsSlot = true;
                    int next = i + 1;
                    while (next < code.Count && code[next].opcode == OpCodes.Nop) next++;
                    if (next < code.Count)
                    {
                        OpCode nextOp = code[next].opcode;
                        if (nextOp == OpCodes.Brfalse || nextOp == OpCodes.Brfalse_S
                            || nextOp == OpCodes.Brtrue || nextOp == OpCodes.Brtrue_S
                            || nextOp == OpCodes.Ldnull || nextOp == OpCodes.Ceq || nextOp == OpCodes.Cgt_Un)
                            checksAbsenceOrLife = true;
                    }
                }
                else if ((line.opcode == OpCodes.Call || line.opcode == OpCodes.Callvirt) && line.operand is MethodInfo call)
                {
                    Type declaring = call.DeclaringType;
                    if (declaring == typeof(Thing) && (call.Name == "get_Destroyed" || call.Name == "get_Discarded" || call.Name == "get_Spawned")
                        || declaring == typeof(Pawn) && (call.Name == "get_Dead" || call.Name == "get_DeadOrDowned")
                        || declaring == typeof(Pawn_HealthTracker) && call.Name == "get_Dead"
                        || declaring == typeof(ThingUtility) && call.Name == nameof(ThingUtility.DestroyedOrNull))
                        checksAbsenceOrLife = true;
                }
            }
            return readsSlot && checksAbsenceOrLife;
        }
    }
}
