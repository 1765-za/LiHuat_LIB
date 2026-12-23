using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Loading
{
    internal static class LoadingRegistryBoundary
    {
        private static readonly Type modPackListType = typeof(List<ModContentPack>);
        private static readonly Type assemblyListType = typeof(List<Assembly>);
        private static readonly Type modDictionaryType = typeof(Dictionary<Type, Mod>);
        private static ModRegistrationSession current;
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Attach(ModRegistrationSession session)
        {
            if (!Core.InfrastructureAssemblies.IsCaller(Assembly.GetCallingAssembly(), typeof(LoadingRegistryBoundary).Assembly))
                throw new UnauthorizedAccessException("Registry ownership requires the library loading boundary.");
            current = session;
        }
        internal static void Install()
        {
            foreach (MethodInfo method in typeof(List<ModContentPack>).GetMethods(BindingFlags.Public | BindingFlags.Instance))
                if (method.Name is "Clear" or "Remove" or "RemoveAll" or "RemoveAt" or "RemoveRange" or "set_Item")
                    NativeDispatcher.Register(method, prefix: new DispatchMethod(typeof(LoadingRegistryBoundary), nameof(AllowMutation)) { order = 41000 });
            foreach (MethodInfo method in typeof(Dictionary<Type, Mod>).GetMethods(BindingFlags.Public | BindingFlags.Instance))
                if (method.Name is "Clear" or "Remove" or "set_Item")
                    NativeDispatcher.Register(method, prefix: new DispatchMethod(typeof(LoadingRegistryBoundary), nameof(AllowMutation)) { order = 41000 });
            FieldWriteProtection.Register(AccessTools.Method(typeof(LoadingRegistryBoundary), nameof(AllowFieldWrite)));
            FieldWriteProtection.Prepare();
        }
        private static bool AllowMutation(object __instance)
        {
            if (__instance == null) return true;
            Type type = __instance.GetType();
            if (!ReferenceEquals(type, modPackListType) && !ReferenceEquals(type, assemblyListType) && !ReferenceEquals(type, modDictionaryType)) return true;
            ModRegistrationSession active = current;
            return active == null || active.InternalWrite || !active.Owns(__instance);
        }
        private static bool AllowFieldWrite(FieldInfo field, object owner, object value)
        {
            ModRegistrationSession active = current;
            return active == null || active.InternalWrite || !active.OwnsField(field, owner);
        }
    }
}
