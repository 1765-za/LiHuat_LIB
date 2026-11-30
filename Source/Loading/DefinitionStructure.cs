using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Verse;

namespace LihuatLib.Loading
{
    internal sealed class DefinitionStructure(DefinitionRegistry registry)
    {
        private readonly ConcurrentDictionary<object, ConcurrentDictionary<(Type, int), object>> nodes = new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentDictionary<Type, FieldInfo[]> fields = new();
        private readonly ConcurrentDictionary<Type, bool> executable = new();
        internal void Capture(Def definition) => Visit(definition, definition, new HashSet<object>(ReferenceEqualityComparer.Instance));
        internal bool CapturesArray(Type type)
        {
            Type element = type.GetElementType();
            return type.IsArray && (element == typeof(object) || typeof(Def).IsAssignableFrom(element)
                || Executable(element, new HashSet<Type>()));
        }
        private FieldInfo[] Fields(Type type) => fields.GetOrAdd(type, key => key.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(field => !field.IsStatic).ToArray());
        private bool Executable(Type type, HashSet<Type> path)
        {
            if (type == typeof(Type)) return true;
            if (type == typeof(string) || type.IsValueType || typeof(Def).IsAssignableFrom(type)
                || type == typeof(ModContentPack) || type.Namespace?.StartsWith("UnityEngine", StringComparison.Ordinal) == true) return false;
            if (executable.TryGetValue(type, out bool known)) return known;
            if (!path.Add(type)) return false;
            bool result = Fields(type).Any(field => field.FieldType == typeof(Type));
            if (!result)
                foreach (FieldInfo field in Fields(type))
                {
                    Type next = Element(field.FieldType) ?? field.FieldType;
                    if (next == typeof(object) || !Executable(next, path)) continue;
                    result = true; break;
                }
            path.Remove(type);
            executable.TryAdd(type, result);
            return result;
        }
        private static Type Element(Type type) => type.IsArray ? type.GetElementType()
            : type.IsGenericType && typeof(IList).IsAssignableFrom(type) ? type.GetGenericArguments()[0] : null;
        private void Visit(object node, Def root, HashSet<object> visited)
        {
            if (node == null || !visited.Add(node)) return;
            foreach (FieldInfo field in Fields(node.GetType()))
            {
                object value = field.GetValue(node);
                if (field.FieldType == typeof(Type)) { if (value is Type) Bind(node, field, value); continue; }
                Type element = Element(field.FieldType);
                if (element != null && Executable(element, new HashSet<Type>()) && value is IList list)
                {
                    Bind(node, field, list);
                    registry.TrackCollection(list, root, true);
                    foreach (object item in list) Visit(item, root, visited);
                }
                else if (value != null && Executable(field.FieldType, new HashSet<Type>()))
                {
                    Bind(node, field, value);
                    Visit(value, root, visited);
                }
            }
        }
        private static (Type, int) Key(FieldInfo field) => (field.DeclaringType, field.MetadataToken);
        private void Bind(object node, FieldInfo field, object value) => nodes.GetOrAdd(node, _ => new()).TryAdd(Key(field), value);
        internal bool Contains(FieldInfo field, object owner) => owner != null && nodes.TryGetValue(owner, out var bindings) && bindings.ContainsKey(Key(field));
        internal bool AllowsField(FieldInfo field, object owner, object value) => owner == null
            || !nodes.TryGetValue(owner, out var bindings) || !bindings.TryGetValue(Key(field), out object expected) || ReferenceEquals(expected, value);
        internal static bool Sensitive(FieldInfo field) => field.FieldType == typeof(Type)
            || field.DeclaringType == typeof(Def) && field.Name is nameof(Def.defName) or nameof(Def.modContentPack)
            || field.DeclaringType.IsGenericType && field.DeclaringType.GetGenericTypeDefinition() == typeof(DefDatabase<>)
            || typeof(Def).IsAssignableFrom(field.DeclaringType) && !field.FieldType.IsValueType && field.FieldType != typeof(string);
    }
}
