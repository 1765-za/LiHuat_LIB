using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace LihuatLib.Mechanisms
{
    [Flags]
    internal enum RegenerationEvidence { None = 0, Generation = 1, Spawn = 2, Removal = 4, Resurrection = 8, SnapshotKind = 16, Unknown = 32, WorldRegistration = 64, FixedKind = 128, SlotWrite = 256, InPlaceRecovery = 512 }
    internal sealed class RegenerationAnalysis
    {
        private readonly LifeIlReader reader;
        private readonly LifeIndirectCalls indirect;
        internal int Unreadable { get; private set; }
        internal HashSet<MethodInfo> Visited { get; } = new HashSet<MethodInfo>();
        private readonly Stack<MethodInfo> pending = new();
        private RegenerationEvidence result;
        private bool started;
        internal RegenerationAnalysis(LifeIlReader reader) { this.reader = reader; indirect = new LifeIndirectCalls(reader); }
        internal RegenerationEvidence Inspect(MethodInfo root, Func<MethodInfo, bool> available = null)
        {
            var visited = Visited;
            if (!started) { pending.Push(root); started = true; }
            var deferred = new List<MethodInfo>();
            while (pending.Count > 0)
            {
                MethodInfo method = pending.Pop();
                if (visited.Contains(method)) continue;
                if (available != null && !available(method)) { deferred.Add(method); continue; }
                visited.Add(method);
                var code = reader.Read(method);
                if (code == null) { Unreadable++; result |= RegenerationEvidence.Unknown; continue; }
                if (method == root && RestoresInPlace(root, code)) result |= RegenerationEvidence.InPlaceRecovery;
                Dictionary<CodeInstruction, MethodInfo> resolved = indirect.Find(code, method);
                foreach (var instruction in code)
                {
                    if (instruction.opcode == OpCodes.Ldfld && instruction.operand is FieldInfo field
                        && field.FieldType == typeof(PawnKindDef) && (LifeResourceEvidence.IsCustom(field.DeclaringType) || field.DeclaringType == typeof(Pawn)))
                        result |= RegenerationEvidence.SnapshotKind;
                    else if (instruction.opcode == OpCodes.Ldsfld && instruction.operand is FieldInfo staticKind
                        && staticKind.FieldType == typeof(PawnKindDef))
                        result |= RegenerationEvidence.FixedKind;
                    else if (instruction.opcode == OpCodes.Stfld && instruction.operand is FieldInfo written
                        && typeof(Pawn).IsAssignableFrom(written.FieldType)
                        && root.DeclaringType != null && written.DeclaringType != null
                        && written.DeclaringType.IsAssignableFrom(root.DeclaringType))
                        result |= RegenerationEvidence.SlotWrite;
                    if (!resolved.TryGetValue(instruction, out MethodInfo call))
                    {
                        if (instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt
                            || instruction.operand is not MethodInfo direct) continue;
                        call = direct;
                    }
                    Type type = call.DeclaringType;
                    if (type == typeof(PawnGenerator) && call.Name == nameof(PawnGenerator.GeneratePawn)) result |= RegenerationEvidence.Generation;
                    else if (type == typeof(GenSpawn) && call.Name == nameof(GenSpawn.Spawn)
                        || typeof(Thing).IsAssignableFrom(type) && call.Name == nameof(Thing.SpawnSetup)) result |= RegenerationEvidence.Spawn;
                    else if (type == typeof(WorldPawns) && call.Name == nameof(WorldPawns.PassToWorld)) result |= RegenerationEvidence.WorldRegistration;
                    else if (typeof(Entity).IsAssignableFrom(type) && call.Name == nameof(Thing.DeSpawn)) result |= RegenerationEvidence.Removal;
                    else if (type == typeof(ResurrectionUtility) && call.Name == nameof(ResurrectionUtility.TryResurrect)
                        || type == typeof(Pawn_HealthTracker) && call.Name == nameof(Pawn_HealthTracker.Notify_Resurrected)) result |= RegenerationEvidence.Resurrection;
                    else if (type == typeof(DefDatabase<PawnKindDef>) && (call.Name == nameof(DefDatabase<PawnKindDef>.GetNamed)
                        || call.Name == nameof(DefDatabase<PawnKindDef>.GetNamedSilentFail))
                        || type == typeof(PawnKindDef) && call.Name == nameof(PawnKindDef.Named))
                        result |= RegenerationEvidence.FixedKind;
                    else if (Follows(root, call))
                        pending.Push(call);
                }
            }
            foreach (MethodInfo method in deferred) pending.Push(method);
            return result;
        }
        // In-place recovery must be decided before a routine can detach a corpse's pawn.
        // Evidence is local to one pawn and one method, never combined across its callees.
        private static bool RestoresInPlace(MethodInfo method, List<CodeInstruction> code)
        {
            if (code.Count < 12 || method.ReturnType != typeof(bool) && method.ReturnType != typeof(void)
                || method.GetParameters() is not [{ ParameterType: var type }] || type != typeof(Pawn)) return false;
            int arg = method.IsStatic ? 0 : 1;
            bool resetDiscard = false, corpse = false, detached = false;
            FieldInfo testedState = null;
            for (int i = 2; i < code.Count; i++)
            {
                CodeInstruction line = code[i];
                if (line.opcode == OpCodes.Stfld && line.operand is FieldInfo field
                    && field.DeclaringType == typeof(Pawn) && field.Name == nameof(Pawn.markedForDiscard)
                    && MapSpawnSource.LoadedArgument(code[i - 2]) == arg && code[i - 1].opcode == OpCodes.Ldc_I4_0)
                    resetDiscard = true;
                if (line.opcode == OpCodes.Isinst && Equals(line.operand, typeof(Corpse))) corpse = true;
                if (line.opcode != OpCodes.Callvirt && line.opcode != OpCodes.Call || line.operand is not MethodInfo call) continue;

                if (MapSpawnSource.LoadedArgument(code[i - 1]) == arg)
                {
                    if (corpse && call.DeclaringType == typeof(ThingOwner) && call.Name == nameof(ThingOwner.Remove)
                        && i >= 3 && MapSpawnSource.LoadedArgument(code[i - 3]) == arg
                        && code[i - 2].opcode == OpCodes.Ldfld && code[i - 2].operand is FieldInfo holder
                        && holder.DeclaringType == typeof(Thing) && holder.Name == nameof(Thing.holdingOwner)) detached = true;
                    if (resetDiscard && detached && call.DeclaringType == typeof(MapPawns) && call.Name == nameof(MapPawns.RegisterPawn))
                        return true;
                }

                if (i < 3 || i + 2 >= code.Count || call.Name != "Invoke"
                    || call.DeclaringType != typeof(AccessTools.FieldRef<Pawn_HealthTracker, PawnHealthState>)
                    || code[i - 3].opcode != OpCodes.Ldsfld || code[i - 3].operand is not FieldInfo slot
                    || MapSpawnSource.LoadedArgument(code[i - 2]) != arg
                    || code[i - 1].opcode != OpCodes.Ldfld || code[i - 1].operand is not FieldInfo health
                    || health.DeclaringType != typeof(Pawn) || health.Name != nameof(Pawn.health)) continue;
                OpCode next = code[i + 1].opcode, end = code[i + 2].opcode;
                if (next == OpCodes.Ldind_U1 && (end == OpCodes.Brtrue || end == OpCodes.Brtrue_S
                    || end == OpCodes.Brfalse || end == OpCodes.Brfalse_S)) testedState = slot;
                if (slot == testedState && end == OpCodes.Stind_I1
                    && (code[i + 1].LoadsConstant((int)PawnHealthState.Down) || code[i + 1].LoadsConstant((int)PawnHealthState.Mobile)))
                    return true;
            }
            return false;
        }

        private static bool Follows(MethodInfo root, MethodInfo call)
        {
            if (!LifeResourceEvidence.IsCustom(call.DeclaringType) || !LifeIlReader.HasMetadataBody(call)) return false;
            if (call.Module.Assembly == root.Module.Assembly) return true;
            if (InfrastructureAssemblies.Contains(call.Module.Assembly)) return false;
            if (typeof(Pawn).IsAssignableFrom(call.ReturnType)) return true;
            foreach (ParameterInfo parameter in call.GetParameters())
            {
                Type type = parameter.ParameterType.IsByRef ? parameter.ParameterType.GetElementType() : parameter.ParameterType;
                if (typeof(Pawn).IsAssignableFrom(type) || type == typeof(PawnKindDef) || type == typeof(Map)
                    || type.IsClass && type.Assembly == root.Module.Assembly) return true;
            }
            return false;
        }
        internal static bool Proven(RegenerationEvidence evidence, bool snapshot, bool recordedIdentity = false, bool controllerSlot = false)
        {
            if ((evidence & RegenerationEvidence.Unknown) != 0) return false;
            if (controllerSlot)
                return (evidence & RegenerationEvidence.Generation) != 0
                    && (evidence & (RegenerationEvidence.Spawn | RegenerationEvidence.WorldRegistration)) != 0
                    && (evidence & RegenerationEvidence.SlotWrite) != 0
                    && (evidence & (RegenerationEvidence.FixedKind | RegenerationEvidence.SnapshotKind)) != 0;
            if (recordedIdentity)
                return (evidence & RegenerationEvidence.Generation) != 0
                    && (evidence & (RegenerationEvidence.Spawn | RegenerationEvidence.WorldRegistration)) != 0;
            if ((evidence & RegenerationEvidence.Resurrection) != 0) return true;
            const RegenerationEvidence restoration = RegenerationEvidence.Spawn | RegenerationEvidence.Removal;
            if ((evidence & RegenerationEvidence.Generation) == 0)
                return (evidence & restoration) == restoration;
            const RegenerationEvidence replacement = RegenerationEvidence.Generation | RegenerationEvidence.Spawn
                | RegenerationEvidence.Removal | RegenerationEvidence.SnapshotKind;
            return (evidence & replacement) == replacement;
        }
    }
}
