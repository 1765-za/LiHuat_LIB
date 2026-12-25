using System;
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
            MethodInfo launch = AccessTools.Method(typeof(RestartManager), nameof(RestartManager.LaunchReplacementIfRequested));
            ModConfigurationBoundary.Preserve(launch);
            NativeDispatcher.Register(launch,
                prefix: new DispatchMethod(typeof(RestartBoundary), nameof(Launch)) { order = 43100 },
                finalizer: new DispatchMethod(typeof(RestartBoundary), nameof(LaunchFinished)) { order = 43100 });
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
        private static bool Launch(out bool __state)
        {
            __state = false;
            if (!requested()) return true;
            if (!ModConfigurationBoundary.Session.LaunchRestart()) return false;
            ProcessLaunchBoundary.BeginAuthorizedRestart();
            NativeProcessGate.BeginAuthorizedRestart();
            __state = true;
            return true;
        }
        private static Exception LaunchFinished(bool __state, Exception __exception)
        {
            if (__state)
            {
                NativeProcessGate.EndAuthorizedRestart();
                ProcessLaunchBoundary.EndAuthorizedRestart();
            }
            return __exception;
        }
        private static ProcessStartInfo StartInfo(ICommandLine commandLineAccessor, ProcessStartInfo value)
            => ModConfigurationBoundary.Session.ValidateStartInfo(value);
        private static void Shutdown() => ModConfigurationBoundary.Session.Shutdown();
    }
}
