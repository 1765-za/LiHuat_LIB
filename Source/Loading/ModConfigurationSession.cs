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
        internal sealed class EditScope(ModConfigurationSession owner, string[] previous, int thread, int depth) : IDisposable
        {
            public void Dispose() { owner.commitSelection = previous; owner.commitThread = thread; owner.commitDepth = depth; }
        }
        private static readonly FieldInfo data = AccessTools.Field(typeof(ModsConfig), "data");
        private static readonly FieldInfo active = AccessTools.Field(data.FieldType, "activeMods");
        private static readonly FieldInfo commandLine = AccessTools.Field(typeof(ModsConfig), "commandLineModList");
        private static readonly AccessTools.FieldRef<Page_ModsConfig, bool> saves = AccessTools.FieldRefAccess<Page_ModsConfig, bool>("saveChanges");
        private readonly object sync = new();
        private readonly ConditionalWeakTable<Page_ModsConfig, object> editors = new();
        private readonly ModConfigurationSnapshot file = new(GenFilePaths.ModsConfigFilePath);
        private readonly LoadingJournal journal;
        private readonly Action<List<string>> restoreSelection = IndependentIl.Clone(AccessTools.Method(typeof(ModsConfig), nameof(ModsConfig.SetActiveToList))).CreateDelegate<Action<List<string>>>();
        private readonly string executable = Environment.ProcessPath;
        private readonly string workingDirectory = Environment.CurrentDirectory;
        private readonly string[] arguments = Environment.GetCommandLineArgs();
        private string[] accepted = CurrentSelection();
        private string[] commitSelection;
        private int commitThread, commitDepth, openEditors, deniedWrites, deniedRestarts;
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
        private bool UserCommit => commitDepth > 0 && commitThread == Environment.CurrentManagedThreadId;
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
            var scope = new EditScope(this, commitSelection, commitThread, commitDepth);
            commitSelection = CurrentSelection();
            commitThread = Environment.CurrentManagedThreadId;
            commitDepth++;
            return scope;
        }
        internal void CloseEditor(Page_ModsConfig page, EditScope scope)
        {
            scope?.Dispose();
            lock (sync) { if (editors.Remove(page)) openEditors--; }
        }
        internal WriteAttempt BeginWrite(IEnumerable<string> requested)
        {
            Monitor.Enter(sync);
            bool retained = false;
            try
            {
                string[] selection = requested.ToArray();
                bool user = UserCommit && Same(selection, commitSelection);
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
