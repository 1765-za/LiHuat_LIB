using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace LihuatLib.Loading
{
    internal sealed class DefinitionRegistry
    {
        internal sealed class Database
        {
            internal readonly FieldInfo[] Fields;
            internal readonly ConcurrentDictionary<string, Def> Accepted = new(StringComparer.Ordinal);
            internal bool PopulatedFromMods;
            internal Database(Type type) => Fields = type.GetFields(BindingFlags.Static | BindingFlags.NonPublic)
                .Where(field => typeof(IList).IsAssignableFrom(field.FieldType) || typeof(IDictionary).IsAssignableFrom(field.FieldType)).ToArray();
        }
        private sealed record CollectionOwner(object Owner, bool Structural);
        private static readonly AccessTools.FieldRef<ModContentPack, List<Def>> packDefs = AccessTools.FieldRefAccess<ModContentPack, List<Def>>("defs");
        private readonly ConcurrentDictionary<Type, Database> databases = new();
        private readonly ConditionalWeakTable<object, CollectionOwner> collections = new();
        private readonly ConcurrentDictionary<Type, FieldInfo[]> arrays = new();
        private readonly ConcurrentDictionary<Def, (string Name, ModContentPack Pack)> definitions = new(ReferenceEqualityComparer.Instance);
        internal readonly DefinitionStructure Structure;
        internal DefinitionRegistry() => Structure = new DefinitionStructure(this);

        internal Database For(Type type)
        {
            Database database = databases.GetOrAdd(type, value => new Database(value));
            Track(database);
            return database;
        }
        internal void Track(Database database)
        {
            foreach (FieldInfo field in database.Fields) TrackCollection(field.GetValue(null), database, false);
        }
        internal void TrackCollection(object collection, object owner, bool structural)
        {
            if (collection == null) return;
            var registration = new CollectionOwner(owner, structural);
            collections.TryAdd(collection, registration);
            TrackStorage(collection, registration);
        }
        private void TrackStorage(object collection, CollectionOwner registration)
        {
            foreach (FieldInfo field in arrays.GetOrAdd(collection.GetType(), type => type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                .Where(item => item.FieldType.IsArray).ToArray()))
                if (field.GetValue(collection) is Array storage) collections.TryAdd(storage, registration);
        }
        internal bool AllowsCollection(object collection, bool adding)
        {
            if (collection == null || !collections.TryGetValue(collection, out CollectionOwner owner)) return true;
            return DefinitionWriteScope.Allows(owner.Owner) || adding && owner.Structural;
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
        internal void Remember(Def definition)
        {
            if (definition.modContentPack?.assemblies.loadedAssemblies.Any(Core.InfrastructureAssemblies.Contains) != true
                && !Core.InfrastructureAssemblies.Contains(definition.GetType().Assembly)) return;
            definitions.TryAdd(definition, (definition.defName, definition.modContentPack));
            Structure.Capture(definition);
        }
        internal void PreparePack(ModContentPack pack, Def definition, bool parsing)
        {
            List<Def> list = packDefs(pack);
            if (parsing) list.RemoveAll(existing => existing.defName == definition.defName && existing.GetType() == definition.GetType());
            TrackCollection(list, pack, false);
        }
        internal bool CanAdd(ModContentPack pack, Def definition) => definition == null
            || !packDefs(pack).Any(existing => existing.defName == definition.defName
                && (existing.GetType().IsAssignableFrom(definition.GetType()) || definition.GetType().IsAssignableFrom(existing.GetType())));
        internal bool AllowsField(FieldInfo field, object owner, object value)
        {
            if (field.IsStatic && field.DeclaringType.IsConstructedGenericType
                && field.DeclaringType.GetGenericTypeDefinition() == typeof(DefDatabase<>)
                && databases.TryGetValue(field.DeclaringType, out Database database)) return DefinitionWriteScope.Allows(database);
            if (owner != null && collections.TryGetValue(owner, out CollectionOwner collection)) return DefinitionWriteScope.Allows(collection.Owner);
            if (owner is Def definition && definitions.TryGetValue(definition, out var identity))
            {
                if (field.DeclaringType == typeof(Def) && field.Name == nameof(Def.defName)) return Equals(value, identity.Name);
                if (field.DeclaringType == typeof(Def) && field.Name == nameof(Def.modContentPack)) return ReferenceEquals(value, identity.Pack);
            }
            return Structure.AllowsField(field, owner, value);
        }
        internal bool AllowsReference(FieldInfo field, object owner)
        {
            if (field.IsStatic && field.DeclaringType.IsConstructedGenericType
                && field.DeclaringType.GetGenericTypeDefinition() == typeof(DefDatabase<>)
                && databases.TryGetValue(field.DeclaringType, out Database database)) return DefinitionWriteScope.Allows(database);
            if (owner != null && collections.TryGetValue(owner, out CollectionOwner collection)) return DefinitionWriteScope.Allows(collection.Owner);
            if (owner is Def definition && definitions.ContainsKey(definition)
                && field.DeclaringType == typeof(Def) && field.Name is nameof(Def.defName) or nameof(Def.modContentPack)) return false;
            return !Structure.Contains(field, owner);
        }
        internal void CapturePacks(IEnumerable<ModContentPack> packs)
        {
            foreach (ModContentPack pack in packs)
            {
                TrackCollection(packDefs(pack), pack, false);
                foreach (Def definition in packDefs(pack)) Remember(definition);
            }
        }
    }
}
