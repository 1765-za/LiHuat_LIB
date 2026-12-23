using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace LihuatLib.Mechanisms
{
    internal static class StartupMetadataIndex
    {
        private abstract class Entry
        {
            // A dependency can load while reflection is still resolving the signature.
            private readonly long version = Volatile.Read(ref loadVersion);
            internal bool Unavailable { get; private set; }
            internal bool Stale => Unavailable && version != Volatile.Read(ref loadVersion);
            protected void Missing() => Unavailable = true;
        }

        private sealed class AssemblyEntry : Entry
        {
            internal readonly Type[] Types;
            internal readonly ConcurrentDictionary<Type, MethodEntry> DeclaredMethods = new();
            internal AssemblyEntry(Assembly assembly) => Types = LifeDiscoveryMetadata.Types(assembly, Missing);
        }

        private sealed class MethodEntry : Entry
        {
            internal readonly MethodInfo[] Methods;
            internal MethodEntry(Type type) => Methods = LifeDiscoveryMetadata.ResolvedMethods(type, DeclaredFlags, Missing);
        }

        internal const BindingFlags DeclaredFlags = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        private static ConcurrentDictionary<Assembly, AssemblyEntry> cache = new();
        private static long loadVersion;

        static StartupMetadataIndex() => AppDomain.CurrentDomain.AssemblyLoad += Loaded;
        private static void Loaded(object sender, AssemblyLoadEventArgs args) => Interlocked.Increment(ref loadVersion);

        private static TEntry Read<TKey, TEntry>(ConcurrentDictionary<TKey, TEntry> entries, TKey key,
            Func<TKey, TEntry> create) where TEntry : Entry
        {
            if (entries.TryGetValue(key, out TEntry entry))
            {
                if (!entry.Stale) return entry;
                // Remove only the incomplete result we read. A concurrent retry may have succeeded.
                entries.TryRemove(new KeyValuePair<TKey, TEntry>(key, entry));
            }
            return entries.GetOrAdd(key, create);
        }

        private static AssemblyEntry Lookup(Assembly assembly)
        {
            var index = Volatile.Read(ref cache);
            return index == null || assembly.IsDynamic ? null : Read(index, assembly, static a => new AssemblyEntry(a));
        }

        internal static Type[] Types(Assembly assembly, Action unavailable = null)
        {
            if (assembly == null) return Type.EmptyTypes;
            AssemblyEntry entry = Lookup(assembly);
            if (entry == null) return LifeDiscoveryMetadata.Types(assembly, unavailable);
            if (entry.Unavailable) unavailable?.Invoke();
            return entry.Types;
        }

        internal static MethodInfo[] DeclaredMethods(Type type, Action unavailable = null)
        {
            if (type == null) return Array.Empty<MethodInfo>();
            AssemblyEntry owner = Lookup(type.Assembly);
            if (owner == null) return LifeDiscoveryMetadata.ResolvedMethods(type, DeclaredFlags, unavailable);
            MethodEntry entry = Read(owner.DeclaredMethods, type, static t => new MethodEntry(t));
            if (entry.Unavailable) unavailable?.Invoke();
            return entry.Methods;
        }

        internal static void Clear()
        {
            if (Interlocked.Exchange(ref cache, null) != null) AppDomain.CurrentDomain.AssemblyLoad -= Loaded;
        }
    }
}
