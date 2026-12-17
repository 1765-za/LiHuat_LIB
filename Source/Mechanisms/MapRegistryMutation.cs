using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using LihuatLib.Core;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace LihuatLib.Mechanisms
{
    internal static class MapRegistryMutation
    {
        private static readonly Dictionary<MethodInfo, MethodInfo> targets = CreateTargets();
        private static readonly MethodInfo fieldGetValue = AccessTools.Method(typeof(FieldInfo), nameof(FieldInfo.GetValue), new[] { typeof(object) });
        private static long blocked;
        internal static long Blocked => Interlocked.Read(ref blocked);

        private static Dictionary<MethodInfo, MethodInfo> CreateTargets()
        {
            var result = new Dictionary<MethodInfo, MethodInfo>
            {
                { AccessTools.Method(typeof(List<Thing>), nameof(List<Thing>.Add)), AccessTools.Method(typeof(MapRegistryMutation), nameof(AddThing)) },
                { AccessTools.Method(typeof(List<Thing>), nameof(List<Thing>.Insert)), AccessTools.Method(typeof(MapRegistryMutation), nameof(InsertThing)) },
                { AccessTools.Method(typeof(ICollection<Thing>), nameof(ICollection<Thing>.Add)), AccessTools.Method(typeof(MapRegistryMutation), nameof(CollectionAddThing)) },
                { AccessTools.Method(typeof(IList<Thing>), nameof(IList<Thing>.Insert)), AccessTools.Method(typeof(MapRegistryMutation), nameof(ListInsertThing)) },
                { AccessTools.Method(typeof(List<Pawn>), nameof(List<Pawn>.Add)), AccessTools.Method(typeof(MapRegistryMutation), nameof(AddPawn)) },
                { AccessTools.Method(typeof(List<Pawn>), nameof(List<Pawn>.Insert)), AccessTools.Method(typeof(MapRegistryMutation), nameof(InsertPawn)) },
                { AccessTools.Method(typeof(ICollection<Pawn>), nameof(ICollection<Pawn>.Add)), AccessTools.Method(typeof(MapRegistryMutation), nameof(CollectionAddPawn)) },
                { AccessTools.Method(typeof(IList<Pawn>), nameof(IList<Pawn>.Insert)), AccessTools.Method(typeof(MapRegistryMutation), nameof(ListInsertPawn)) },
                { AccessTools.Method(typeof(HashSet<IAttackTarget>), nameof(HashSet<IAttackTarget>.Add)), AccessTools.Method(typeof(MapRegistryMutation), nameof(AddAttackTarget)) },
                { AccessTools.Method(typeof(ICollection<IAttackTarget>), nameof(ICollection<IAttackTarget>.Add)), AccessTools.Method(typeof(MapRegistryMutation), nameof(CollectionAddAttackTarget)) },
                { AccessTools.Method(typeof(HashSet<Pawn>), nameof(HashSet<Pawn>.Add)), AccessTools.Method(typeof(MapRegistryMutation), nameof(AddWorldPawn)) }
            };
            return result;
        }

        internal static MethodInfo Replacement(MethodInfo method) => method != null ? targets.GetValueOrDefault(method) : null;

        internal static bool IsRegistryType(Type type)
        {
            if (type == null) return false;
            if (type.IsByRef || type.IsArray) type = type.GetElementType();
            if (type == null) return false;
            return type == typeof(MapPawns) || type == typeof(ListerThings) || type == typeof(ThingGrid)
                || type == typeof(DynamicDrawManager) || type == typeof(TooltipGiverList)
                || type == typeof(TickList) || type == typeof(TickManager)
                || type == typeof(AttackTargetsCache) || type == typeof(WorldPawns)
                || typeof(ThingOwner).IsAssignableFrom(type);
        }

        internal static bool TouchesRegistrySignature(MethodInfo method)
        {
            if (method == null) return false;
            if (IsRegistryType(method.DeclaringType) || IsRegistryType(method.ReturnType) || method.ReturnType == typeof(Map)) return true;
            foreach (ParameterInfo parameter in method.GetParameters())
            {
                Type type = parameter.ParameterType;
                if (IsRegistryType(type) || type == typeof(Map)) return true;
            }
            return false;
        }

        internal static bool TouchesRegistryMethod(MethodInfo called)
        {
            if (called == null) return false;
            if (called == fieldGetValue) return true;
            if (IsRegistryType(called.DeclaringType) || IsRegistryType(called.ReturnType)) return true;
            foreach (ParameterInfo parameter in called.GetParameters())
                if (IsRegistryType(parameter.ParameterType)) return true;
            return false;
        }

        internal static bool RequiresGuard(MethodInfo method, List<CodeInstruction> code)
        {
            if (method == null || code == null) return false;
            bool hasInsert = false;
            bool hasRegistry = false;
            if (IsRegistryType(method.DeclaringType) || IsRegistryType(method.ReturnType)) hasRegistry = true;
            if (!hasRegistry)
                foreach (ParameterInfo parameter in method.GetParameters())
                    if (IsRegistryType(parameter.ParameterType)) { hasRegistry = true; break; }
            for (int i = 0; i < code.Count; i++)
            {
                CodeInstruction line = code[i];
                if ((line.opcode == OpCodes.Call || line.opcode == OpCodes.Callvirt) && line.operand is MethodInfo called)
                {
                    if (!hasInsert && targets.ContainsKey(called)) hasInsert = true;
                    if (!hasRegistry && TouchesRegistryMethod(called)) hasRegistry = true;
                }
                else if (!hasRegistry && line.operand is FieldInfo field
                    && (IsRegistryType(field.DeclaringType) || IsRegistryType(field.FieldType)))
                {
                    hasRegistry = true;
                }
                if (hasInsert && hasRegistry) return true;
            }
            return false;
        }

        private static bool Blocks(Pawn pawn)
        {
            if (pawn == null || OperationScope.Terminates(pawn) || DeveloperExecution.Allows(pawn)) return false;
            if (ErasureObservers.Contains(pawn)) return true;
            LihuatGame game = LihuatGame.Current;
            if (game == null) return false;
            if (game.Lifecycle.DeniesDirectRegistration(pawn)) return true;
            return (PawnLife.Dead(pawn) || pawn.Discarded) && !game.Admission.AllowsArrival(pawn);
        }

        internal static bool IsEngineCollection(object value, Pawn hint = null) => value switch
        {
            List<Thing> things => OwnsThingList(things, hint),
            List<Pawn> pawns => OwnsPawnList(pawns),
            HashSet<IAttackTarget> targets => OwnsAttackTargetSet(targets),
            HashSet<Pawn> pawnSet => OwnsPawnSet(pawnSet),
            _ => false
        };

        private static bool OwnsThingList(List<Thing> list, Pawn pawn)
        {
            if (RegistrationStorage.OwnsTickThingList(list)) return true;
            List<Map> maps = Find.Maps;
            if (maps != null)
            {
                IntVec3 cellHint = pawn != null ? MapRegistrationStorage.PositionOf(pawn) : IntVec3.Invalid;
                ThingDef defHint = pawn?.def;
                for (int i = 0; i < maps.Count; i++)
                    if (MapRegistrationStorage.OwnsThingListFast(maps[i], list, defHint, cellHint)) return true;
                for (int i = 0; i < maps.Count; i++)
                    if (MapRegistrationStorage.OwnsThingGridList(maps[i], list)) return true;
            }
            return false;
        }

        private static bool OwnsPawnList(List<Pawn> list)
        {
            List<Map> maps = Find.Maps;
            if (maps != null)
                for (int i = 0; i < maps.Count; i++)
                    if (MapRegistrationStorage.OwnsPawnList(maps[i], list)) return true;
            return false;
        }

        private static bool OwnsAttackTargetSet(HashSet<IAttackTarget> set)
        {
            List<Map> maps = Find.Maps;
            if (maps != null)
                for (int i = 0; i < maps.Count; i++)
                    if (MapRegistrationStorage.OwnsAttackTargetSet(maps[i], set)) return true;
            return false;
        }

        private static bool OwnsPawnSet(HashSet<Pawn> set)
        {
            if (WorldRegistrationStorage.OwnsSet(Find.WorldPawns, set)) return true;
            List<Map> maps = Find.Maps;
            if (maps != null)
                for (int i = 0; i < maps.Count; i++)
                    if (MapRegistrationStorage.OwnsPawnTargetSet(maps[i], set)) return true;
            return false;
        }

        public static void AddThing(List<Thing> list, Thing item)
        {
            if (list == null) throw new NullReferenceException();
            if (item is Pawn pawn && Blocks(pawn) && OwnsThingList(list, pawn))
            {
                Interlocked.Increment(ref blocked);
                return;
            }
            list.Add(item);
        }

        public static void InsertThing(List<Thing> list, int index, Thing item)
        {
            if (list == null) throw new NullReferenceException();
            if (item is Pawn pawn && Blocks(pawn) && OwnsThingList(list, pawn))
            {
                Interlocked.Increment(ref blocked);
                return;
            }
            list.Insert(index, item);
        }

        public static void CollectionAddThing(ICollection<Thing> collection, Thing item)
        {
            if (collection is List<Thing> list) AddThing(list, item);
            else collection.Add(item);
        }

        public static void ListInsertThing(IList<Thing> list, int index, Thing item)
        {
            if (list is List<Thing> concrete) InsertThing(concrete, index, item);
            else list.Insert(index, item);
        }

        public static void AddPawn(List<Pawn> list, Pawn pawn)
        {
            if (list == null) throw new NullReferenceException();
            if (Blocks(pawn) && OwnsPawnList(list))
            {
                Interlocked.Increment(ref blocked);
                return;
            }
            list.Add(pawn);
        }

        public static void InsertPawn(List<Pawn> list, int index, Pawn pawn)
        {
            if (list == null) throw new NullReferenceException();
            if (Blocks(pawn) && OwnsPawnList(list))
            {
                Interlocked.Increment(ref blocked);
                return;
            }
            list.Insert(index, pawn);
        }

        public static void CollectionAddPawn(ICollection<Pawn> collection, Pawn pawn)
        {
            if (collection is List<Pawn> list) AddPawn(list, pawn);
            else collection.Add(pawn);
        }

        public static void ListInsertPawn(IList<Pawn> list, int index, Pawn pawn)
        {
            if (list is List<Pawn> concrete) InsertPawn(concrete, index, pawn);
            else list.Insert(index, pawn);
        }

        public static bool AddAttackTarget(HashSet<IAttackTarget> set, IAttackTarget target)
        {
            if (set == null) throw new NullReferenceException();
            if (target is Pawn pawn && Blocks(pawn) && OwnsAttackTargetSet(set))
            {
                Interlocked.Increment(ref blocked);
                return false;
            }
            return set.Add(target);
        }

        public static void CollectionAddAttackTarget(ICollection<IAttackTarget> collection, IAttackTarget target)
        {
            if (collection is HashSet<IAttackTarget> set) AddAttackTarget(set, target);
            else collection.Add(target);
        }

        public static bool AddWorldPawn(HashSet<Pawn> set, Pawn pawn)
        {
            if (set == null) throw new NullReferenceException();
            if (Blocks(pawn) && OwnsPawnSet(set))
            {
                Interlocked.Increment(ref blocked);
                return false;
            }
            return set.Add(pawn);
        }
    }
}
