using System.IO;
using System.Linq;
using UnityEngine;
using Verse;

namespace LihuatLib.Presentation
{
    internal static class LibraryAssetBundles
    {
        internal static AssetBundle Require(string bundleName, string missingMessage)
        {
            ModContentPack content = ResolveContent();
            AssetBundle bundle = content?.assetBundles?.loadedAssetBundles
                ?.SingleOrDefault(candidate => candidate != null && candidate.name == bundleName);
            if (bundle == null) throw new InvalidDataException(missingMessage);
            return bundle;
        }

        private static ModContentPack ResolveContent()
        {
            ModContentPack content = LoadedModManager.GetMod<LibraryMod>()?.Content;
            if (content != null) return content;
            var assembly = typeof(LibraryMod).Assembly;
            var mods = LoadedModManager.RunningModsListForReading;
            if (mods == null) return null;
            for (int i = 0; i < mods.Count; i++)
            {
                var loaded = mods[i]?.assemblies?.loadedAssemblies;
                if (loaded != null && loaded.Contains(assembly)) return mods[i];
            }
            return null;
        }
    }
}
