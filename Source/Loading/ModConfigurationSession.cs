using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using LihuatLib.Mechanisms;
using RimWorld;
using UnityEngine;
using Verse;

namespace LihuatLib.Loading
{
    internal sealed class ModConfigurationSession
    {
        internal sealed class WriteAttempt(ModConfigurationSession owner, string[] selection, bool user)
        {
            internal readonly ModConfigurationSession Owner = owner;
            internal readonly string[] Selection = selection;
            internal readonly bool User = user;
        }
        internal sealed class EditScope(ModConfigurationSession owner, EditScope previous, string[] selection, List<string> saveList = null) : IDisposable
        {
            private readonly int thread = Environment.CurrentManagedThreadId;
            private bool consumed;
            internal bool Allows(IEnumerable<string> request, string[] values)
            {
                if (thread != Environment.CurrentManagedThreadId || !Same(selection, values)) return false;
                if (saveList == null) return true;
                if (consumed || !ReferenceEquals(request, saveList)) return false;
                consumed = true;
                return true;
            }
            public void Dispose() => owner.edit = previous;
        }
        private static readonly FieldInfo data = AccessTools.Field(typeof(ModsConfig), "data");
        private static readonly FieldInfo active = AccessTools.Field(data.FieldType, "activeMods");
        private static readonly FieldInfo commandLine = AccessTools.Field(typeof(ModsConfig), "commandLineModList");
        private static readonly AccessTools.FieldRef<Page_ModsConfig, bool> saves = AccessTools.FieldRefAccess<Page_ModsConfig, bool>("saveChanges");
        private readonly object sync = new();
        private readonly ConditionalWeakTable<Page_ModsConfig, object> editors = new();
        private readonly ConditionalWeakTable<Dialog_ModMismatch, string[]> saveLists = new();
        private readonly ModConfigurationSnapshot file = new(GenFilePaths.ModsConfigFilePath);
        private readonly LoadingJournal journal;
        private readonly Action<List<string>> restoreSelection = IndependentIl.Clone(AccessTools.Method(typeof(ModsConfig), nameof(ModsConfig.SetActiveToList))).CreateDelegate<Action<List<string>>>();
        private readonly string executable = Environment.ProcessPath;
        private readonly string workingDirectory = Environment.CurrentDirectory;
        private readonly string[] arguments = Environment.GetCommandLineArgs();
        private readonly Dictionary<string, string> baselineSensitiveEnv = ProcessLaunchBoundary.StartupSensitiveEnvironment;
        private string[] accepted = CurrentSelection();
        private EditScope edit;
        private int openEditors, deniedWrites, deniedRestarts;
        private bool rejectedChange, restartAccepted;
        internal ModConfigurationSession(LoadingJournal journal)
        {
            this.journal = journal;
            AppDomain.CurrentDomain.ProcessExit += OnExit;
            journal?.Write("configuration.protected", json =>
            {
                json.WriteString("profileSha256", file.Hash);
                LoadingJournal.Strings(json, "packages", accepted);
            });
        }
        internal static string[] CurrentSelection() => ((List<string>)active.GetValue(data.GetValue(null))).ToArray();
        private static bool Same(IEnumerable<string> left, IEnumerable<string> right) => left.SequenceEqual(right, StringComparer.OrdinalIgnoreCase);
        internal void OpenEditor(Page_ModsConfig page)
        {
            lock (sync)
            {
                if (editors.TryGetValue(page, out _)) return;
                if (openEditors == 0) RestoreMemory();
                editors.Add(page, new object());
                openEditors++;
            }
        }
        internal EditScope BeginEditorCommit(Page_ModsConfig page)
        {
            if (!editors.TryGetValue(page, out _) || !saves(page)) return null;
            return edit = new EditScope(this, edit, CurrentSelection());
        }
        internal void CloseEditor(Page_ModsConfig page, EditScope scope)
        {
            scope?.Dispose();
            lock (sync) { if (editors.Remove(page)) openEditors--; }
        }
        internal void OpenMismatch(Dialog_ModMismatch dialog, List<string> mods) => saveLists.AddOrUpdate(dialog, mods.ToArray());
        internal EditScope BeginSaveListCommit(Dialog_ModMismatch dialog, List<string> mods)
        {
            if (!UnityData.IsInMainThread || Event.current?.rawType is not (EventType.MouseDown or EventType.MouseUp or EventType.KeyDown or EventType.Used)
                || !saveLists.TryGetValue(dialog, out string[] displayed) || !Same(mods, displayed)) return null;
            WindowStack stack = Find.WindowStack;
            if (!stack.IsOpen(dialog)) return null;
            for (int i = stack.Count - 1; i >= 0; i--)
            {
                if (stack[i] is not Dialog_MessageBox box || !stack.GetsInput(box)) continue;
                Action action = box.buttonAAction;
                if (action?.Target != dialog || action.Method.DeclaringType != typeof(Dialog_ModMismatch) || action != box.acceptAction) return null;
                // During play, the list from the save differs from the running selection until the next launch.
                return edit = new EditScope(this, edit, displayed, mods);
            }
            return null;
        }
        internal WriteAttempt BeginWrite(IEnumerable<string> requested)
        {
            Monitor.Enter(sync);
            bool retained = false;
            try
            {
                string[] selection = requested.ToArray();
                bool user = edit?.Allows(requested, selection) == true;
                if (!user && !Same(selection, accepted))
                {
                    rejectedChange = true; restartAccepted = false; deniedWrites++;
                    journal?.Write("configuration.write.rejected", json =>
                    {
                        json.WriteString("caller", LoadingJournal.Caller());
                        LoadingJournal.Strings(json, "requested", selection);
                        LoadingJournal.Strings(json, "retained", accepted);
                    });
                    if (openEditors == 0) RestoreMemory();
                    return null;
                }
                retained = true;
                return new WriteAttempt(this, selection, user);
            }
            finally { if (!retained) Monitor.Exit(sync); }
        }
        internal void CompleteWrite(WriteAttempt attempt, Exception failure)
        {
            try
            {
                if (failure != null) { ReconcileFile("write.failure"); return; }
                if ((bool)commandLine.GetValue(null)) return;
                byte[] written = file.Read();
                if (!Same(ModConfigurationSnapshot.Selection(written), attempt.Selection))
                {
                    rejectedChange = true; restartAccepted = false; deniedWrites++;
                    file.Restore(); RestoreMemory();
                    journal?.Write("configuration.write.replaced");
                    return;
                }
                accepted = attempt.Selection;
                file.Accept(written);
                if (attempt.User) { rejectedChange = false; restartAccepted = false; }
                journal?.Write("configuration.write.accepted", json =>
                {
                    json.WriteBoolean("playerEdit", attempt.User);
                    json.WriteString("profileSha256", file.Hash);
                    LoadingJournal.Strings(json, "packages", accepted);
                });
            }
            finally { Monitor.Exit(sync); }
        }
        private void RestoreMemory()
        {
            if (!Same(CurrentSelection(), accepted)) restoreSelection(accepted.ToList());
        }
        private bool ReconcileFile(string boundary)
        {
            byte[] actual = file.Read();
            if (file.Matches(actual)) return true;
            rejectedChange = true; restartAccepted = false;
            string observed = LoadingJournal.Hash(actual);
            file.Restore();
            if (openEditors == 0) RestoreMemory();
            journal?.Write("configuration.disk.restored", json =>
            {
                json.WriteString("boundary", boundary);
                json.WriteString("observedSha256", observed);
                json.WriteString("restoredSha256", file.Hash);
            });
            return false;
        }
        internal bool RequestRestart()
        {
            lock (sync)
            {
                bool unchanged = ReconcileFile("restart.request");
                if (!unchanged || rejectedChange)
                {
                    deniedRestarts++;
                    journal?.Write("restart.request.rejected", json => json.WriteString("caller", LoadingJournal.Caller()));
                    return false;
                }
                if (!restartAccepted) journal?.Write("restart.request.accepted", json => json.WriteString("profileSha256", file.Hash));
                restartAccepted = true;
                return true;
            }
        }
        internal bool LaunchRestart()
        {
            lock (sync)
            {
                if (ReconcileFile("restart.launch") && restartAccepted && !rejectedChange) return true;
                journal?.Write("restart.launch.rejected");
                return false;
            }
        }
        internal ProcessStartInfo ValidateStartInfo(ProcessStartInfo info)
        {
            if (info == null || info.UseShellExecute)
            {
                restartAccepted = false;
                journal?.Write("restart.arguments.rejected");
                throw new InvalidOperationException("The restart context differs from the accepted game session.");
            }
            int start = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            string[] expected = arguments.Skip(start).Where(value => !value.StartsWith("-WaitForExitingPid", StringComparison.OrdinalIgnoreCase))
                .Append("-WaitForExitingPid=" + Environment.ProcessId).ToArray();
            if (!string.Equals(info.FileName, executable, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(info.WorkingDirectory, workingDirectory, StringComparison.OrdinalIgnoreCase)
                || !info.ArgumentList.SequenceEqual(expected, StringComparer.Ordinal))
            {
                restartAccepted = false;
                journal?.Write("restart.arguments.rejected");
                throw new InvalidOperationException("The restart context differs from the accepted game session.");
            }
            if (!ProcessLaunchBoundary.SanitizeRestartEnvironment(info, baselineSensitiveEnv, out _, out List<string> sanitizedKeys))
            {
                restartAccepted = false;
                journal?.Write("restart.environment.rejected", json => LoadingJournal.Strings(json, "keys", sanitizedKeys ?? new List<string>()));
                throw new InvalidOperationException("The restart environment differs from the accepted game session.");
            }
            if (sanitizedKeys != null && sanitizedKeys.Count > 0)
            {
                journal?.Write("restart.environment.sanitized", json => LoadingJournal.Strings(json, "keys", sanitizedKeys));
                try { Log.Warning("[LihuatLib.Restart] Sanitized injected CLR environment variables before restart: " + string.Join(",", sanitizedKeys)); } catch { }
            }
            journal?.Write("restart.launch.accepted", json =>
            {
                json.WriteString("executable", info.FileName);
                LoadingJournal.Strings(json, "arguments", info.ArgumentList);
                json.WriteString("profileSha256", file.Hash);
            });
            return info;
        }
        internal void Shutdown()
        {
            lock (sync) ReconcileFile("shutdown");
        }
        private void OnExit(object sender, EventArgs args)
        {
            try
            {
                Shutdown();
                journal?.Write("session.closed", json =>
                {
                    json.WriteNumber("deniedWrites", deniedWrites);
                    json.WriteNumber("deniedRestarts", deniedRestarts);
                    json.WriteString("profileSha256", file.Hash);
                });
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            { journal?.Write("configuration.recovery.failed", json => json.WriteString("error", error.Message)); }
        }
    }
}
