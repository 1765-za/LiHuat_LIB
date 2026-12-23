using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace LihuatLib.Mechanisms
{
    [Flags]
    internal enum LifeCallUse { None = 0, Value = 1, Death = 2, Unknown = 4, Deferred = 8, FunctionPointer = 16 }

    internal sealed class LifeCallRelevance
    {
        private sealed class BodyUse
        {
            internal readonly LifeCallUse Flags;
            internal readonly Type[] FieldOwners;
            internal readonly MethodInfo[] Calls;

            internal BodyUse(List<CodeInstruction> code)
            {
                HashSet<Type> owners = null;
                HashSet<MethodInfo> calls = null;
                foreach (CodeInstruction line in code)
                {
                    string opcode = line.opcode.Name;
                    if (line.opcode == OpCodes.Calli) Flags |= LifeCallUse.Unknown;
                    if (line.opcode == OpCodes.Ldftn || line.opcode == OpCodes.Ldvirtftn) Flags |= LifeCallUse.FunctionPointer;
                    if (opcode.StartsWith("ldarg", StringComparison.Ordinal)) Flags |= LifeCallUse.Value;
                    if (line.operand is FieldInfo field)
                    {
                        if (opcode == "ldfld" || opcode == "ldflda")
                            (owners ??= new HashSet<Type>()).Add(field.DeclaringType);
                        if (opcode == "stfld" && field.DeclaringType == typeof(Pawn_HealthTracker)) Flags |= LifeCallUse.Death;
                        if ((opcode == "stfld" || opcode == "stsfld") && typeof(Delegate).IsAssignableFrom(field.FieldType)) Flags |= LifeCallUse.Deferred;
                    }
                    if (!(line.operand is MethodInfo called)) continue;
                    foreach (ParameterInfo parameter in called.GetParameters())
                        if (typeof(Delegate).IsAssignableFrom(parameter.ParameterType)) Flags |= LifeCallUse.Deferred;
                    Type declaring = called.DeclaringType;
                    string name = called.Name;
                    if (typeof(Delegate).IsAssignableFrom(declaring) && name == "Invoke") Flags |= LifeCallUse.Deferred;
                    if (typeof(Entity).IsAssignableFrom(declaring) && (name == "Kill" || name == "Destroy" || name == "Discard" || name == "DeSpawn")
                        || declaring == typeof(Pawn_HealthTracker) && name == "SetDead") Flags |= LifeCallUse.Death;
                    else if (typeof(FieldInfo).IsAssignableFrom(declaring) && (name == "SetValue" || name == "SetValueDirect")
                        || typeof(MethodBase).IsAssignableFrom(declaring) && name == "Invoke") Flags |= LifeCallUse.Unknown;
                    else if (declaring == typeof(Hediff) && name == "get_Severity"
                        || declaring == typeof(HediffComp) && name == "get_Pawn"
                        || declaring.IsGenericType && (name == "get_Item" || name == "TryGetValue")) Flags |= LifeCallUse.Value;
                    else (calls ??= new HashSet<MethodInfo>()).Add(called);
                }
                FieldOwners = owners == null ? Type.EmptyTypes : new List<Type>(owners).ToArray();
                Calls = calls == null ? Array.Empty<MethodInfo>() : new List<MethodInfo>(calls).ToArray();
            }
        }

        // The decoded list identifies the immutable body shared by analyses of the same snapshot.
        private static readonly ConditionalWeakTable<List<CodeInstruction>, BodyUse> bodyUses = new();
        private readonly Type rootType;
        private readonly LifeIlReader reader;
        private readonly Dictionary<MethodInfo, LifeCallUse> cache = new Dictionary<MethodInfo, LifeCallUse>();
        internal int VisitedMethods;
        public LifeCallRelevance(Type rootType, LifeIlReader reader) { this.rootType = rootType; this.reader = reader; }

        public bool Needed(MethodInfo method)
        {
            LifeCallUse use = Inspect(method);
            Type result = method.ReturnType;
            bool trackedResult = result != typeof(void) && (!result.IsValueType || LifeResourceEvidence.ScalarState(result));
            return (use & (LifeCallUse.Death | LifeCallUse.Unknown | LifeCallUse.Deferred)) != 0 || trackedResult && (use & LifeCallUse.Value) != 0;
        }

        internal bool HasEffects(MethodInfo method) => (Inspect(method) & (LifeCallUse.Death | LifeCallUse.Unknown | LifeCallUse.Deferred)) != 0;
        internal bool HasFunctionPointers(MethodInfo method) => (Inspect(method) & LifeCallUse.FunctionPointer) != 0;

        private LifeCallUse Inspect(MethodInfo method)
        {
            if (cache.TryGetValue(method, out LifeCallUse found)) return found;
            LifeCallUse use = LifeCallUse.None;
            var visited = new HashSet<MethodInfo>();
            var pending = new Stack<MethodInfo>();
            pending.Push(method);
            try
            {
                while (pending.Count > 0)
                {
                    MethodInfo current = pending.Pop();
                    if (!visited.Add(current)) continue;
                    VisitedMethods++;
                    if (cache.TryGetValue(current, out LifeCallUse known)) { use |= known; continue; }
                    List<CodeInstruction> code = reader.Read(current);
                    if (code == null) { use |= LifeCallUse.Unknown; continue; }
                    BodyUse direct = bodyUses.GetValue(code, static body => new BodyUse(body));
                    use |= direct.Flags;
                    foreach (Type owner in direct.FieldOwners)
                        if (owner.IsAssignableFrom(rootType)) use |= LifeCallUse.Value;
                    foreach (MethodInfo called in direct.Calls)
                        if (LifeResourceEvidence.IsCustom(called.DeclaringType)) pending.Push(called);
                }
                cache[method] = use;
                return use;
            }
            catch (Exception) { return LifeCallUse.Unknown; }
        }
    }
}
