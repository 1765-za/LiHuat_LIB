using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Verse;

namespace LihuatLib.Loading
{
    internal sealed class DefinitionRegistry
    {
        internal sealed class Database
        {
            internal readonly FieldInfo[] Fields;
            internal readonly Func<object>[] FieldReaders;
            internal readonly object[] LastCollections;
            internal readonly CollectionOwner[] LastOwners;
            internal readonly ConcurrentDictionary<string, Def> Accepted = new(StringComparer.Ordinal);
            internal bool PopulatedFromMods;
            internal Database(Type type)
            {
                Fields = type.GetFields(BindingFlags.Static | BindingFlags.NonPublic)
                    .Where(field => typeof(IList).IsAssignableFrom(field.FieldType) || typeof(IDictionary).IsAssignableFrom(field.FieldType)).ToArray();
                FieldReaders = new Func<object>[Fields.Length];
                for (int i = 0; i < Fields.Length; i++)
                    FieldReaders[i] = BuildStaticReader(Fields[i]);
                LastCollections = new object[Fields.Length];
                LastOwners = new CollectionOwner[Fields.Length];
            }
        }

        internal sealed class CollectionOwner
        {
            internal readonly object Owner;
            internal readonly bool Structural;
            internal readonly Func<object, Array>[] StorageReaders;
            internal readonly Array[] LastStorages;
            internal CollectionOwner(object owner, bool structural, Func<object, Array>[] storageReaders)
            {
                Owner = owner;
                Structural = structural;
                StorageReaders = storageReaders;
                LastStorages = storageReaders.Length == 0 ? Array.Empty<Array>() : new Array[storageReaders.Length];
            }
        }

        private sealed class PackIndex
        {
            internal readonly object Gate = new();
            internal List<Def> List;
            internal List<Def> TrackedList;
            internal int SyncedVersion = int.MinValue;
            internal int SyncedCount = -1;
            internal long SyncedPromotionEpoch = -1;
            internal CollectionOwner CollectionRegistration;
            // Fast O(1) index holds ONLY immutable (infrastructure-protected) Defs whose defName cannot mutate.
            internal readonly Dictionary<string, List<Type>> ImmutableTypesByName = new(StringComparer.Ordinal);
            internal readonly List<Type> ImmutableNullNameTypes = new();
            // Mutable (non-infrastructure) Defs are always read live so in-place defName renames never go stale.
            internal readonly List<Def> MutableDefs = new();
        }

        private sealed class ParsePackIndex
        {
            internal readonly object Gate = new();
            internal List<Def> List;
            internal int SyncedVersion = int.MinValue;
            internal int SyncedCount = -1;
            internal long SyncedMutationEpoch = -1;
            internal readonly HashSet<(Type, string)> TypeNames = new();
        }

        private static readonly AccessTools.FieldRef<ModContentPack, List<Def>> packDefs = AccessTools.FieldRefAccess<ModContentPack, List<Def>>("defs");
        private static readonly AccessTools.FieldRef<List<Def>, int> listVersion = TryBuildListVersionRef<Def>();
        private static readonly AccessTools.FieldRef<List<Assembly>, int> asmListVersion = TryBuildListVersionRef<Assembly>();
        private const int UntrackedTypeCacheSize = 1024;
        private const int UntrackedTypeCacheMask = UntrackedTypeCacheSize - 1;
        private readonly ConcurrentDictionary<Type, Database> databases = new();
        private readonly ConditionalWeakTable<object, CollectionOwner> collections = new();
        private readonly ConcurrentDictionary<Type, byte> trackedCollectionTypes = new();
        // Lock-free direct-mapped negative cache of collection runtime types that have zero tracked instances
        // in DefinitionRegistry.collections (e.g. List<Thing>, List<Pawn>, List<Hediff>, Dictionary<Pawn, ...>).
        // Replaced atomically whenever EnsureTrackedCollection or TrackStorage registers a new collection type.
        private Type[] untrackedCollectionTypes = new Type[UntrackedTypeCacheSize];
        private readonly ConcurrentDictionary<Type, Func<object, Array>[]> arrayReaders = new();
        private readonly ConcurrentDictionary<Def, (string Name, ModContentPack Pack)> definitions = new(ReferenceEqualityComparer.Instance);
        private readonly ConditionalWeakTable<ModContentPack, PackIndex> packIndices = new();
        private readonly ConcurrentDictionary<ModContentPack, byte> observedPacks = new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentDictionary<ModContentPack, (string PolicyKey, List<Assembly> LoadedList, int Version, int Count, bool IsInfra)> packInfraCache = new(ReferenceEqualityComparer.Instance);
        private readonly object policySyncGate = new();
        private string syncedPolicyKey = Core.InfrastructureAssemblies.ObservedPolicyKey;
        private long promotionEpoch;
        private long parseDefNameMutationEpoch;
        private int parseHasNullPackDef;
        private int parseDepth;
        private ConcurrentDictionary<ModContentPack, ParsePackIndex> activeParseIndices;
        internal readonly DefinitionStructure Structure;
        internal DefinitionRegistry() => Structure = new DefinitionStructure(this);

        private static AccessTools.FieldRef<List<T>, int> TryBuildListVersionRef<T>()
        {
            FieldInfo field = typeof(List<T>).GetField("_version", BindingFlags.Instance | BindingFlags.NonPublic);
            return field != null ? AccessTools.FieldRefAccess<List<T>, int>(field) : null;
        }

        private static Func<object> BuildStaticReader(FieldInfo field)
        {
            try
            {
                var dm = new DynamicMethod(Guid.NewGuid().ToString("N"), typeof(object), Type.EmptyTypes, typeof(DefinitionRegistry).Module, true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldsfld, field);
                if (field.FieldType.IsValueType) il.Emit(OpCodes.Box, field.FieldType);
                il.Emit(OpCodes.Ret);
                return (Func<object>)dm.CreateDelegate(typeof(Func<object>));
            }
            catch
            {
                return () => field.GetValue(null);
            }
        }

        private static Func<object, Array> BuildArrayFieldReader(Type ownerType, FieldInfo field)
        {
            try
            {
                var dm = new DynamicMethod(Guid.NewGuid().ToString("N"), typeof(Array), new[] { typeof(object) }, typeof(DefinitionRegistry).Module, true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, ownerType);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Ret);
                return (Func<object, Array>)dm.CreateDelegate(typeof(Func<object, Array>));
            }
            catch
            {
                return instance => field.GetValue(instance) as Array;
            }
        }

        private Func<object, Array>[] StorageReadersFor(Type type) => arrayReaders.GetOrAdd(type, static t =>
        {
            FieldInfo[] fields = t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic);
            List<Func<object, Array>> readers = null;
            for (int i = 0; i < fields.Length; i++)
            {
                if (!fields[i].FieldType.IsArray) continue;
                readers ??= new List<Func<object, Array>>(2);
                readers.Add(BuildArrayFieldReader(t, fields[i]));
            }
            return readers == null ? Array.Empty<Func<object, Array>>() : readers.ToArray();
        });

        internal void BeginParse()
        {
            if (Interlocked.Increment(ref parseDepth) == 1)
            {
                Volatile.Write(ref parseHasNullPackDef, 0);
                Volatile.Write(ref activeParseIndices, new ConcurrentDictionary<ModContentPack, ParsePackIndex>(ReferenceEqualityComparer.Instance));
            }
        }

        internal void EndParse()
        {
            if (Interlocked.Decrement(ref parseDepth) == 0)
            {
                Volatile.Write(ref activeParseIndices, null);
                Volatile.Write(ref parseHasNullPackDef, 0);
            }
        }

        internal Database For(Type type)
        {
            Database database = databases.GetOrAdd(type, static value => new Database(value));
            Track(database);
            return database;
        }

        internal void Track(Database database)
        {
            Func<object>[] readers = database.FieldReaders;
            object[] lastCols = database.LastCollections;
            CollectionOwner[] lastOwners = database.LastOwners;
            for (int i = 0; i < readers.Length; i++)
            {
                object collection = readers[i]();
                if (collection == null) continue;
                CollectionOwner owner = ReferenceEquals(collection, Volatile.Read(ref lastCols[i]))
                    ? Volatile.Read(ref lastOwners[i]) : null;
                if (owner == null)
                {
                    owner = EnsureTrackedCollection(collection, database, false);
                    Volatile.Write(ref lastOwners[i], owner);
                    Volatile.Write(ref lastCols[i], collection);
                }
                else TrackStorage(collection, owner);
            }
        }

        private void MarkCollectionTypeTracked(Type type)
        {
            if (type != null && trackedCollectionTypes.TryAdd(type, 0))
                Volatile.Write(ref untrackedCollectionTypes, new Type[UntrackedTypeCacheSize]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsUntrackedCollectionType(Type type)
        {
            Type[] cache = Volatile.Read(ref untrackedCollectionTypes);
            int slot = RuntimeHelpers.GetHashCode(type) & UntrackedTypeCacheMask;
            if (ReferenceEquals(cache[slot], type)) return true;
            return IsUntrackedCollectionTypeSlow(type, cache, slot);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool IsUntrackedCollectionTypeSlow(Type type, Type[] cache, int slot)
        {
            if (trackedCollectionTypes.ContainsKey(type)) return false;
            cache[slot] = type;
            return true;
        }

        private CollectionOwner EnsureTrackedCollection(object collection, object owner, bool structural)
        {
            MarkCollectionTypeTracked(collection.GetType());
            if (!collections.TryGetValue(collection, out CollectionOwner registration))
            {
                registration = new CollectionOwner(owner, structural, StorageReadersFor(collection.GetType()));
                if (!collections.TryAdd(collection, registration))
                    collections.TryGetValue(collection, out registration);
            }
            if (registration != null) TrackStorage(collection, registration);
            return registration;
        }

        internal void TrackCollection(object collection, object owner, bool structural)
        {
            if (collection == null) return;
            EnsureTrackedCollection(collection, owner, structural);
        }

        private void TrackStorage(object collection, CollectionOwner registration)
        {
            Func<object, Array>[] readers = registration.StorageReaders;
            Array[] last = registration.LastStorages;
            for (int i = 0; i < readers.Length; i++)
            {
                Array storage = readers[i](collection);
                if (storage == null || ReferenceEquals(storage, Volatile.Read(ref last[i]))) continue;
                MarkCollectionTypeTracked(storage.GetType());
                collections.TryAdd(storage, registration);
                Volatile.Write(ref last[i], storage);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool AllowsCollection(object collection, bool adding)
        {
            if (collection == null || IsUntrackedCollectionType(collection.GetType())) return true;
            if (!collections.TryGetValue(collection, out CollectionOwner owner)) return true;
            return DefinitionWriteScope.Allows(owner.Owner) || adding && owner.Structural;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryEnterCollectionAdd(object collection, out object ownerToken)
        {
            if (collection == null || IsUntrackedCollectionType(collection.GetType()))
            {
                ownerToken = null;
                return true;
            }
            if (!collections.TryGetValue(collection, out CollectionOwner owner))
            {
                ownerToken = null;
                return true;
            }
            ownerToken = owner;
            return DefinitionWriteScope.Allows(owner.Owner) || owner.Structural;
        }

        internal void RefreshTrackedCollection(object collection, object ownerToken)
        {
            if (collection != null && ownerToken is CollectionOwner owner)
                TrackStorage(collection, owner);
        }

        internal void RefreshCollection(object collection)
        {
            if (collection != null && collections.TryGetValue(collection, out CollectionOwner owner))
                TrackStorage(collection, owner);
        }

        internal bool CanAdd(Database database, Def definition) => definition == null
            || !database.Accepted.ContainsKey(definition.defName);

        internal void Added(Database database, Def definition)
        {
            if (definition == null) return;
            database.Accepted[definition.defName] = definition;
            Remember(definition);
            Track(database);
        }

        private bool IsInfrastructurePack(ModContentPack pack)
        {
            if (pack == null) return false;
            string policyKey = Core.InfrastructureAssemblies.ObservedPolicyKey;
            List<Assembly> loaded = pack.assemblies?.loadedAssemblies;
            int count = loaded?.Count ?? 0;
            int version = loaded != null && asmListVersion != null ? asmListVersion(loaded) : -1;
            if (asmListVersion != null
                && packInfraCache.TryGetValue(pack, out var cached)
                && string.Equals(cached.PolicyKey, policyKey, StringComparison.Ordinal)
                && ReferenceEquals(cached.LoadedList, loaded)
                && cached.Version == version
                && cached.Count == count)
                return cached.IsInfra;
            bool isInfra = false;
            if (loaded != null)
            {
                for (int i = 0; i < count; i++)
                {
                    if (Core.InfrastructureAssemblies.Contains(loaded[i])) { isInfra = true; break; }
                }
            }
            if (asmListVersion != null)
                packInfraCache[pack] = (policyKey, loaded, version, count, isInfra);
            return isInfra;
        }

        private void EnsurePolicySynced()
        {
            string current = Core.InfrastructureAssemblies.ObservedPolicyKey;
            if (string.Equals(Volatile.Read(ref syncedPolicyKey), current, StringComparison.Ordinal)) return;
            lock (policySyncGate)
            {
                current = Core.InfrastructureAssemblies.ObservedPolicyKey;
                if (string.Equals(syncedPolicyKey, current, StringComparison.Ordinal)) return;
                foreach (ModContentPack pack in observedPacks.Keys)
                {
                    List<Def> list = packDefs(pack);
                    if (list == null) continue;
                    bool packInfra = IsInfrastructurePack(pack);
                    for (int i = 0; i < list.Count; i++)
                    {
                        Def def = list[i];
                        if (def != null && (packInfra || Core.InfrastructureAssemblies.Contains(def.GetType().Assembly)))
                            RememberCore(def);
                    }
                }
                foreach (Database db in databases.Values)
                {
                    foreach (Def def in db.Accepted.Values)
                    {
                        if (def != null && (IsInfrastructurePack(def.modContentPack)
                            || Core.InfrastructureAssemblies.Contains(def.GetType().Assembly)))
                            RememberCore(def);
                    }
                }
                Volatile.Write(ref syncedPolicyKey, current);
            }
        }

        private void RememberCore(Def definition)
        {
            if (definitions.TryAdd(definition, (definition.defName, definition.modContentPack)))
                Interlocked.Increment(ref promotionEpoch);
            Structure.Capture(definition);
        }

        internal void Remember(Def definition)
        {
            if (definition == null) return;
            if (definition.modContentPack != null) observedPacks.TryAdd(definition.modContentPack, 0);
            EnsurePolicySynced();
            if (!IsInfrastructurePack(definition.modContentPack)
                && !Core.InfrastructureAssemblies.Contains(definition.GetType().Assembly)) return;
            RememberCore(definition);
        }

        private static void AddImmutableToIndex(PackIndex index, Def definition)
        {
            Type defType = definition.GetType();
            string defName = definition.defName;
            if (defName == null)
            {
                if (!index.ImmutableNullNameTypes.Contains(defType))
                    index.ImmutableNullNameTypes.Add(defType);
                return;
            }
            if (!index.ImmutableTypesByName.TryGetValue(defName, out List<Type> types))
                index.ImmutableTypesByName[defName] = types = new List<Type>(1);
            if (!types.Contains(defType)) types.Add(defType);
        }

        private void EnsurePackIndexSynced(PackIndex index, List<Def> list)
        {
            int version = listVersion(list);
            long currentPromotion = Volatile.Read(ref promotionEpoch);
            if (ReferenceEquals(index.List, list) && index.SyncedVersion == version
                && index.SyncedCount == list.Count && index.SyncedPromotionEpoch == currentPromotion)
                return;
            index.ImmutableTypesByName.Clear();
            index.ImmutableNullNameTypes.Clear();
            index.MutableDefs.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                Def item = list[i];
                if (item == null) continue;
                if (definitions.ContainsKey(item)) AddImmutableToIndex(index, item);
                else index.MutableDefs.Add(item);
            }
            index.List = list;
            index.SyncedVersion = version;
            index.SyncedCount = list.Count;
            index.SyncedPromotionEpoch = currentPromotion;
        }

        private void EnsureParseIndexSynced(ParsePackIndex parseIndex, List<Def> list)
        {
            int version = listVersion(list);
            long mutationEpoch = Volatile.Read(ref parseDefNameMutationEpoch);
            if (ReferenceEquals(parseIndex.List, list) && parseIndex.SyncedVersion == version
                && parseIndex.SyncedCount == list.Count && parseIndex.SyncedMutationEpoch == mutationEpoch)
                return;
            parseIndex.TypeNames.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                Def item = list[i];
                if (item == null) continue;
                if (item.modContentPack == null) Volatile.Write(ref parseHasNullPackDef, 1);
                parseIndex.TypeNames.Add((item.GetType(), item.defName));
            }
            parseIndex.List = list;
            parseIndex.SyncedVersion = version;
            parseIndex.SyncedCount = list.Count;
            parseIndex.SyncedMutationEpoch = mutationEpoch;
        }

        private void TrackPackList(ModContentPack pack, List<Def> list, PackIndex index)
        {
            if (list == null) return;
            CollectionOwner owner = index.CollectionRegistration;
            if (owner == null || !ReferenceEquals(index.TrackedList, list))
            {
                owner = EnsureTrackedCollection(list, pack, false);
                index.CollectionRegistration = owner;
                index.TrackedList = list;
            }
            else TrackStorage(list, owner);
        }

        internal void PreparePack(ModContentPack pack, Def definition, bool parsing)
        {
            if (pack != null) observedPacks.TryAdd(pack, 0);
            List<Def> list = packDefs(pack);
            PackIndex index = packIndices.GetOrCreateValue(pack);
            if (parsing && definition != null)
            {
                var parseMap = Volatile.Read(ref activeParseIndices);
                if (parseMap != null && listVersion != null)
                {
                    ParsePackIndex parseIndex = parseMap.GetOrAdd(pack, static _ => new ParsePackIndex());
                    Type defType = definition.GetType();
                    string defName = definition.defName;
                    lock (parseIndex.Gate)
                    {
                        EnsureParseIndexSynced(parseIndex, list);
                        if (parseIndex.TypeNames.Contains((defType, defName)))
                        {
                            int removed = list.RemoveAll(existing => existing.defName == defName && existing.GetType() == defType);
                            if (removed > 0)
                            {
                                parseIndex.TypeNames.Remove((defType, defName));
                                parseIndex.SyncedVersion = listVersion(list);
                                parseIndex.SyncedCount = list.Count;
                            }
                        }
                    }
                }
                else
                {
                    list.RemoveAll(existing => existing.defName == definition.defName && existing.GetType() == definition.GetType());
                }
            }
            TrackPackList(pack, list, index);
        }

        internal void OnPackAdded(ModContentPack pack, Def definition)
        {
            if (pack != null) observedPacks.TryAdd(pack, 0);
            if (definition != null) Remember(definition);
            List<Def> list = packDefs(pack);
            PackIndex index = packIndices.GetOrCreateValue(pack);
            if (listVersion != null && definition != null && list != null)
            {
                var parseMap = Volatile.Read(ref activeParseIndices);
                if (parseMap != null && parseMap.TryGetValue(pack, out ParsePackIndex parseIndex))
                {
                    lock (parseIndex.Gate)
                    {
                        if (ReferenceEquals(parseIndex.List, list) && parseIndex.SyncedCount >= 0
                            && parseIndex.SyncedMutationEpoch == Volatile.Read(ref parseDefNameMutationEpoch)
                            && list.Count == parseIndex.SyncedCount + 1 && ReferenceEquals(list[list.Count - 1], definition))
                        {
                            if (definition.modContentPack == null) Volatile.Write(ref parseHasNullPackDef, 1);
                            parseIndex.TypeNames.Add((definition.GetType(), definition.defName));
                            parseIndex.SyncedCount = list.Count;
                            parseIndex.SyncedVersion = listVersion(list);
                        }
                        else parseIndex.SyncedCount = -1;
                    }
                }
                lock (index.Gate)
                {
                    long currentPromotion = Volatile.Read(ref promotionEpoch);
                    if (ReferenceEquals(index.List, list) && index.SyncedCount >= 0
                        && index.SyncedPromotionEpoch == currentPromotion
                        && list.Count == index.SyncedCount + 1 && ReferenceEquals(list[list.Count - 1], definition))
                    {
                        if (definitions.ContainsKey(definition)) AddImmutableToIndex(index, definition);
                        else index.MutableDefs.Add(definition);
                        index.SyncedCount = list.Count;
                        index.SyncedVersion = listVersion(list);
                    }
                    else index.SyncedCount = -1;
                }
            }
            TrackPackList(pack, list, index);
        }

        internal bool CanAdd(ModContentPack pack, Def definition)
        {
            if (definition == null) return true;
            if (pack != null) observedPacks.TryAdd(pack, 0);
            EnsurePolicySynced();
            List<Def> list = packDefs(pack);
            if (list == null || list.Count == 0) return true;
            Type defType = definition.GetType();
            string defName = definition.defName;
            if (listVersion == null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    Def existing = list[i];
                    if (existing != null && existing.defName == defName
                        && (existing.GetType().IsAssignableFrom(defType) || defType.IsAssignableFrom(existing.GetType())))
                        return false;
                }
                return true;
            }
            PackIndex index = packIndices.GetOrCreateValue(pack);
            lock (index.Gate)
            {
                EnsurePackIndexSynced(index, list);
                // 1. O(1) check against immutable (infrastructure-protected) Defs.
                List<Type> immutableTypes = null;
                if (defName == null)
                {
                    if (index.ImmutableNullNameTypes.Count > 0) immutableTypes = index.ImmutableNullNameTypes;
                }
                else index.ImmutableTypesByName.TryGetValue(defName, out immutableTypes);
                if (immutableTypes != null)
                {
                    for (int i = 0; i < immutableTypes.Count; i++)
                    {
                        Type existingType = immutableTypes[i];
                        if (existingType.IsAssignableFrom(defType) || defType.IsAssignableFrom(existingType))
                            return false;
                    }
                }
                // 2. Live check against mutable (non-infrastructure) Defs so in-place defName mutations are always reflected.
                List<Def> mutable = index.MutableDefs;
                for (int i = 0; i < mutable.Count; i++)
                {
                    Def existing = mutable[i];
                    if (existing.defName == defName)
                    {
                        Type existingType = existing.GetType();
                        if (existingType.IsAssignableFrom(defType) || defType.IsAssignableFrom(existingType))
                            return false;
                    }
                }
                return true;
            }
        }

        internal bool AllowsField(FieldInfo field, object owner, object value)
        {
            EnsurePolicySynced();
            if (field.IsStatic && field.DeclaringType.IsConstructedGenericType
                && field.DeclaringType.GetGenericTypeDefinition() == typeof(DefDatabase<>)
                && databases.TryGetValue(field.DeclaringType, out Database database)) return DefinitionWriteScope.Allows(database);
            if (owner != null && !IsUntrackedCollectionType(owner.GetType())
                && collections.TryGetValue(owner, out CollectionOwner collection)) return DefinitionWriteScope.Allows(collection.Owner);
            if (owner is Def definition)
            {
                if (definitions.TryGetValue(definition, out var identity))
                {
                    if (field.DeclaringType == typeof(Def) && field.Name == nameof(Def.defName)) return Equals(value, identity.Name);
                    if (field.DeclaringType == typeof(Def) && field.Name == nameof(Def.modContentPack)) return ReferenceEquals(value, identity.Pack);
                }
                else if (Volatile.Read(ref parseDepth) > 0 && field.DeclaringType == typeof(Def))
                {
                    if (field.Name == nameof(Def.defName)
                        && (definition.modContentPack != null || Volatile.Read(ref parseHasNullPackDef) != 0)
                        && !Equals(definition.defName, value))
                    {
                        Interlocked.Increment(ref parseDefNameMutationEpoch);
                    }
                    else if (field.Name == nameof(Def.modContentPack) && value == null && definition.modContentPack != null)
                    {
                        Volatile.Write(ref parseHasNullPackDef, 1);
                    }
                }
            }
            return Structure.AllowsField(field, owner, value);
        }

        internal bool AllowsReference(FieldInfo field, object owner)
        {
            EnsurePolicySynced();
            if (field.IsStatic && field.DeclaringType.IsConstructedGenericType
                && field.DeclaringType.GetGenericTypeDefinition() == typeof(DefDatabase<>)
                && databases.TryGetValue(field.DeclaringType, out Database database)) return DefinitionWriteScope.Allows(database);
            if (owner != null && !IsUntrackedCollectionType(owner.GetType())
                && collections.TryGetValue(owner, out CollectionOwner collection)) return DefinitionWriteScope.Allows(collection.Owner);
            if (owner is Def definition)
            {
                if (definitions.ContainsKey(definition)
                    && field.DeclaringType == typeof(Def) && field.Name is nameof(Def.defName) or nameof(Def.modContentPack)) return false;
                if (Volatile.Read(ref parseDepth) > 0 && field.DeclaringType == typeof(Def))
                {
                    if (field.Name == nameof(Def.defName)
                        && (definition.modContentPack != null || Volatile.Read(ref parseHasNullPackDef) != 0))
                        Interlocked.Increment(ref parseDefNameMutationEpoch);
                    else if (field.Name == nameof(Def.modContentPack) && definition.modContentPack != null)
                        Volatile.Write(ref parseHasNullPackDef, 1);
                }
            }
            return !Structure.Contains(field, owner);
        }

        internal void CapturePacks(IEnumerable<ModContentPack> packs)
        {
            EnsurePolicySynced();
            foreach (ModContentPack pack in packs)
            {
                if (pack == null) continue;
                observedPacks.TryAdd(pack, 0);
                List<Def> list = packDefs(pack);
                TrackCollection(list, pack, false);
                if (IsInfrastructurePack(pack))
                {
                    for (int i = 0; i < list.Count; i++) RememberCore(list[i]);
                }
                else
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        Def definition = list[i];
                        if (Core.InfrastructureAssemblies.Contains(definition.GetType().Assembly))
                            RememberCore(definition);
                    }
                }
            }
        }
    }
}
