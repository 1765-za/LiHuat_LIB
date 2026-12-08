using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;

namespace LihuatLib.Mechanisms
{
    internal static class StartupMetadataIndex
    {
        private sealed class AssemblyEntry
        {
            internal readonly Type[] Types;
            internal readonly bool TypesUnavailable;
            internal readonly ConcurrentDictionary<Type, MethodEntry> DeclaredMethods = new();
            internal AssemblyEntry(Type[] types, bool typesUnavailable)
            { Types = types; TypesUnavailable = typesUnavailable; }
        }

        private sealed class MethodEntry
        {
            internal readonly MethodInfo[] Methods;
            internal readonly bool Unavailable;
            internal MethodEntry(MethodInfo[] methods, bool unavailable)
            { Methods = methods; Unavailable = unavailable; }
        }

        internal const BindingFlags DeclaredFlags = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        private static readonly ConcurrentDictionary<Assembly, AssemblyEntry> cache = new();
        private static volatile bool active = true;

        static StartupMetadataIndex()
        {
            AppDomain.CurrentDomain.AssemblyLoad += (_, __) => InvalidateIncomplete();
        }

        internal static Type[] Types(Assembly assembly, Action unavailable = null)
        {
            if (assembly == null) return Type.EmptyTypes;
            if (!active || assembly.IsDynamic) return LifeDiscoveryMetadata.Types(assembly, unavailable);
            AssemblyEntry entry = cache.GetOrAdd(assembly, static asm =>
            {
                bool failed = false;
                Type[] types = LifeDiscoveryMetadata.Types(asm, () => failed = true);
                return new AssemblyEntry(types, failed);
            });
            if (entry.TypesUnavailable) unavailable?.Invoke();
            return entry.Types;
        }

        internal static IReadOnlyList<MethodInfo> DeclaredMethods(Type type, Action unavailable = null)
        {
            if (type == null) return Array.Empty<MethodInfo>();
            Assembly assembly = type.Assembly;
            if (!active || assembly.IsDynamic)
            {
                var list = new List<MethodInfo>();
                foreach (MethodInfo method in LifeDiscoveryMetadata.Methods(type, DeclaredFlags, unavailable))
                    list.Add(method);
                return list;
            }
            AssemblyEntry asmEntry = cache.GetOrAdd(assembly, static asm =>
            {
                bool failed = false;
                Type[] types = LifeDiscoveryMetadata.Types(asm, () => failed = true);
                return new AssemblyEntry(types, failed);
            });
            MethodEntry entry = asmEntry.DeclaredMethods.GetOrAdd(type, static t =>
            {
                bool failed = false;
                var list = new List<MethodInfo>();
                foreach (MethodInfo method in LifeDiscoveryMetadata.Methods(t, DeclaredFlags, () => failed = true))
                    list.Add(method);
                return new MethodEntry(list.Count == 0 ? Array.Empty<MethodInfo>() : list.ToArray(), failed);
            });
            if (entry.Unavailable) unavailable?.Invoke();
            return entry.Methods;
        }

        private static void InvalidateIncomplete()
        {
            if (!active || cache.IsEmpty) return;
            foreach (var pair in cache)
            {
                if (pair.Value.TypesUnavailable)
                {
                    cache.TryRemove(pair.Key, out _);
                    continue;
                }
                foreach (var methodPair in pair.Value.DeclaredMethods)
                    if (methodPair.Value.Unavailable) pair.Value.DeclaredMethods.TryRemove(methodPair.Key, out _);
            }
        }

        internal static void Clear()
        {
            active = false;
            cache.Clear();
        }
    }
}
