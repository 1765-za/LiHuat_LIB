using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using HarmonyLib;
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
        private readonly Dictionary<Type, Mod> instances = new();
        private readonly ConcurrentDictionary<object, byte> storage = new(ReferenceEqualityComparer.Instance);
        private readonly List<Type> knownTypes;
        private readonly HashSet<Assembly> knownAssemblies = new();
        private readonly HashSet<Type> indexedTypes = new();
        internal IEnumerable<ModContentPack> Packs => packs;
        internal IEnumerable<Type> KnownTypes => knownTypes;
        private int writingThread;
        internal bool InternalWrite => writingThread == Environment.CurrentManagedThreadId;
        internal bool Owns(object value) => value != null && storage.ContainsKey(value);
        internal bool OwnsField(FieldInfo field, object owner) => field.DeclaringType == typeof(LoadedModManager)
            && field.Name is "runningMods" or "runningModClasses" || Owns(owner);
        internal ModRegistrationSession(ModLoadingCapture capture)
        {
            packs = capture.Packs;
            loaded = capture.Seal();
            knownTypes = new List<Type>();
            foreach (Assembly assembly in new[] { typeof(Pawn).Assembly }.Concat(loaded.Values.SelectMany(item => item.Assemblies)).Distinct())
            {
                knownAssemblies.Add(assembly);
                foreach (Type type in Types(assembly)) if (indexedTypes.Add(type)) knownTypes.Add(type);
            }
            foreach (ModAssemblyRegistration registration in loaded.Values)
            {
                Track(registration.Pack); Track(registration.Handler); Track(registration.List);
            }
        }
        private void Track(object value) => storage.TryAdd(value, 0);
        internal Type[] RefreshTypes()
        {
            var added = new List<Type>();
            foreach (ModAssemblyRegistration registration in loaded.Values)
                foreach (Assembly assembly in registration.List.Concat(registration.Pack.assemblies.loadedAssemblies).Distinct().ToArray())
                {
                    bool fresh = knownAssemblies.Add(assembly);
                    registration.Assemblies.Add(assembly);
                    if (!fresh && !assembly.IsDynamic) continue;
                    foreach (Type type in Types(assembly))
                        if (indexedTypes.Add(type)) { knownTypes.Add(type); added.Add(type); }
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
                .Where(t => !t.IsAbstract && !t.ContainsGenericParameters && typeof(Mod).IsAssignableFrom(t)).ToArray();
        }
        private static IEnumerable<Type> Types(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException error) { return error.Types.Where(t => t != null); }
        }
    }
}
