using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace LihuatLib.Loading
{
    internal static class LoadingInitializationCallbacks
    {
        private static readonly MethodInfo entry = AccessTools.Method(typeof(LoadedModManager), nameof(LoadedModManager.LoadModXML));
        internal static void BeforeXml(bool hotReload)
        {
            HarmonyLib.Patches patches = Harmony.GetPatchInfo(entry);
            if (patches == null) return;
            foreach (MethodInfo callback in PatchProcessor.GetSortedPatchMethods(entry, patches.Prefixes.ToArray()))
            {
                if (callback.ReturnType != typeof(void) && callback.ReturnType != typeof(bool)) continue;
                ParameterInfo[] parameters = callback.GetParameters();
                if (parameters.Any(parameter => parameter.ParameterType.IsByRef
                    || parameter.Name is not ("hotReload" or "__0" or "__originalMethod"))) continue;
                object[] arguments = parameters.Select(parameter => parameter.Name == "__originalMethod" ? (object)entry : hotReload).ToArray();
                try { callback.Invoke(null, arguments); }
                catch (Exception error)
                {
                    Exception failure = error is TargetInvocationException invocation ? invocation.InnerException ?? error : error;
                    Log.Error("[LihuatLib.Loading] Initialization callback failed: " + callback.DeclaringType.FullName + "." + callback.Name + "\n" + failure);
                }
            }
        }
    }
}
