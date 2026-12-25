using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using LihuatLib.Configuration;
using Verse;
using Waylith;
using Waylith.Windowing;
using Waylith.Windowing.Backends.Win32;

namespace LihuatLib.Mechanisms
{
    internal static class OffscreenRenderDefense
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int StartCall(ulong authority, IntPtr window, [In] uint[] threads, uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void StopCall(ulong authority);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong CountCall();

        private static StopCall stop;
        private static CountCall hidden;
        private static long blockedRequests;
        private static bool registered;

        internal static bool Watching => stop != null;
        internal static long BlockedWindows => Interlocked.Read(ref blockedRequests) + (long)(hidden?.Invoke() ?? 0);

        internal static void Install()
        {
            if (registered || !LibraryMod.OffscreenRenderDefenseActive || !HighMechanismPolicy.NativeProtection) return;
            Type window = typeof(IWindow).Assembly.GetType("Waylith.Windowing.Core.WindowBase", throwOnError: true);
            Guard(window, "Reveal", nameof(AllowReveal), 0);
            Guard(window, "set_AlwaysOnTop", nameof(AllowTopmost), 0, 1);
            DesktopRenderRequests.Install();
            NativeIlGuards.OnScopeCommitted(() =>
            {
                registered = true;
                if (UnityData.IsInMainThread) Start();
                else LongEventHandler.ExecuteWhenFinished(Start);
            });
        }

        private static void Guard(Type window, string method, string predicate, params int[] arguments)
        {
            MethodInfo target = AccessTools.DeclaredMethod(window, method) ?? throw new MissingMethodException(window.FullName, method);
            MethodInfo gate = AccessTools.DeclaredMethod(typeof(OffscreenRenderDefense), predicate);
            NativeIlGuards.RegisterLayer(target, typeof(OffscreenRenderDefense).FullName + "." + method,
                NativeIlGuards.GateOrder + 150, body => IndependentIl.Guard(target, body, gate, arguments));
        }

        private static bool IsSecondarySurface(IWindow window) =>
            window != null && !window.IsDisposed && !ReferenceEquals(window, EngineApplication.Instance?.Window)
            && window.Kind is WindowKind.Toplevel or WindowKind.Utility;

        private static bool AllowReveal(IWindow window)
        {
            if (!IsSecondarySurface(window)) return true;
            if (!window.AlwaysOnTop && !window.PassThroughInput &&
                (window.NativeHandle is not Win32WindowHandle native || DesktopRenderRequests.IsGameSurface(native.Hwnd))) return true;
            Interlocked.Increment(ref blockedRequests);
            return false;
        }

        private static bool AllowTopmost(IWindow window, bool value)
        {
            if (!value || !IsSecondarySurface(window)) return true;
            Interlocked.Increment(ref blockedRequests);
            return false;
        }

        private static void Start()
        {
            EngineApplication engine = EngineApplication.Instance;
            if (Watching || engine?.Window?.NativeHandle is not Win32WindowHandle main || main.Hwnd == IntPtr.Zero) return;
            try
            {
                var start = NativeModule.Bind<StartCall>("LihuatNative_OffscreenRenderStart");
                var shutdown = NativeModule.Bind<StopCall>("LihuatNative_OffscreenRenderStop");
                var read = NativeModule.Bind<CountCall>("LihuatNative_OffscreenHiddenCount");
                using var process = Process.GetCurrentProcess();
                ProcessThreadCollection threads = process.Threads;
                var ids = new uint[threads.Count];
                for (int i = 0; i < ids.Length; i++) ids[i] = (uint)threads[i].Id;
                if (start(NativeModule.Authority, main.Hwnd, ids, (uint)ids.Length) != 1)
                    throw new InvalidOperationException("Game window observer was not installed.");
                stop = shutdown;
                hidden = read;
                engine.BeforeGraphicsShutdown += Stop;
                Log.Message("[LihuatLib.RenderDefense] Offscreen window observation active.");
            }
            catch (Exception error)
            {
                Log.Warning("[LihuatLib.RenderDefense] Offscreen window observation unavailable: " + error.Message);
            }
        }

        private static void Stop(EngineApplication engine)
        {
            if (stop == null) return;
            stop(NativeModule.Authority);
            stop = null;
            engine.BeforeGraphicsShutdown -= Stop;
        }
    }
}
