using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using LihuatLib.Core;

namespace LihuatLib.Loading
{
    internal sealed class DefinitionWriteScope : IDisposable
    {
        [ThreadStatic] private static DefinitionWriteScope current;
        private readonly DefinitionWriteScope previous;
        private readonly object owner;
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal DefinitionWriteScope(object owner)
        {
            if (!InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly(), typeof(DefinitionWriteScope).Assembly))
                throw new UnauthorizedAccessException("Definition writes require the loading boundary.");
            this.owner = owner; previous = current; current = this;
        }
        internal static bool Allows(object owner)
        {
            for (DefinitionWriteScope scope = current; scope != null; scope = scope.previous)
                if (ReferenceEquals(scope.owner, owner)) return true;
            return false;
        }
        public void Dispose() => current = previous;
    }
}
