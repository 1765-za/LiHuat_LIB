using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security;
using System.Threading;
using HarmonyLib;
using LihuatLib.Core;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Loading
{
    /// <summary>
    /// Enforces managed Process.Start boundaries under Military / Nuclear mode to prevent unauthorized
    /// external process spawning, bypasses of RestartBoundary, and CLR profiler/startup-hook env injection.
    /// </summary>
    internal static class ProcessLaunchBoundary
    {
        private static readonly string[] sensitiveExactKeys =
        {
            "CORECLR_ENABLE_PROFILING",
            "CORECLR_PROFILER",
            "CORECLR_PROFILER_PATH",
            "CORECLR_PROFILER_PATH_32",
            "CORECLR_PROFILER_PATH_64",
            "COR_ENABLE_PROFILING",
            "COR_PROFILER",
            "COR_PROFILER_PATH",
            "COR_PROFILER_PATH_32",
            "COR_PROFILER_PATH_64",
            "COMPlus_EnableProfiling",
            "COMPlus_Profiler",
            "COMPlus_ProfilerPath",
            "COMPlus_StartupHooks",
            "COMPlus_EnableDiagnostics",
            "DOTNET_STARTUP_HOOKS",
            "DOTNET_ADDITIONAL_DEPS",
            "DOTNET_EnableDiagnostics",
            "DOTNET_EnableDiagnostics_IPC",
            "LD_PRELOAD",
        };

        private static readonly HashSet<string> dangerousExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse",
            ".wsf", ".wsh", ".msi", ".msp", ".com", ".scr", ".pif", ".hta",
            ".dll", ".cpl", ".lnk", ".jar"
        };

        private static readonly string processExecutable = Environment.ProcessPath ?? string.Empty;
        private static readonly FieldInfo explicitEnvField = AccessTools.Field(typeof(ProcessStartInfo), "_environmentVariables");
        private static readonly Dictionary<string, string> startupSensitiveEnv = SnapshotSensitiveEnvironment();
        private static int militaryEnabled;
        private static int nuclearEnabled;
        private static bool installed;
        private static int blockedStarts;
        [ThreadStatic] private static int authorizedRestartDepth;

        internal static bool Installed => installed;
        internal static bool MilitaryActive => Volatile.Read(ref militaryEnabled) != 0 || LibraryMod.Mechanics.MilitaryMode;
        internal static bool NuclearActive => Volatile.Read(ref nuclearEnabled) != 0 || LibraryMod.NuclearModeActive || NuclearModeBoundary.Active;
        internal static Dictionary<string, string> StartupSensitiveEnvironment => new(startupSensitiveEnv, StringComparer.OrdinalIgnoreCase);
        internal static int BlockedStarts => Volatile.Read(ref blockedStarts);
        internal static bool InAuthorizedRestart => authorizedRestartDepth > 0;

        internal static void BeginAuthorizedRestart() => authorizedRestartDepth++;
        internal static void EndAuthorizedRestart()
        {
            if (authorizedRestartDepth > 0) authorizedRestartDepth--;
        }

        internal static void SyncPolicy(bool militaryMode, bool nuclearMode)
        {
            Volatile.Write(ref militaryEnabled, militaryMode ? 1 : 0);
            Volatile.Write(ref nuclearEnabled, (militaryMode && nuclearMode) ? 1 : 0);
        }

        internal static void Install(bool militaryMode, bool nuclearMode = false)
        {
            SyncPolicy(militaryMode, nuclearMode);
            if (installed || !militaryMode) return;
            MethodInfo allowInst = AccessTools.Method(typeof(ProcessLaunchBoundary), nameof(AllowStartInstance));
            MethodInfo allowInfo = AccessTools.Method(typeof(ProcessLaunchBoundary), nameof(AllowStartCore));
            MethodInfo allowFile = AccessTools.Method(typeof(ProcessLaunchBoundary), nameof(AllowStartFileName));

            // Guard all public static Process.Start overloads as well as instance/internal helpers:
            // System.Diagnostics.Process.dll is ReadyToRun-precompiled, so intra-module calls from
            // Process.Start(ProcessStartInfo) -> Process.Start() -> StartCore -> StartWithCreateProcess
            // would otherwise bypass guards installed only on inner helpers.
            TryGuard(AccessTools.Method(typeof(Process), nameof(Process.Start), new[] { typeof(ProcessStartInfo) }), allowInfo, 0);
            TryGuard(AccessTools.Method(typeof(Process), nameof(Process.Start), new[] { typeof(string) }), allowFile, 0);
            TryGuard(AccessTools.Method(typeof(Process), nameof(Process.Start), new[] { typeof(string), typeof(string) }), allowFile, 0);
            TryGuard(AccessTools.Method(typeof(Process), nameof(Process.Start), new[] { typeof(string), typeof(IEnumerable<string>) }), allowFile, 0);
            TryGuard(AccessTools.Method(typeof(Process), nameof(Process.Start), new[] { typeof(string), typeof(string), typeof(SecureString), typeof(string) }), allowFile, 0);
            TryGuard(AccessTools.Method(typeof(Process), nameof(Process.Start), new[] { typeof(string), typeof(string), typeof(string), typeof(SecureString), typeof(string) }), allowFile, 0);
            TryGuard(AccessTools.Method(typeof(Process), nameof(Process.Start), Type.EmptyTypes), allowInst, 0);
            TryGuard(AccessTools.Method(typeof(Process), "StartCore", new[] { typeof(ProcessStartInfo) }), allowInfo, 1);
            TryGuard(AccessTools.Method(typeof(Process), "StartWithCreateProcess", new[] { typeof(ProcessStartInfo) }), allowInfo, 1);
            TryGuard(AccessTools.Method(typeof(Process), "StartWithShellExecuteEx", new[] { typeof(ProcessStartInfo) }), allowInfo, 1);

            installed = true;
        }

        internal static void EnsureInstalled(bool militaryMode, bool nuclearMode = false)
        {
            SyncPolicy(militaryMode, nuclearMode);
            if (installed || !militaryMode) return;
            using (var scope = NativeIlGuards.JoinOrOpenInstallScope())
            {
                Install(militaryMode, nuclearMode);
                scope.Commit();
            }
        }

        private static void TryGuard(MethodInfo target, MethodInfo gate, int argIndex)
        {
            if (target != null && gate != null)
                NativeIlGuards.Guard(target, gate, argIndex);
        }

        private static bool AllowStartInstance(Process process)
            => process == null || AllowStartCore(process.StartInfo);

        private static bool AllowStartFileName(string fileName)
        {
            if (!MilitaryActive) return true;
            string target = fileName ?? string.Empty;
            if (HasInheritedDangerousEnv(out string poisonedKey, allowStartupBaseline: true))
            {
                Deny(target, "ClrEnvInjection:" + poisonedKey);
                return false;
            }
            if (InAuthorizedRestart)
            {
                if (IsSameExecutable(target, processExecutable)) return true;
                Deny(target, "RestartTargetMismatch");
                return false;
            }
            if (IsSameExecutable(target, processExecutable))
            {
                Deny(target, "UnauthorizedSelfRestart");
                return false;
            }
            if (NuclearActive)
            {
                Deny(target, "NuclearDenyProcessLaunch");
                return false;
            }
            Deny(target, "UnauthorizedExternalProcess");
            return false;
        }

        internal static Dictionary<string, string> SnapshotSensitiveEnvironment()
        {
            var snapshot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < sensitiveExactKeys.Length; i++)
            {
                string key = sensitiveExactKeys[i];
                string val = Environment.GetEnvironmentVariable(key);
                if (val != null) snapshot[key] = val;
            }
            return snapshot;
        }

        internal static bool IsZeroOrFalse(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return true;
            string t = value.Trim();
            return t == "0"
                || t.Equals("false", StringComparison.OrdinalIgnoreCase)
                || t.Equals("off", StringComparison.OrdinalIgnoreCase)
                || t.Equals("no", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsDangerousEnvPair(string key, string value)
        {
            if (string.IsNullOrEmpty(key)) return false;
            if (key.Equals("CORECLR_ENABLE_PROFILING", StringComparison.OrdinalIgnoreCase)
                || key.Equals("COR_ENABLE_PROFILING", StringComparison.OrdinalIgnoreCase)
                || key.Equals("COMPlus_EnableProfiling", StringComparison.OrdinalIgnoreCase))
            {
                return !IsZeroOrFalse(value);
            }
            if (key.Equals("CORECLR_PROFILER", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("CORECLR_PROFILER_PATH", StringComparison.OrdinalIgnoreCase)
                || key.Equals("COR_PROFILER", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("COR_PROFILER_PATH", StringComparison.OrdinalIgnoreCase)
                || key.Equals("COMPlus_Profiler", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("COMPlus_ProfilerPath", StringComparison.OrdinalIgnoreCase)
                || key.Equals("COMPlus_StartupHooks", StringComparison.OrdinalIgnoreCase)
                || key.Equals("DOTNET_STARTUP_HOOKS", StringComparison.OrdinalIgnoreCase)
                || key.Equals("DOTNET_ADDITIONAL_DEPS", StringComparison.OrdinalIgnoreCase)
                || key.Equals("LD_PRELOAD", StringComparison.OrdinalIgnoreCase))
            {
                return !string.IsNullOrWhiteSpace(value);
            }
            if (key.Equals("DOTNET_EnableDiagnostics", StringComparison.OrdinalIgnoreCase)
                || key.Equals("DOTNET_EnableDiagnostics_IPC", StringComparison.OrdinalIgnoreCase)
                || key.Equals("COMPlus_EnableDiagnostics", StringComparison.OrdinalIgnoreCase))
            {
                return !string.IsNullOrWhiteSpace(value) && IsZeroOrFalse(value);
            }
            return false;
        }

        private static bool MatchesStartupBaseline(string key, string value)
            => startupSensitiveEnv.TryGetValue(key, out string baseVal)
                && string.Equals(baseVal, value, StringComparison.Ordinal);

        internal static bool HasInheritedDangerousEnv(out string offendingKey, bool allowStartupBaseline = true)
        {
            offendingKey = null;
            for (int i = 0; i < sensitiveExactKeys.Length; i++)
            {
                string key = sensitiveExactKeys[i];
                string val = Environment.GetEnvironmentVariable(key);
                if (IsDangerousEnvPair(key, val) && (!allowStartupBaseline || !MatchesStartupBaseline(key, val)))
                {
                    offendingKey = key;
                    return true;
                }
            }
            return false;
        }

        internal static bool HasExplicitOrInheritedDangerousEnv(ProcessStartInfo info, out string offendingKey,
            bool allowStartupBaseline = true)
        {
            offendingKey = null;
            if (info == null) return HasInheritedDangerousEnv(out offendingKey, allowStartupBaseline);
            // Inspect backing field without touching info.Environment getter, which lazily allocates
            // _environmentVariables and would cause StartWithShellExecuteEx(UseShellExecute=true) to throw.
            if (explicitEnvField?.GetValue(info) is IDictionary<string, string> explicitEnv)
            {
                foreach (KeyValuePair<string, string> kv in explicitEnv)
                {
                    if (IsDangerousEnvPair(kv.Key, kv.Value)
                        && (!allowStartupBaseline || !MatchesStartupBaseline(kv.Key, kv.Value)))
                    {
                        offendingKey = kv.Key;
                        return true;
                    }
                }
                return false;
            }
            return HasInheritedDangerousEnv(out offendingKey, allowStartupBaseline);
        }

        internal static bool SanitizeRestartEnvironment(ProcessStartInfo info, Dictionary<string, string> baseline,
            out bool explicitTamper, out List<string> sanitizedKeys)
        {
            explicitTamper = false;
            sanitizedKeys = null;
            if (info == null) return false;

            // Detect direct ProcessStartInfo.Environment mutation (value differs from both startup baseline
            // and current process env), and clean any process-wide SetEnvironmentVariable poisoning.
            for (int i = 0; i < sensitiveExactKeys.Length; i++)
            {
                string key = sensitiveExactKeys[i];
                baseline.TryGetValue(key, out string baseVal);
                string procVal = Environment.GetEnvironmentVariable(key);
                bool hasInfoVal = info.Environment.TryGetValue(key, out string infoVal);

                bool infoDiffersFromBase = hasInfoVal
                    ? !string.Equals(infoVal, baseVal, StringComparison.Ordinal)
                    : baseVal != null;
                bool infoDiffersFromProc = hasInfoVal
                    ? !string.Equals(infoVal, procVal, StringComparison.Ordinal)
                    : procVal != null;

                if (infoDiffersFromBase && infoDiffersFromProc && IsDangerousEnvPair(key, infoVal))
                {
                    explicitTamper = true;
                    sanitizedKeys ??= new List<string>(4);
                    sanitizedKeys.Add(key);
                    continue;
                }

                if ((hasInfoVal && IsDangerousEnvPair(key, infoVal) && !string.Equals(infoVal, baseVal, StringComparison.Ordinal))
                    || (IsDangerousEnvPair(key, procVal) && !string.Equals(procVal, baseVal, StringComparison.Ordinal)))
                {
                    sanitizedKeys ??= new List<string>(4);
                    sanitizedKeys.Add(key);
                    if (baseVal == null)
                    {
                        info.Environment.Remove(key);
                        try { Environment.SetEnvironmentVariable(key, null); } catch { }
                    }
                    else
                    {
                        info.Environment[key] = baseVal;
                        try { Environment.SetEnvironmentVariable(key, baseVal); } catch { }
                    }
                }
            }

            // Also reject any non-baseline dangerous key present via arbitrary casing/prefix.
            var extraDanger = new List<string>();
            foreach (KeyValuePair<string, string> kv in info.Environment)
            {
                if (!IsDangerousEnvPair(kv.Key, kv.Value)) continue;
                baseline.TryGetValue(kv.Key, out string baseVal);
                if (!string.Equals(kv.Value, baseVal, StringComparison.Ordinal))
                    extraDanger.Add(kv.Key);
            }
            for (int i = 0; i < extraDanger.Count; i++)
            {
                string key = extraDanger[i];
                sanitizedKeys ??= new List<string>(4);
                sanitizedKeys.Add(key);
                if (baseline.TryGetValue(key, out string baseVal))
                    info.Environment[key] = baseVal;
                else
                    info.Environment.Remove(key);
            }

            return !explicitTamper;
        }

        private static bool AllowStartCore(ProcessStartInfo startInfo)
        {
            if (!MilitaryActive || startInfo == null) return true;

            string fileName = startInfo.FileName ?? string.Empty;
            if (HasExplicitOrInheritedDangerousEnv(startInfo, out string poisonedKey, allowStartupBaseline: true))
            {
                Deny(fileName, "ClrEnvInjection:" + poisonedKey);
                return false;
            }

            if (InAuthorizedRestart)
            {
                if (!startInfo.UseShellExecute && IsSameExecutable(fileName, processExecutable))
                    return true;
                Deny(fileName, "RestartTargetMismatch");
                return false;
            }

            if (IsSameExecutable(fileName, processExecutable))
            {
                Deny(fileName, "UnauthorizedSelfRestart");
                return false;
            }

            if (NuclearActive)
            {
                Deny(fileName, "NuclearDenyProcessLaunch");
                return false;
            }

            if (startInfo.UseShellExecute && IsSafeShellOpen(fileName))
                return true;

            Deny(fileName, "UnauthorizedExternalProcess");
            return false;
        }

        private static bool IsSafeShellOpen(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return false;
            string trimmed = target.Trim();
            if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("steam://", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            try
            {
                if (Directory.Exists(trimmed)) return true;
                if (File.Exists(trimmed))
                {
                    string ext = Path.GetExtension(trimmed);
                    return !string.IsNullOrEmpty(ext) && !dangerousExtensions.Contains(ext);
                }
            }
            catch { }
            return false;
        }

        private static bool IsSameExecutable(string candidate, string expected)
        {
            if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(expected)) return false;
            try
            {
                string fullA = Path.GetFullPath(candidate.Trim().Trim('"'));
                string fullB = Path.GetFullPath(expected.Trim().Trim('"'));
                return string.Equals(fullA, fullB, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(Path.GetFileName(candidate), Path.GetFileName(expected), StringComparison.OrdinalIgnoreCase);
            }
        }

        private static void Deny(string target, string reason)
        {
            Interlocked.Increment(ref blockedStarts);
            Assembly caller = ResolveExternalCaller();
            if (caller != null && !InfrastructureAssemblies.ContainsUnobserved(caller))
                ScannerSuppressionRegistry.RecordViolation(caller, TamperKind.NativeEntryHijack, detail: "ProcessStart:" + reason);
            try
            {
                Log.Warning("[LihuatLib.ProcessGate] Blocked unauthorized Process.Start: target="
                    + (string.IsNullOrEmpty(target) ? "<empty>" : target)
                    + " caller=" + (caller?.GetName().Name ?? "<unknown>")
                    + " reason=" + reason);
            }
            catch { }
            throw new UnauthorizedAccessException("Process launch rejected by military process boundary (" + reason + ").");
        }

        private static Assembly ResolveExternalCaller()
        {
            try
            {
                var trace = new StackTrace(2, false);
                for (int i = 0; i < trace.FrameCount; i++)
                {
                    Assembly asm = trace.GetFrame(i)?.GetMethod()?.Module?.Assembly;
                    if (asm == null) continue;
                    string name = asm.GetName().Name ?? string.Empty;
                    if (name.StartsWith("System.", StringComparison.Ordinal)
                        || name == "mscorlib"
                        || InfrastructureAssemblies.ContainsUnobserved(asm))
                        continue;
                    return asm;
                }
            }
            catch { }
            return null;
        }
    }
}
