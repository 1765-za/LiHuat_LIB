using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace LihuatLib.Mechanisms
{
    internal static class RuntimePublicationModules
    {
        private static readonly ConditionalWeakTable<AssemblyLoadContext, ModuleBuilder> modules = new();

        internal static ModuleBuilder For(MethodBase method, ModuleBuilder shared)
        {
            AssemblyLoadContext context = AssemblyLoadContext.GetLoadContext(method.Module.Assembly);
            if (context == AssemblyLoadContext.GetLoadContext(shared.Assembly)) return shared;
            return modules.GetValue(context, Create);
        }

        internal static bool Owns(Module module, ModuleBuilder shared)
        {
            if (shared == null || !module.Assembly.IsDynamic) return false;
            AssemblyLoadContext context = AssemblyLoadContext.GetLoadContext(module.Assembly);
            if (context == AssemblyLoadContext.GetLoadContext(shared.Assembly))
                return module.ModuleVersionId == shared.ModuleVersionId;
            return context != null && modules.TryGetValue(context, out ModuleBuilder owned)
                && module.ModuleVersionId == owned.ModuleVersionId;
        }

        private static ModuleBuilder Create(AssemblyLoadContext context)
        {
            using (context.EnterContextualReflection())
                return AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("LihuatPublications_" + Guid.NewGuid().ToString("N")),
                    AssemblyBuilderAccess.Run).DefineDynamicModule("Entries");
        }
    }
}
