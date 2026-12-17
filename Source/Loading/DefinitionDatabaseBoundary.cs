using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using LihuatLib.Dispatching;
using Verse;

namespace LihuatLib.Loading
{
    internal static class DefinitionDatabaseBoundary
    {
        internal readonly struct WriteState : IDisposable
        {
            internal readonly DefinitionRegistry.Database Database;
            internal readonly bool PopulatesFromMods;
            internal readonly bool Active;
            private readonly DefinitionWriteScope scope;
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal WriteState(DefinitionRegistry.Database database, bool populatesFromMods = false)
            {
                Database = database;
                PopulatesFromMods = populatesFromMods;
                scope = new DefinitionWriteScope(database);
                Active = true;
            }
            public void Dispose() => scope.Dispose();
        }
        internal static void Install()
        {
            foreach (MethodInfo method in typeof(DefDatabase<>).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                if (method.Name == "Add" && method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType.IsGenericParameter)
                    NativeDispatcher.Register(method, prefix: Callback(nameof(Add)), finalizer: Callback(nameof(Added)));
                else if (method.Name is "Remove" or "Clear") NativeDispatcher.Register(method, prefix: Callback(nameof(Remove)));
                else if (method.Name is "AddAllInMods" or "InitializeShortHashDictionary")
                    NativeDispatcher.Register(method, prefix: Callback(nameof(Begin)), finalizer: Callback(nameof(End)));
            }
        }
        private static DispatchMethod Callback(string name) => new(typeof(DefinitionDatabaseBoundary), name) { order = 42100 };
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool Add(MethodBase __originalMethod, Def def, out WriteState __state)
        {
            var registry = DefinitionLoadBoundary.Registry;
            DefinitionRegistry.Database database = registry.For(__originalMethod.DeclaringType);
            __state = default;
            if (!DefinitionWriteScope.Allows(database) && !registry.CanAdd(database, def)) return false;
            __state = new WriteState(database);
            return true;
        }
        private static Exception Added(Def def, WriteState __state, Exception __exception)
        {
            if (!__state.Active) return __exception;
            try { if (__exception == null) DefinitionLoadBoundary.Registry.Added(__state.Database, def); }
            finally { __state.Dispose(); }
            return __exception;
        }
        private static bool Remove(MethodBase __originalMethod)
        {
            DefinitionRegistry.Database database = DefinitionLoadBoundary.Registry.For(__originalMethod.DeclaringType);
            return DefinitionWriteScope.Allows(database) || database.Accepted.IsEmpty;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool Begin(MethodBase __originalMethod, out WriteState __state)
        {
            DefinitionRegistry.Database database = DefinitionLoadBoundary.Registry.For(__originalMethod.DeclaringType);
            __state = default;
            bool populatesFromMods = __originalMethod.Name == "AddAllInMods";
            if (populatesFromMods && database.PopulatedFromMods) return false;
            __state = new WriteState(database, populatesFromMods);
            return true;
        }
        private static Exception End(WriteState __state, Exception __exception)
        {
            if (!__state.Active) return __exception;
            try
            {
                if (__exception == null && __state.PopulatesFromMods) __state.Database.PopulatedFromMods = true;
                DefinitionLoadBoundary.Registry.Track(__state.Database);
            }
            finally { __state.Dispose(); }
            return __exception;
        }
    }
}
