using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using LihuatLib.Core;
using RimWorld.Planet;
using Verse;

namespace LihuatLib.Mechanisms
{
    public static class ErasureObservers
    {
        private sealed class Mark { public int NextScan = -1; }
        private sealed record StaticPlan(FieldInfo[] Fields, FieldInfo[] PawnIndexes, MethodInfo[] Callbacks);
        private sealed class VictimState(Game game)
        {
            internal readonly Game Game = game;
            internal readonly ConditionalWeakTable<Pawn, Mark> Victims = new();
        }
        private sealed class VictimHolder
        {
            internal VictimState State = new(null);
        }
        private static readonly object victimLock = new();
        private static readonly IntPtr victimHandle = GCHandle.ToIntPtr(GCHandle.Alloc(new VictimHolder()));
        private static VictimHolder VictimsHolder => (VictimHolder)GCHandle.FromIntPtr(victimHandle).Target;
        private static Game game => Volatile.Read(ref VictimsHolder.State).Game;
        private static ConditionalWeakTable<Pawn, Mark> victims => Volatile.Read(ref VictimsHolder.State).Victims;
        private static readonly ConcurrentDictionary<Type, FieldInfo[]> fields = new();
        private static readonly Dictionary<Type, StaticPlan> staticLinks = new Dictionary<Type, StaticPlan>();
        private static readonly HashSet<Type> installedCallbacks = new HashSet<Type>();
        private static readonly LifeIlReader reader = new LifeIlReader();
        public static long RemovedReferences { get; private set; }
        public static long RemovedListeners { get; private set; }
        public static long LimitedScans { get; private set; }
        public static long Unreadable { get; private set; }

        private static VictimState CurrentGame()
        {
            Game current = Current.Game;
            VictimHolder holder = VictimsHolder;
            VictimState existing = Volatile.Read(ref holder.State);
            if (ReferenceEquals(existing.Game, current)) return existing;
            lock (victimLock)
            {
                existing = holder.State;
                if (ReferenceEquals(existing.Game, current)) return existing;
                var created = new VictimState(current);
                Volatile.Write(ref holder.State, created);
                return created;
            }
        }

        public static bool Contains(Pawn pawn)
        {
            if (pawn == null) return false;
            VictimState current = CurrentGame();
            return current.Victims.TryGetValue(pawn, out _)
                && LihuatGame.Current?.Lifecycle.AllowsErasureObservers(pawn) != false;
        }

        public static void Remember(Pawn pawn)
        {
            LibraryCapabilities.Require(LibraryCapability.Erasure);
            VictimState current = CurrentGame();
            if (pawn == null) return;
            current.Victims.TryAdd(pawn, new Mark());
            if (LibraryMod.RenderDefenseActive) RenderDefenseRegistry.SuppressThingInternal(pawn);
        }

        internal static FieldInfo[] Fields(Type type) => fields.GetOrAdd(type, static key => BuildFields(key));

        private static FieldInfo[] BuildFields(Type type)
        {
            var found = new List<FieldInfo>();
            for (Type current = type; LifeResourceEvidence.IsCustom(current); current = current.BaseType)
                found.AddRange(current.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .Where(f => !f.FieldType.IsPointer && !f.FieldType.IsValueType && f.FieldType != typeof(string)));
            return found.ToArray();
        }

        internal static Pawn UniqueOwner(object value) => ErasureOwnership.Resolve(value);

        private static StaticPlan StaticLinks(Type type)
        {
            if (staticLinks.TryGetValue(type, out StaticPlan result)) return result;
            var found = new HashSet<FieldInfo>();
            var callbacks = new List<MethodInfo>();
            var pending = new Queue<MethodInfo>(type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
            var seen = new HashSet<MethodInfo>();
            while (pending.Count > 0 && seen.Count < 96)
            {
                MethodInfo method = pending.Dequeue();
                if (!seen.Add(method) || method.IsAbstract || method.ContainsGenericParameters) continue;
                try
                {
                    if (method.GetParameters().Any(ErasureCallbackIl.TargetArgument)) callbacks.Add(method);
                    var code = reader.Read(method);
                    if (code == null) { Unreadable++; continue; }
                    foreach (var line in code)
                    {
                        if ((line.opcode == OpCodes.Ldsfld || line.opcode == OpCodes.Ldsflda) && line.operand is FieldInfo field
                            && LifeResourceEvidence.IsCustom(field.DeclaringType) && !field.FieldType.IsValueType && field.FieldType != typeof(string)) found.Add(field);
                        if (line.operand is MethodInfo called && called.Module.Assembly == type.Assembly && !seen.Contains(called)) pending.Enqueue(called);
                    }
                }
                catch (Exception) { Unreadable++; }
            }
            if (pending.Count > 0) LimitedScans++;
            return staticLinks[type] = new StaticPlan(found.ToArray(),
                found.Where(f => ErasureCollectionEntries.IsPawnIndex(f.FieldType)).ToArray(), callbacks.ToArray());
        }

        public static void Stop(Pawn pawn)
        {
            LibraryCapabilities.Require(LibraryCapability.Erasure);
            CurrentGame();
            Remember(pawn);
            if (LihuatGame.Current?.Lifecycle.AllowsErasureObservers(pawn) == false) return;
            Mark mark = victims.GetValue(pawn, _ => new Mark());
            int now = Find.TickManager.TicksGame;
            if (now < mark.NextScan) return;
            mark.NextScan = now + 60;
            RegenerationRecordScribe.CaptureLineage(pawn);
            List<object> roots = Roots(pawn);
            ClearRecoveryIndexes(pawn, roots);
            var scan = new Scan(pawn);
            foreach (object root in roots) scan.DirectCallbacks(root);
            foreach (object root in roots) scan.Visit(root, 0);
            if (scan.Limited) LimitedScans++;
        }

        public static void ClearRecoveryIndexes(Pawn pawn)
        {
            LibraryCapabilities.Require(LibraryCapability.Erasure);
            CurrentGame();
            if (pawn == null || LihuatGame.Current?.Lifecycle.AllowsErasureObservers(pawn) == false) return;
            ClearRecoveryIndexes(pawn, Roots(pawn));
        }

        private static void ClearRecoveryIndexes(Pawn pawn, List<object> roots)
        {
            // A large observer graph must not spend the budget for another component's direct Pawn index.
            var fieldsSeen = new HashSet<FieldInfo>();
            var indexes = new HashSet<object>(ReferenceIdentity<object>.Instance);
            foreach (object root in roots)
            {
                Type type = root?.GetType();
                if (!LifeResourceEvidence.IsCustom(type)) continue;
                foreach (FieldInfo field in Fields(type))
                    if (ErasureCollectionEntries.IsPawnIndex(field.FieldType)) Remove(field, root);
                foreach (FieldInfo field in StaticLinks(type).PawnIndexes)
                    if (fieldsSeen.Add(field)) Remove(field, null);
            }

            void Remove(FieldInfo field, object owner)
            {
                try
                {
                    object index = field.GetValue(owner);
                    if (index != null && !MapRegistryMutation.IsEngineCollection(index, pawn) && indexes.Add(index))
                        RemovedReferences += ErasureCollectionEntries.RemovePawn(index, field.FieldType, pawn);
                }
                catch (Exception) { Unreadable++; }
            }
        }

        private static List<object> Roots(Pawn pawn)
        {
            var roots = new List<object>();
            foreach (ThingComp comp in pawn.AllComps) roots.Add(comp);
            if (pawn.health?.hediffSet != null)
                foreach (Hediff hediff in pawn.health.hediffSet.hediffs)
                {
                    roots.Add(hediff);
                    if (hediff is HediffWithComps withComps && withComps.comps != null)
                        foreach (HediffComp comp in withComps.comps) roots.Add(comp);
                }
            if (game != null) foreach (GameComponent component in game.components) roots.Add(component);
            if (Find.World != null) foreach (WorldComponent component in Find.World.components) roots.Add(component);
            foreach (Map map in Find.Maps) foreach (MapComponent component in map.components) roots.Add(component);
            return roots;
        }

        private sealed class Scan
        {
            private readonly Pawn pawn;
            private readonly HashSet<object> visited = new HashSet<object>(ReferenceIdentity<object>.Instance);
            private readonly HashSet<Type> statics = new HashSet<Type>();
            private int remaining = 4096;
            public bool Limited;
            public Scan(Pawn pawn) { this.pawn = pawn; }
            private bool Step() { if (remaining-- > 0) return true; Limited = true; return false; }
            private bool Bound(object value) => value != null && ReferenceEquals(UniqueOwner(value), pawn);

            public void DirectCallbacks(object value)
            {
                if (value == null) return;
                foreach (FieldInfo field in Fields(value.GetType()))
                {
                    if (field.IsInitOnly || !typeof(Delegate).IsAssignableFrom(field.FieldType)) continue;
                    try
                    {
                        if (!(field.GetValue(value) is Delegate work)) continue;
                        Delegate filtered = Filter(work, false);
                        if (!ReferenceEquals(work, filtered)) field.SetValue(value, filtered);
                    }
                    catch (Exception) { Unreadable++; }
                }
            }

            private Delegate Filter(Delegate work, bool inspectTargets = true)
            {
                Delegate[] callbacks = work.GetInvocationList();
                bool changed = false;
                for (int i = 0; i < callbacks.Length; i++)
                {
                    if (!Step()) break;
                    Delegate call = callbacks[i];
                    if (CollectionIdentityMethod.Matches(call.Method)) continue;
                    ErasureCallbacks.Install(call.Method);
                    if (Bound(call.Target))
                    {
                        ErasureCallbacks.Install(call.Target.GetType());
                        callbacks[i] = null;
                        changed = true;
                        RemovedListeners++;
                    }
                    else
                    {
                        callbacks[i] = ErasureDelegateGate.Wrap(call);
                        changed |= !ReferenceEquals(callbacks[i], call);
                        if (inspectTargets) Visit(call.Target, 1);
                    }
                }
                return changed ? Delegate.Combine(callbacks.Where(callback => callback != null).ToArray()) : work;
            }

            public void Visit(object value, int depth)
            {
                if (value == null || value is Pawn || value is Def || value is Map || value is World || value is Game || value is string) return;
                if (depth > 6) { Limited = true; return; }
                if (!Step() || !visited.Add(value)) return;
                Type type = value.GetType();
                if (ErasureWeakTable.TryTake(value, pawn, out object authority))
                {
                    if (authority != null) { RemovedReferences++; Visit(authority, depth + 1); }
                    return;
                }
                bool collection = type.Assembly == typeof(List<>).Assembly || type.Assembly == typeof(HashSet<>).Assembly;
                if (collection && ErasureDictionaryEntries.TryCapture(value, out ErasureDictionaryEntries.Snapshot snapshot))
                {
                    foreach (ErasureDictionaryEntries.Entry item in snapshot.Entries)
                    {
                        if (item == null) continue;
                        if (!Step()) break;
                        bool bound = Bound(item.Key) || Bound(item.Value);
                        Visit(item.Key, depth + 1);
                        Visit(item.Value, depth + 1);
                        if (!bound) continue;
                        if (!snapshot.Remove(item.Index)) { Limited = true; break; }
                        RemovedReferences++;
                    }
                    return;
                }
                if (collection && value is IDictionary dictionary)
                {
                    var remove = new List<object>();
                    foreach (DictionaryEntry item in dictionary)
                    {
                        if (!Step()) break;
                        bool bound = Bound(item.Key) || Bound(item.Value);
                        Visit(item.Value, depth + 1);
                        if (bound) remove.Add(item.Key);
                    }
                    if (!dictionary.IsReadOnly && !dictionary.IsFixedSize)
                        foreach (object key in remove) { dictionary.Remove(key); RemovedReferences++; }
                    return;
                }
                if (collection && value is IList list)
                {
                    if (MapRegistryMutation.IsEngineCollection(list, pawn)) return;
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (!Step()) break;
                        object item = list[i];
                        if (item is Delegate call)
                        {
                            Delegate filtered = Filter(call);
                            if (!list.IsReadOnly) list[i] = filtered;
                            if (filtered == null && !list.IsReadOnly && !list.IsFixedSize) list.RemoveAt(i);
                        }
                        else
                        {
                            Visit(item, depth + 1);
                            if (Bound(item) && !list.IsReadOnly && !list.IsFixedSize)
                            {
                                if (!ErasureCollectionEntries.Remove(list, item)) list.RemoveAt(i);
                                RemovedReferences++;
                                i = Math.Min(i, list.Count);
                            }
                        }
                    }
                    return;
                }
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HashSet<>) && value is IEnumerable entries)
                {
                    if (MapRegistryMutation.IsEngineCollection(value, pawn)) return;
                    var bound = new List<object>();
                    foreach (object item in entries)
                    {
                        if (!Step()) break;
                        Visit(item, depth + 1);
                        if (Bound(item)) bound.Add(item);
                    }
                    foreach (object item in bound) if (ErasureCollectionEntries.Remove(value, item)) RemovedReferences++;
                    return;
                }
                if (!LifeResourceEvidence.IsCustom(type)) return;
                if (Bound(value)) ErasureCallbacks.Install(type);
                foreach (FieldInfo field in Fields(type)) ReadField(field, value, depth);
                if (statics.Add(type))
                {
                    StaticPlan plan = StaticLinks(type);
                    if (installedCallbacks.Add(type))
                        foreach (MethodInfo callback in plan.Callbacks) ErasureCallbacks.Install(callback);
                    foreach (FieldInfo field in plan.Fields) ReadField(field, null, depth);
                }
            }

            private void ReadField(FieldInfo field, object owner, int depth)
            {
                if (!Step()) return;
                try
                {
                    object child = field.GetValue(owner);
                    if (child is Delegate work)
                    {
                        Delegate filtered = Filter(work);
                        if (!ReferenceEquals(work, filtered) && !field.IsInitOnly) field.SetValue(owner, filtered);
                    }
                    else Visit(child, depth + 1);
                }
                catch (Exception) { Unreadable++; }
            }
        }
    }
}
