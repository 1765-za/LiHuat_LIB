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

        private ModLoadingCapture(MechanismSettings settings, IEnumerable<Assembly> extraAssemblies = null, bool startBackgroundPrescan = true)
        {
            Settings = settings;
            Packs = LoadedModManager.RunningModsListForReading.ToArray();
            LibraryMod.ConfigureStartup(settings, Packs.Length);
            foreach (ModContentPack pack in Packs)
            {
                if (pack == null) continue;
                string root = Path.GetFullPath(pack.RootDir).TrimEnd(Path.DirectorySeparatorChar);
                roots[root] = pack;
                if (!assemblies.ContainsKey(pack)) assemblies.Add(pack, new ModAssemblyRegistration(pack));
            }
            AppDomain.CurrentDomain.AssemblyLoad += Loaded;
            if (startBackgroundPrescan)
            {
                NativePePrescan.StartFromPacks(Packs);
                if (NativePePrescan.Enabled) RuntimeDynamicVerification.InstallAssemblyWatcher();
            }
            try
            {
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies()) Record(assembly);
                if (extraAssemblies != null)
                    foreach (Assembly assembly in extraAssemblies) Record(assembly);
            }
            catch
            {
                AppDomain.CurrentDomain.AssemblyLoad -= Loaded;
                throw;
            }
        }

        internal static ModLoadingCapture StartEarly()
        {
            // Bracket Waylith's host PrepatcherCompat hook: Stage 3A arms the runtime shield
            // before host hooks without touching gameplay types; Stage 3B installs gameplay/Def
            // boundaries immediately after field injection completes and before third-party hooks.
            ModLoadingHookBridge.Install(ModLoadingBootstrap.OnBeforeAssembliesHooks, ModLoadingBootstrap.OnAfterAssembliesLoaded);
            NativeModule.Preload();
            return Create();
        }

        internal static ModLoadingCapture Create()
        {
            MechanismSettings settings = ModLoadingSettings.Read();
            return settings.MilitaryMode ? new ModLoadingCapture(settings) : null;
        }

        internal static ModLoadingCapture CreateImmediate(MechanismSettings settings, IEnumerable<Assembly> extraAssemblies = null)
        {
            return settings != null && settings.MilitaryMode
                ? new ModLoadingCapture(settings, extraAssemblies, startBackgroundPrescan: true)
                : null;
        }

        private void Loaded(object sender, AssemblyLoadEventArgs args)
        {
            Record(args.LoadedAssembly);
            ModLoadingBootstrap.TryArmStage2CoreShield(Settings, Packs);
            ModLoadingHookBridge.Install(ModLoadingBootstrap.OnBeforeAssembliesHooks, ModLoadingBootstrap.OnAfterAssembliesLoaded);
        }

        private void Record(Assembly assembly)
        {
            if (assembly == null || assembly.IsDynamic || string.IsNullOrEmpty(assembly.Location)) return;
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
