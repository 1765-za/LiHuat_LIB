using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using RimWorld;
using Verse;

namespace LihuatLib.Loading
{
    internal static class ModConfigurationBoundary
    {
        private static ModConfigurationSession session;
        internal static ModConfigurationSession Session => session;
        internal static void Install()
        {
            session = new ModConfigurationSession(LoadingDiagnostics.Journal);
            Register(AccessTools.Method(typeof(ModsConfig), nameof(ModsConfig.Save)), nameof(Save), nameof(Saved));
            Register(AccessTools.Method(typeof(ModsConfig), nameof(ModsConfig.SaveFromList)), nameof(SaveList), nameof(Saved));
            Register(AccessTools.Method(typeof(Page_ModsConfig), nameof(Page_ModsConfig.PreOpen)), nameof(OpenEditor), null);
            Register(AccessTools.Method(typeof(Page_ModsConfig), nameof(Page_ModsConfig.PostClose)), nameof(CloseEditor), nameof(EditorClosed));
            Register(AccessTools.DeclaredMethod(typeof(Dialog_ModMismatch), nameof(Dialog_ModMismatch.PreOpen)), nameof(OpenMismatch), null);
            Register(AccessTools.DeclaredMethod(typeof(Dialog_ModMismatch), "HandleChangeLoadedModClicked"), nameof(ConfirmSaveList), nameof(SaveListFinished));
            RestartBoundary.Install();
        }
        private static void Register(MethodInfo method, string prefix, string finalizer)
        {
            Preserve(method);
            NativeDispatcher.Register(method, prefix: Callback(prefix), finalizer: finalizer == null ? null : Callback(finalizer));
        }
        internal static void Preserve(MethodInfo method) => NativeIlGuards.RegisterLayer(method, typeof(ModConfigurationBoundary).FullName,
            NativeIlGuards.BodyOrder, _ => IndependentIl.Clone(method));
        private static DispatchMethod Callback(string name) => new(typeof(ModConfigurationBoundary), name) { order = 43000 };
        private static bool Save(out ModConfigurationSession.WriteAttempt __state)
        { __state = session.BeginWrite(ModConfigurationSession.CurrentSelection()); return __state != null; }
        private static bool SaveList(List<string> mods, out ModConfigurationSession.WriteAttempt __state)
        { __state = session.BeginWrite(mods); return __state != null; }
        private static Exception Saved(ModConfigurationSession.WriteAttempt __state, Exception __exception)
        {
            if (__state != null) __state.Owner.CompleteWrite(__state, __exception);
            return __exception;
        }
        private static void OpenEditor(Page_ModsConfig __instance) => session.OpenEditor(__instance);
        private static void CloseEditor(Page_ModsConfig __instance, out ModConfigurationSession.EditScope __state)
            => __state = session.BeginEditorCommit(__instance);
        private static Exception EditorClosed(Page_ModsConfig __instance, ModConfigurationSession.EditScope __state, Exception __exception)
        {
            session.CloseEditor(__instance, __state);
            return __exception;
        }
        private static void OpenMismatch(Dialog_ModMismatch __instance, List<string> ___loadedModIdsList)
            => session.OpenMismatch(__instance, ___loadedModIdsList);
        private static bool ConfirmSaveList(Dialog_ModMismatch __instance, List<string> ___loadedModIdsList, out ModConfigurationSession.EditScope __state)
        {
            __state = session.BeginSaveListCommit(__instance, ___loadedModIdsList);
            return __state != null;
        }
        private static Exception SaveListFinished(ModConfigurationSession.EditScope __state, Exception __exception)
        {
            __state?.Dispose();
            return __exception;
        }
    }
}
