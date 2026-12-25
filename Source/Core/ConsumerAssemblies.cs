using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace LihuatLib.Core
{
    internal static class ConsumerAssemblies
    {
        private static readonly HashSet<Assembly> assemblies = new HashSet<Assembly>();
        private static Assembly[] snapshot = Array.Empty<Assembly>();

        internal static Assembly[] Snapshot() => Volatile.Read(ref snapshot);

        internal static void Register(Assembly assembly)
        {
            if (assembly == null || assembly.IsDynamic) return;
            lock (assemblies)
            {
                if (!assemblies.Add(assembly)) return;
                Volatile.Write(ref snapshot, assemblies.ToArray());
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool ContainsUnobserved(Assembly assembly)
        {
            if (assembly == null) return false;
            Assembly[] list = Volatile.Read(ref snapshot);
            for (int i = 0; i < list.Length; i++)
                if (ReferenceEquals(list[i], assembly)) return true;
            return false;
        }
    }
}
