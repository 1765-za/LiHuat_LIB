using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Loading
{
    internal sealed class ModRegistrationSession
    {
        private static readonly AccessTools.FieldRef<List<ModContentPack>> running =
            AccessTools.StaticFieldRefAccess<List<ModContentPack>>(AccessTools.Field(typeof(LoadedModManager), "runningMods"));
        private static readonly AccessTools.FieldRef<Dictionary<Type, Mod>> classes =
            AccessTools.StaticFieldRefAccess<Dictionary<Type, Mod>>(AccessTools.Field(typeof(LoadedModManager), "runningModClasses"));
        private readonly ModContentPack[] packs;
        private readonly Dictionary<ModContentPack, ModAssemblyRegistration> loaded;
        private readonly (string RootWithSep, ModAssemblyRegistration Registration)[] packRoots;
        private readonly Dictionary<Type, Mod> instances = new();
        private readonly ConcurrentDictionary<object, byte> storage = new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentQueue<Assembly> observedAssemblies = new();
        private readonly List<Type> knownTypes;
        private readonly HashSet<Assembly> knownAssemblies = new();
        private readonly HashSet<Assembly> incompleteAssemblies = new();
        private readonly HashSet<Assembly> ignoredAssemblies = new();
        private readonly HashSet<Type> indexedTypes = new();
        private volatile bool watching;
        internal IEnumerable<ModContentPack> Packs => packs;
        internal IEnumerable<Type> KnownTypes => knownTypes;
        private int writingThread;
        internal bool InternalWrite => writingThread == Environment.CurrentManagedThreadId;
        internal bool Owns(object value) => value != null && storage.ContainsKey(value);
        internal bool OwnsField(FieldInfo field, object owner) => field.DeclaringType == typeof(LoadedModManager)
            && field.Name is "runningMods" or "runningModClasses" || Owns(owner);

        internal ModRegistrationSession(ModLoadingCapture capture, IEnumerable<Assembly> extraAssemblies = null)
        {
            packs = capture.Packs;
            // Subscribe before sealing ModLoadingCapture so delayed loads between Stage 2 and Stage 3 cannot slip through.
            watching = true;
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
            loaded = capture.Seal();
            packRoots = loaded.Values
                .Where(reg => !string.IsNullOrEmpty(reg.Pack?.RootDir))
                .Select(reg => (
                    RootWithSep: Path.GetFullPath(reg.Pack.RootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + Path.DirectorySeparatorChar,
                    Registration: reg))
                .OrderByDescending(entry => entry.RootWithSep.Length)
                .ToArray();

            knownTypes = new List<Type>();
            IEnumerable<Assembly> initialAssemblies = new[] { typeof(Pawn).Assembly }
                .Concat(loaded.Values.SelectMany(item => item.Assemblies));
            if (extraAssemblies != null) initialAssemblies = initialAssemblies.Concat(extraAssemblies);
            foreach (Assembly assembly in initialAssemblies.Where(a => a != null).Distinct())
            {
                AttachPackIfOwned(assembly);
                knownAssemblies.Add(assembly);
                bool incomplete;
                foreach (Type type in Types(assembly, out incomplete))
                    if (indexedTypes.Add(type)) knownTypes.Add(type);
                if (incomplete) incompleteAssemblies.Add(assembly);
            }
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                observedAssemblies.Enqueue(assembly);
            RefreshTypes();
            foreach (ModAssemblyRegistration registration in loaded.Values)
            {
                Track(registration.Pack); Track(registration.Handler); Track(registration.List);
            }
        }

        private void OnAssemblyLoaded(object sender, AssemblyLoadEventArgs args)
        {
            if (!watching) return;
            Assembly assembly = args?.LoadedAssembly;
            if (assembly != null) observedAssemblies.Enqueue(assembly);
        }

        internal void DetachWatcher()
        {
            if (!watching) return;
            watching = false;
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoaded;
        }

        private void Track(object value) => storage.TryAdd(value, 0);

        private ModAssemblyRegistration AttachPackIfOwned(Assembly assembly)
        {
            if (assembly == null || assembly.IsDynamic || string.IsNullOrEmpty(assembly.Location)) return null;
            string fullLocation;
            try { fullLocation = Path.GetFullPath(assembly.Location); }
            catch { return null; }
            for (int i = 0; i < packRoots.Length; i++)
            {
                if (fullLocation.StartsWith(packRoots[i].RootWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    packRoots[i].Registration.Assemblies.Add(assembly);
                    return packRoots[i].Registration;
                }
            }
            return null;
        }

        private bool ShouldTrackObservedAssembly(Assembly assembly, out ModAssemblyRegistration ownerPack)
        {
            ownerPack = null;
            if (assembly == null || ignoredAssemblies.Contains(assembly)) return false;
            ownerPack = AttachPackIfOwned(assembly);
            if (ownerPack != null) return true;
            if (assembly == typeof(Pawn).Assembly) return true;
            if (assembly.IsDynamic)
            {
                string name = assembly.GetName().Name ?? string.Empty;
                if (IsInternalDynamicAssembly(name))
                {
                    ignoredAssemblies.Add(assembly);
                    return false;
                }
                return true;
            }
            if (LifePlatformAssemblies.Contains(assembly))
            {
                ignoredAssemblies.Add(assembly);
                return false;
            }
            string asmName = assembly.GetName().Name ?? string.Empty;
            if (asmName.StartsWith("System.", StringComparison.Ordinal)
                || asmName.StartsWith("Microsoft.", StringComparison.Ordinal)
                || asmName.Equals("mscorlib", StringComparison.Ordinal)
                || asmName.Equals("netstandard", StringComparison.Ordinal))
            {
                ignoredAssemblies.Add(assembly);
                return false;
            }
            return true;
        }

        private static bool IsInternalDynamicAssembly(string name)
            => name.Equals("Anonymously Hosted DynamicMethods Assembly", StringComparison.Ordinal)
                || name.Equals("LihuatPublications", StringComparison.Ordinal)
                || name.StartsWith("HarmonySharedState", StringComparison.Ordinal)
                || name.StartsWith("DMDASM", StringComparison.Ordinal)
                || name.StartsWith("MonoMod.", StringComparison.Ordinal);

        internal Type[] RefreshTypes()
        {
            var added = new List<Type>();

            void IndexAssembly(Assembly assembly)
            {
                if (assembly == null) return;
                bool fresh = knownAssemblies.Add(assembly);
                bool retryIncomplete = !fresh && incompleteAssemblies.Contains(assembly);
                if (!fresh && !assembly.IsDynamic && !retryIncomplete) return;
                if (fresh && !assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
                    NativePePrescan.EnqueueAssembly(assembly);
                bool incomplete;
                foreach (Type type in Types(assembly, out incomplete))
                    if (indexedTypes.Add(type)) { knownTypes.Add(type); added.Add(type); }
                if (incomplete) incompleteAssemblies.Add(assembly);
                else if (retryIncomplete) incompleteAssemblies.Remove(assembly);
            }

            foreach (ModAssemblyRegistration registration in loaded.Values)
            {
                foreach (Assembly assembly in registration.List.Concat(registration.Pack.assemblies.loadedAssemblies).Distinct().ToArray())
                {
                    if (assembly == null) continue;
                    registration.Assemblies.Add(assembly);
                    IndexAssembly(assembly);
                }
            }

            while (observedAssemblies.TryDequeue(out Assembly observed))
            {
                if (ShouldTrackObservedAssembly(observed, out _))
                    IndexAssembly(observed);
            }

            foreach (Assembly loadedAssembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (knownAssemblies.Contains(loadedAssembly) && !loadedAssembly.IsDynamic && !incompleteAssemblies.Contains(loadedAssembly))
                    continue;
                if (ShouldTrackObservedAssembly(loadedAssembly, out _))
                    IndexAssembly(loadedAssembly);
            }

            // Re-scan any assemblies whose first GetTypes() threw ReflectionTypeLoadException
            // now that newly discovered dependencies may have loaded.
            if (incompleteAssemblies.Count > 0)
            {
                foreach (Assembly incomplete in incompleteAssemblies.ToArray())
                    IndexAssembly(incomplete);
            }

            return added.ToArray();
        }

        internal void Restore()
        {
            int previous = writingThread;
            writingThread = Environment.CurrentManagedThreadId;
            try
            {
                List<ModContentPack> list = running();
                if (list == null || !list.SequenceEqual(packs)) running() = new List<ModContentPack>(packs);
                Track(running());
                foreach (ModAssemblyRegistration registration in loaded.Values) registration.Restore();
                Dictionary<Type, Mod> registered = classes();
                if (registered == null) classes() = registered = new Dictionary<Type, Mod>();
                Track(registered);
                foreach (var item in instances) registered[item.Key] = item.Value;
            }
            finally { writingThread = previous; }
        }
        internal void Register(Type type, Mod instance)
        {
            instances[type] = instance;
            Restore();
        }
        internal IEnumerable<Type> ModTypes(Type baseType)
        {
            if (baseType != typeof(Mod)) throw new ArgumentException("Only mod constructors belong to this registration session.");
            return knownTypes
                .Where(t => !t.IsAbstract && !t.ContainsGenericParameters && typeof(Mod).IsAssignableFrom(t))
                .OrderBy(ModPriority)
                .ToArray();
        }
        private static int ModPriority(Type type)
        {
            Assembly assembly = type.Assembly;
            if (assembly.GetName().Name == "HarmonyMod") return 0;
            if (type == typeof(LibraryMod)) return 1;
            if (assembly == typeof(LibraryMod).Assembly) return 2;
            if (Core.InfrastructureAssemblies.ContainsUnobserved(assembly)) return 3;
            if (Core.ConsumerAssemblies.ContainsUnobserved(assembly)) return 4;
            return 5;
        }
        private static IEnumerable<Type> Types(Assembly assembly, out bool incomplete)
        {
            try
            {
                incomplete = false;
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException error)
            {
                incomplete = true;
                return error.Types.Where(t => t != null);
            }
        }
    }
}
