using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Verse;

namespace LihuatLib.Loading
{
    internal sealed class DefinitionStructure(DefinitionRegistry registry)
    {
        private const int UntrackedTypeCacheSize = 1024;
        private const int UntrackedTypeCacheMask = UntrackedTypeCacheSize - 1;
        private readonly ConcurrentDictionary<object, ConcurrentDictionary<(Type, int), object>> nodes = new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentDictionary<Type, byte> trackedNodeTypes = new();
        private Type[] untrackedNodeTypes = new Type[UntrackedTypeCacheSize];
        private readonly ConcurrentDictionary<Type, FieldInfo[]> fields = new();
        private readonly ConcurrentDictionary<Type, bool> executable = new();
        private readonly ConcurrentDictionary<Type, bool> capturesArray = new();

        internal void Capture(Def definition) => Visit(definition, definition, new HashSet<object>(ReferenceEqualityComparer.Instance), null);

        internal bool CapturesArray(Type type) => capturesArray.GetOrAdd(type, t =>
        {
            if (!t.IsArray) return false;
            Type element = t.GetElementType();
            return element == typeof(object) || typeof(Def).IsAssignableFrom(element)
                || IsExecutable(element, null);
        });

        private FieldInfo[] Fields(Type type) => fields.GetOrAdd(type, static key => key.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(field => !field.IsStatic).ToArray());

        private bool IsExecutable(Type type, HashSet<Type> path)
        {
            if (type == typeof(Type)) return true;
            if (type == typeof(string) || type.IsValueType || typeof(Def).IsAssignableFrom(type)
                || type == typeof(ModContentPack) || type.Namespace?.StartsWith("UnityEngine", StringComparison.Ordinal) == true) return false;
            if (executable.TryGetValue(type, out bool known)) return known;
            path ??= new HashSet<Type>();
            if (!path.Add(type)) return false;
            FieldInfo[] typeFields = Fields(type);
            bool result = false;
            for (int i = 0; i < typeFields.Length; i++)
            {
                if (typeFields[i].FieldType == typeof(Type)) { result = true; break; }
            }
            if (!result)
            {
                for (int i = 0; i < typeFields.Length; i++)
                {
                    Type fieldType = typeFields[i].FieldType;
                    Type next = Element(fieldType) ?? fieldType;
                    if (next == typeof(object) || !IsExecutable(next, path)) continue;
                    result = true; break;
                }
            }
            path.Remove(type);
            executable.TryAdd(type, result);
            return result;
        }

        private static Type Element(Type type) => type.IsArray ? type.GetElementType()
            : type.IsGenericType && typeof(IList).IsAssignableFrom(type) ? type.GetGenericArguments()[0] : null;

        private void Visit(object node, Def root, HashSet<object> visited, HashSet<Type> typePath)
        {
            if (node == null || !visited.Add(node)) return;
            FieldInfo[] nodeFields = Fields(node.GetType());
            for (int i = 0; i < nodeFields.Length; i++)
            {
                FieldInfo field = nodeFields[i];
                object value = field.GetValue(node);
                if (field.FieldType == typeof(Type)) { if (value is Type) Bind(node, field, value); continue; }
                Type element = Element(field.FieldType);
                if (element != null && value is IList list && IsExecutable(element, typePath))
                {
                    Bind(node, field, list);
                    registry.TrackCollection(list, root, true);
                    foreach (object item in list) Visit(item, root, visited, typePath);
                }
                else if (value != null && IsExecutable(field.FieldType, typePath))
                {
                    Bind(node, field, value);
                    Visit(value, root, visited, typePath);
                }
            }
        }

        private void MarkNodeTypeTracked(Type type)
        {
            if (type != null && trackedNodeTypes.TryAdd(type, 0))
                Volatile.Write(ref untrackedNodeTypes, new Type[UntrackedTypeCacheSize]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsUntrackedNodeType(Type type)
        {
            Type[] cache = Volatile.Read(ref untrackedNodeTypes);
            int slot = RuntimeHelpers.GetHashCode(type) & UntrackedTypeCacheMask;
            if (ReferenceEquals(cache[slot], type)) return true;
            return IsUntrackedNodeTypeSlow(type, cache, slot);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool IsUntrackedNodeTypeSlow(Type type, Type[] cache, int slot)
        {
            if (trackedNodeTypes.ContainsKey(type)) return false;
            cache[slot] = type;
            return true;
        }

        private static (Type, int) Key(FieldInfo field) => (field.DeclaringType, field.MetadataToken);
        private void Bind(object node, FieldInfo field, object value)
        {
            MarkNodeTypeTracked(node.GetType());
            nodes.GetOrAdd(node, _ => new()).TryAdd(Key(field), value);
        }
        internal bool Contains(FieldInfo field, object owner) => owner != null && !IsUntrackedNodeType(owner.GetType())
            && nodes.TryGetValue(owner, out var bindings) && bindings.ContainsKey(Key(field));
        internal bool AllowsField(FieldInfo field, object owner, object value) => owner == null || IsUntrackedNodeType(owner.GetType())
            || !nodes.TryGetValue(owner, out var bindings) || !bindings.TryGetValue(Key(field), out object expected) || ReferenceEquals(expected, value);
        internal static bool Sensitive(FieldInfo field) => field.FieldType == typeof(Type)
            || field.DeclaringType == typeof(Def) && field.Name is nameof(Def.defName) or nameof(Def.modContentPack)
            || field.DeclaringType.IsGenericType && field.DeclaringType.GetGenericTypeDefinition() == typeof(DefDatabase<>)
            || typeof(Def).IsAssignableFrom(field.DeclaringType) && !field.FieldType.IsValueType && field.FieldType != typeof(string);
    }
}
