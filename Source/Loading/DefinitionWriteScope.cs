using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using LihuatLib.Core;

namespace LihuatLib.Loading
{
    internal readonly struct DefinitionWriteScope : IDisposable
    {
        [ThreadStatic] private static object[] stack;
        [ThreadStatic] private static int depth;
        private readonly int targetDepth;

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal DefinitionWriteScope(object owner)
        {
            if (!InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly(), typeof(DefinitionWriteScope).Assembly))
                throw new UnauthorizedAccessException("Definition writes require the loading boundary.");
            object[] current = stack;
            if (current == null)
            {
                current = new object[8];
                stack = current;
            }
            else if (depth == current.Length)
            {
                var expanded = new object[current.Length * 2];
                Array.Copy(current, expanded, depth);
                current = expanded;
                stack = current;
            }
            current[depth] = owner;
            targetDepth = ++depth;
        }

        internal static bool Allows(object owner)
        {
            int count = depth;
            if (count == 0) return false;
            object[] current = stack;
            for (int i = count - 1; i >= 0; i--)
                if (ReferenceEquals(current[i], owner)) return true;
            return false;
        }

        public void Dispose()
        {
            if (targetDepth == 0) return;
            object[] current = stack;
            if (current == null) return;
            while (depth >= targetDepth)
                current[--depth] = null;
        }
    }
}
