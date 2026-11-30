using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using Verse;
using Waylith;
using Waylith.CLI;

namespace LihuatLib.Loading
{
    internal static class RestartBoundary
    {
        private static readonly AccessTools.FieldRef<bool> requested =
            AccessTools.StaticFieldRefAccess<bool>(AccessTools.Field(typeof(RestartManager), "_restartRequested"));
        internal static void Install()
        {
            Register(AccessTools.Method(typeof(GenCommandLine), nameof(GenCommandLine.Restart)), nameof(Request));
            Register(AccessTools.Method(typeof(RestartManager), nameof(RestartManager.RequestRestart)), nameof(Request));
            Register(AccessTools.Method(typeof(RestartManager), nameof(RestartManager.LaunchReplacementIfRequested)), nameof(Launch));
            MethodInfo startInfo = AccessTools.Method(typeof(RestartManager), "BuildRestartStartInfo");
            ModConfigurationBoundary.Preserve(startInfo);
            NativeIlGuards.Filter(startInfo, AccessTools.Method(typeof(RestartBoundary), nameof(StartInfo)));
            NativeDispatcher.Register(AccessTools.Method(typeof(Root), nameof(Root.Shutdown)),
                prefix: new DispatchMethod(typeof(RestartBoundary), nameof(Shutdown)) { order = 43100 });
        }
        private static void Register(MethodInfo method, string prefix)
        {
            ModConfigurationBoundary.Preserve(method);
            NativeDispatcher.Register(method, prefix: new DispatchMethod(typeof(RestartBoundary), prefix) { order = 43100 });
        }
        private static bool Request() => ModConfigurationBoundary.Session.RequestRestart();
        private static bool Launch() => !requested() || ModConfigurationBoundary.Session.LaunchRestart();
        private static ProcessStartInfo StartInfo(ICommandLine commandLineAccessor, ProcessStartInfo value)
            => ModConfigurationBoundary.Session.ValidateStartInfo(value);
        private static void Shutdown() => ModConfigurationBoundary.Session.Shutdown();
    }
}
