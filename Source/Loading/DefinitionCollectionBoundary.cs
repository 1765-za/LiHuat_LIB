using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Loading
{
    internal static class DefinitionCollectionBoundary
    {
        private static readonly object sync = new();
        private static readonly List<(MethodInfo Method, DispatchMethod Prefix, DispatchMethod Postfix)> registeredCollectionHooks = new();

        internal static int PendingCollectionHookCount
        {
            get { lock (sync) return registeredCollectionHooks.Count; }
        }

        internal static void Install()
        {
            lock (sync)
            {
                registeredCollectionHooks.Clear();
                foreach (Type type in new[] { typeof(List<>), typeof(Dictionary<,>) })
                    foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (method.Name is "Clear" or "Remove" or "RemoveAll" or "RemoveAt" or "RemoveRange" or "set_Item")
                        {
                            DispatchMethod prefix = Callback(nameof(Remove));
                            NativeDispatcher.Register(method, prefix: prefix);
                            registeredCollectionHooks.Add((method, prefix, null));
                        }
                        else if (method.Name is "Add" or "AddRange" or "Insert" or "InsertRange" or "TryAdd")
                        {
                            DispatchMethod prefix = Callback(nameof(Add));
                            DispatchMethod postfix = Callback(nameof(Added));
                            NativeDispatcher.Register(method, prefix: prefix, postfix: postfix);
                            registeredCollectionHooks.Add((method, prefix, postfix));
                        }
                    }
            }
            FieldWriteProtection.Register(AccessTools.Method(typeof(DefinitionCollectionBoundary), nameof(AllowField)));
            FieldWriteProtection.RegisterAddress(AccessTools.Method(typeof(DefinitionCollectionBoundary), nameof(AllowReference)));
        }

        /// <summary>
        /// Reverts and releases the global open-generic List&lt;&gt; / Dictionary&lt;,&gt; hooks once
        /// mod loading &amp; static constructors finish so runtime gameplay and Waylith rendering
        /// execute native inlined CoreLib collection methods with zero GenericBody wrapper overhead.
        /// Hooks that fail to revert remain queued so subsequent retries can complete cleanly.
        /// FieldWriteProtection, DefDatabase&lt;&gt;, ModContentPack, and DefinitionMutationBoundary
        /// remain active for runtime protection.
        /// </summary>
        internal static int UninstallCollectionHooks()
        {
            lock (sync)
            {
                if (registeredCollectionHooks.Count == 0) return 0;
                int reverted = 0;
                int failed = 0;
                for (int i = registeredCollectionHooks.Count - 1; i >= 0; i--)
                {
                    var (method, prefix, postfix) = registeredCollectionHooks[i];
                    try
                    {
                        if (NativeDispatcher.Unregister(method, prefix: prefix, postfix: postfix))
                            reverted++;
                        registeredCollectionHooks.RemoveAt(i);
                    }
                    catch (Exception error)
                    {
                        failed++;
                        Log.Warning("[LihuatLib.Loading] Failed to revert loading collection hook "
                            + (method.DeclaringType?.Name ?? "?") + "." + method.Name + ": " + error.Message);
                    }
                }
                if (reverted > 0)
                    Log.Message("[LihuatLib.Loading] Reverted " + reverted + " loading-phase generic collection hooks (List<>/Dictionary<,>).");
                if (failed > 0)
                    Log.Warning("[LihuatLib.Loading] " + failed + " loading-phase collection hook(s) failed to revert and remain pending retry.");
                return reverted;
            }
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
