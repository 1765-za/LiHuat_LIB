using System.Collections.Generic;
using System.Reflection;
using Verse;

namespace LihuatLib.Loading
{
    internal sealed class ModAssemblyRegistration
    {
        internal ModContentPack Pack { get; }
        internal ModAssemblyHandler Handler { get; }
        internal List<Assembly> List { get; }
        internal HashSet<Assembly> Assemblies { get; } = new();
        internal ModAssemblyRegistration(ModContentPack pack)
        {
            Pack = pack;
            Handler = pack.assemblies;
            List = Handler.loadedAssemblies;
        }
        internal void Complete()
        {
            foreach (Assembly assembly in List)
                if (assembly != null) Assemblies.Add(assembly);
        }
        internal void Restore()
        {
            Pack.assemblies = Handler;
            Handler.loadedAssemblies = List;
            foreach (Assembly assembly in Assemblies)
                if (!List.Contains(assembly)) List.Add(assembly);
        }
    }
}
