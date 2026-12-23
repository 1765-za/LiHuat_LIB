using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Verse;

namespace LihuatLib.Loading
{
    internal sealed class LoadingJournal
    {
        private readonly object sync = new();
        private readonly Dictionary<string, int> occurrences = new(StringComparer.Ordinal);
        private readonly string path;
        private bool unavailable;
        internal LoadingJournal()
        {
            string folder = Path.Combine(GenFilePaths.ConfigFolderPath, "LihuatLib", "Loading");
            Directory.CreateDirectory(folder);
            path = Path.Combine(folder, "session-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Environment.ProcessId + ".jsonl");
        }
        internal void Write(string phase, Action<Utf8JsonWriter> details = null)
        {
            lock (sync)
            {
                if (unavailable) return;
                occurrences.TryGetValue(phase, out int count);
                occurrences[phase] = ++count;
                if (count > 3 && phase != "session.closed") return;
                try
                {
                    using var buffer = new MemoryStream();
                    using (var json = new Utf8JsonWriter(buffer))
                    {
                        json.WriteStartObject();
                        json.WriteString("utc", DateTime.UtcNow);
                        json.WriteNumber("pid", Environment.ProcessId);
                        json.WriteString("phase", phase);
                        json.WriteNumber("occurrence", count);
                        details?.Invoke(json);
                        json.WriteEndObject();
                    }
                    using var output = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                    buffer.WriteTo(output);
                    output.WriteByte(10);
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                    unavailable = true;
                    Log.Warning("[LihuatLib.Loading] Journal unavailable: " + error.Message);
                }
            }
        }
        internal static void Strings(Utf8JsonWriter json, string name, IEnumerable<string> values)
        {
            json.WriteStartArray(name);
            foreach (string value in values) json.WriteStringValue(value);
            json.WriteEndArray();
        }
        internal static string Hash(byte[] bytes) => bytes == null ? null : Convert.ToHexString(SHA256.HashData(bytes));
        internal static string Caller()
        {
            foreach (StackFrame frame in new StackTrace(2, false).GetFrames())
            {
                MethodBase method = frame.GetMethod();
                Assembly assembly = method?.DeclaringType?.Assembly;
                if (assembly == null || assembly.IsDynamic || assembly == typeof(LoadingJournal).Assembly
                    || assembly == typeof(object).Assembly || assembly == typeof(Pawn).Assembly
                    || assembly == typeof(HarmonyLib.Harmony).Assembly || assembly == typeof(Waylith.RestartManager).Assembly) continue;
                return method.DeclaringType.FullName + "." + method.Name;
            }
            return null;
        }
    }

    internal static class LoadingDiagnostics
    {
        private static LoadingJournal journal;
        internal static LoadingJournal Journal => journal;
        internal static void Open(IEnumerable<ModContentPack> packs, bool military)
        {
            if (journal != null) return;
            try { journal = new LoadingJournal(); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                Log.Warning("[LihuatLib.Loading] Journal unavailable: " + error.Message);
                return;
            }
            journal.Write("session.started", json =>
            {
                Assembly library = typeof(LoadingDiagnostics).Assembly;
                json.WriteString("executable", Environment.ProcessPath);
                json.WriteString("configuration", GenFilePaths.ModsConfigFilePath);
                json.WriteString("library", library.Location);
                json.WriteString("mvid", library.ManifestModule.ModuleVersionId);
                json.WriteString("sha256", LoadingJournal.Hash(File.ReadAllBytes(library.Location)));
                json.WriteBoolean("military", military);
                LoadingJournal.Strings(json, "arguments", Environment.GetCommandLineArgs());
                LoadingJournal.Strings(json, "loadedPackages", packs.Select(pack => pack.PackageId));
            });
        }
        internal static void BootstrapReady() => journal?.Write("library.bootstrap-ready", json =>
        {
            json.WriteBoolean("bootstrapReady", true);
            json.WriteBoolean("ready", false);
            json.WriteBoolean("preparationPending", true);
            json.WriteNumber("pendingInstallFailures", Core.LibraryPreparation.InstallFailureCount);
            json.WriteNumber("isolatedFailures", 0);
            json.WriteNumber("optionalFailures", LibraryBootstrap.OptionalFailureCount);
            json.WriteBoolean("earlyRecovered", ModLoadingBootstrap.EarlyRecovered);
            json.WriteNumber("registeredMethods", Mechanisms.NativeIlGuards.Count);
            json.WriteString("nativeLibrary", Mechanisms.NativeEntryBackend.Path);
            json.WriteString("earlyStage", ModLoadingBootstrap.EarlyStage);
            json.WriteNumber("preProtectedConsumers", ModLoadingBootstrap.PreProtectedConsumers);
            json.WriteNumber("reclaimedHubs", Mechanisms.StartupHubReclaim.ReclaimedCount);
        });
        internal static void Ready() => journal?.Write("library.ready", json =>
        {
            json.WriteBoolean("bootstrapReady", true);
            json.WriteBoolean("preparationComplete", true);
            json.WriteBoolean("ready", true);
            json.WriteNumber("isolatedFailures", 0);
            json.WriteNumber("optionalFailures", LibraryBootstrap.OptionalFailureCount);
            json.WriteBoolean("earlyRecovered", ModLoadingBootstrap.EarlyRecovered);
            json.WriteNumber("registeredMethods", Mechanisms.NativeIlGuards.Count);
            json.WriteString("nativeLibrary", Mechanisms.NativeEntryBackend.Path);
            json.WriteString("earlyStage", ModLoadingBootstrap.EarlyStage);
            json.WriteNumber("preProtectedConsumers", ModLoadingBootstrap.PreProtectedConsumers);
            json.WriteNumber("reclaimedHubs", Mechanisms.StartupHubReclaim.ReclaimedCount);
        });
        internal static void Degraded(bool scopeCompleted, IReadOnlyList<string> failures) => journal?.Write("library.degraded", json =>
        {
            json.WriteBoolean("bootstrapReady", LibraryBootstrap.BootstrapReady);
            json.WriteBoolean("ready", false);
            json.WriteBoolean("scopeCompleted", scopeCompleted);
            json.WriteNumber("isolatedFailures", failures?.Count ?? 0);
            json.WriteNumber("optionalFailures", LibraryBootstrap.OptionalFailureCount);
            json.WriteBoolean("earlyRecovered", ModLoadingBootstrap.EarlyRecovered);
            json.WriteNumber("registeredMethods", Mechanisms.NativeIlGuards.Count);
            json.WriteString("nativeLibrary", Mechanisms.NativeEntryBackend.Path);
            json.WriteString("earlyStage", ModLoadingBootstrap.EarlyStage);
            json.WriteNumber("preProtectedConsumers", ModLoadingBootstrap.PreProtectedConsumers);
            json.WriteNumber("reclaimedHubs", Mechanisms.StartupHubReclaim.ReclaimedCount);
            if (failures != null && failures.Count > 0) LoadingJournal.Strings(json, "failures", failures.Take(32));
        });
    }
}
