using Mono.Cecil;
using Prepatcher;

namespace LihuatLib.Loading
{
    internal static class ModLoadingEntry
    {
        [FreePatch]
        internal static bool Prepare(ModuleDefinition module)
        {
            ModLoadingBootstrap.OnFreePatchEntry();
            return false;
        }
    }
}
