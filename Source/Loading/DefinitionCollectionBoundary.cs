using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;

namespace LihuatLib.Loading
{
    internal static class DefinitionCollectionBoundary
    {
        internal static void Install()
        {
            foreach (Type type in new[] { typeof(List<>), typeof(Dictionary<,>) })
                foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (method.Name is "Clear" or "Remove" or "RemoveAll" or "RemoveAt" or "RemoveRange" or "set_Item")
                        NativeDispatcher.Register(method, prefix: Callback(nameof(Remove)));
                    else if (method.Name is "Add" or "AddRange" or "Insert" or "InsertRange" or "TryAdd")
                        NativeDispatcher.Register(method, prefix: Callback(nameof(Add)), postfix: Callback(nameof(Added)));
                }
            FieldWriteProtection.Register(AccessTools.Method(typeof(DefinitionCollectionBoundary), nameof(AllowField)));
            FieldWriteProtection.RegisterAddress(AccessTools.Method(typeof(DefinitionCollectionBoundary), nameof(AllowReference)));
        }
        private static DispatchMethod Callback(string name) => new(typeof(DefinitionCollectionBoundary), name) { order = 42200 };
        private static bool Remove(object __instance) => DefinitionLoadBoundary.Registry.AllowsCollection(__instance, false);
        private static bool Add(object __instance, out object __state) => DefinitionLoadBoundary.Registry.TryEnterCollectionAdd(__instance, out __state);
        private static void Added(object __instance, object __state)
        {
            if (__state != null) DefinitionLoadBoundary.Registry.RefreshTrackedCollection(__instance, __state);
        }
        private static bool AllowField(FieldInfo field, object owner, object value) => DefinitionLoadBoundary.Registry.AllowsField(field, owner, value);
        private static bool AllowReference(FieldInfo field, object owner) => DefinitionLoadBoundary.Registry.AllowsReference(field, owner);
    }
}
