using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using LihuatLib.Mechanisms;
using LudeonTK;
using UnityEngine;
using Verse;

namespace LihuatLib.Core
{
    public static class DeveloperExecution
    {
        private const BindingFlags StaticMethod = BindingFlags.Static | BindingFlags.NonPublic;
        private static readonly MethodInfo apply = typeof(DeveloperExecution).GetMethod(nameof(Apply), StaticMethod);
        private static readonly MethodInfo playerDispatch = Assembly.GetEntryAssembly()?.GetType("RimWorldWaylith.Imgui.ImguiDispatch")
            ?.GetMethod("DispatchInput", BindingFlags.Instance | BindingFlags.Public);
        private static readonly Assembly guiRuntime = Type.GetType("Waylith.UnityCompat.UnityWorld, Waylith.UnityCompat")?.Assembly;
        private static readonly Assembly linqRuntime = typeof(Enumerable).Assembly;
        private static readonly Assembly harmonyRuntime = typeof(Harmony).Assembly;
        private sealed record Selection(Pawn Pawn);
        [ThreadStatic] private static Selection selection;
        private static int activeSelectionCount;

        internal static bool Enabled => Prefs.DevMode && LibraryMod.Mechanics.DeveloperExemption;
        internal static bool AllowsGlobalActions => Volatile.Read(ref activeSelectionCount) > 0 && selection is { Pawn: null } && Active;

        // Once Apply verifies genuine player UI input and a vanilla debug callback, nested Harmony/mod hooks inside Pawn.Kill/DeSpawn must not drop exemption mid-operation.
        public static bool Active => Volatile.Read(ref activeSelectionCount) > 0 && selection != null && Enabled && StackContains(apply);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Allows(Thing thing)
        {
            if (Volatile.Read(ref activeSelectionCount) == 0 || thing == null || selection == null) return false;
            Pawn pawn = selection.Pawn;
            return (pawn == null || thing == pawn || thing is Corpse corpse && corpse.InnerPawn == pawn) && Active;
        }

        internal static bool PlayerInput()
        {
            Event input = Event.current;
            return UnityData.IsInMainThread && input != null
                && input.rawType is EventType.MouseDown or EventType.MouseUp or EventType.KeyDown or EventType.Used
                && playerDispatch != null && TrustedPath(playerDispatch);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool StackContains(MethodBase entry)
        {
            if (entry == null) return false;
            StackFrame[] frames = new StackTrace(1, false).GetFrames();
            if (frames == null) return false;
            for (int i = 0; i < frames.Length; i++)
                if (Equals(frames[i].GetMethod(), entry)) return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TrustedPath(MethodBase entry)
        {
            foreach (StackFrame frame in new StackTrace(1, false).GetFrames())
            {
                MethodBase method = frame.GetMethod();
                Type type = method?.DeclaringType;
                if (Equals(method, entry)) return true;
                if (type != null && type.Assembly != typeof(Pawn).Assembly
                    && type.Assembly != playerDispatch?.DeclaringType.Assembly
                    && type.Assembly != guiRuntime
                    && !InfrastructureAssemblies.Contains(type.Assembly)
                    && type.Assembly != typeof(object).Assembly
                    && type.Assembly != typeof(Event).Assembly
                    && type.Assembly != linqRuntime
                    && type.Assembly != harmonyRuntime
                    && !NativeRuntime.OwnsPublication(type.Module)) return false;
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Apply(Action callback, Action<Pawn> pawnCallback, Pawn pawn)
        {
            Delegate developer = pawnCallback ?? (Delegate)callback;
            if (!Enabled || Current.ProgramState != ProgramState.Playing || !DeveloperActionBoundary.VanillaCallback(developer)
                || !PlayerInput() || !DeveloperActionBoundary.ProtectCallback(developer))
            {
                Invoke();
                return;
            }

            LihuatGame game = LihuatGame.Current;
            Selection previous = selection;
            DebugTool tool = DebugTools.curTool;
            if (previous == null) Interlocked.Increment(ref activeSelectionCount);
            selection = new Selection(pawn);
            Action complete = null;
            try
            {
                complete = game?.Subjects.CaptureDeveloperChanges(pawn);
                complete += game?.Lifecycle.CaptureDeveloperChanges(pawn);
                Invoke();
            }
            finally
            {
                try
                {
                    DeveloperActionBoundary.CaptureTool(tool);
                    complete?.Invoke();
                }
                finally
                {
                    selection = previous;
                    if (previous == null) Interlocked.Decrement(ref activeSelectionCount);
                }
            }

            void Invoke()
            {
                if (pawnCallback == null) callback();
                else pawnCallback(pawn);
            }
        }
    }
}
