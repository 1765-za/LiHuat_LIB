using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using LihuatLib.Configuration;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Loading
{
    internal sealed class ModLoadingCapture
    {
        private readonly object sync = new();
        private readonly Dictionary<string, ModContentPack> roots = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ModContentPack, ModAssemblyRegistration> assemblies = new();
        internal MechanismSettings Settings { get; }
        internal ModContentPack[] Packs { get; }
        private ModLoadingCapture(MechanismSettings settings)
        {
            Settings = settings;
            LibraryMod.ConfigureStartup(settings);
            Packs = LoadedModManager.RunningModsListForReading.ToArray();
            foreach (ModContentPack pack in Packs)
            {
                roots.Add(Path.GetFullPath(pack.RootDir).TrimEnd(Path.DirectorySeparatorChar), pack);
                assemblies.Add(pack, new ModAssemblyRegistration(pack));
            }
            AppDomain.CurrentDomain.AssemblyLoad += Loaded;
            NativePePrescan.StartFromPacks(Packs);
            if (NativePePrescan.Enabled) RuntimeDynamicVerification.InstallAssemblyWatcher();
            try
            {
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies()) Record(assembly);
            }
            catch
            {
                AppDomain.CurrentDomain.AssemblyLoad -= Loaded;
                throw;
            }
        }
        internal static ModLoadingCapture Create()
        {
            MechanismSettings settings = ModLoadingSettings.Read();
            return settings.MilitaryMode ? new ModLoadingCapture(settings) : null;
        }
        private void Loaded(object sender, AssemblyLoadEventArgs args) => Record(args.LoadedAssembly);
        private void Record(Assembly assembly)
        {
            if (assembly.IsDynamic || string.IsNullOrEmpty(assembly.Location)) return;
            NativePePrescan.EnqueueAssembly(assembly);
            string directory = Path.GetDirectoryName(assembly.Location);
            while (!string.IsNullOrEmpty(directory))
            {
                if (roots.TryGetValue(directory, out ModContentPack pack))
                {
                    lock (sync) assemblies[pack].Assemblies.Add(assembly);
                    return;
                }
                directory = Path.GetDirectoryName(directory);
            }
        }
        internal Dictionary<ModContentPack, ModAssemblyRegistration> Seal()
        {
            AppDomain.CurrentDomain.AssemblyLoad -= Loaded;
            lock (sync)
            {
                foreach (ModAssemblyRegistration registration in assemblies.Values) registration.Complete();
                return assemblies;
            }
        }
    }
}
