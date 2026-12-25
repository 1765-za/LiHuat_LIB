using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using LihuatLib.Configuration;
using LihuatLib.Core;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Loading
{
    internal static class ModLoadingBootstrap
    {
        private static readonly object sync = new();
        private static readonly FieldInfo longEventThreadField =
            typeof(LongEventHandler).GetField("eventThread", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly MethodInfo loadAllActiveModsMethod =
            typeof(LoadedModManager).GetMethod(nameof(LoadedModManager.LoadAllActiveMods), BindingFlags.Public | BindingFlags.Static);
        private static bool initialized;
        private static bool policyPrepared;
        private static int stage2Attempted;
        private static int stage2Armed;
        internal static bool Initialized => initialized;
        internal static bool Stage2Armed => Volatile.Read(ref stage2Armed) != 0;
        internal static string EarlyStage { get; private set; } = "None";
        internal static int PreProtectedConsumers { get; private set; }
        internal static string EarlyFailure { get; private set; }
        internal static string RecoveredEarlyFailure { get; private set; }
        internal static bool EarlyRecovered { get; private set; }
        internal static double Stage3Ms { get; private set; }
        internal static double Stage3CommitMs { get; private set; }

        internal static void RecordEarlyFailure(string context, Exception error)
        {
            if (error == null) return;
            string detail = context + " (" + error.GetType().Name + ": " + error.Message + ")";
            lock (sync)
            {
                EarlyFailure = string.IsNullOrEmpty(EarlyFailure) ? detail : EarlyFailure + "; " + detail;
                EarlyRecovered = false;
            }
        }

        /// <summary>
        /// Arms the CoreCLR / Harmony / MonoMod / consumer-assembly native shield during Stage 2
        /// as soon as RimWorld's loading thread fires its first post-capture AssemblyLoad event.
        /// Never throws out to AppDomain.AssemblyLoad.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void TryArmStage2CoreShield(MechanismSettings settings, ModContentPack[] packs)
        {
            if (settings == null || !settings.MilitaryMode || packs == null) return;
            if (Volatile.Read(ref stage2Armed) != 0 || Volatile.Read(ref stage2Attempted) != 0) return;
            if (!VerifyLoadingThread("Stage2-AssemblyLoad", quiet: true)) return;
            Assembly harmony = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "HarmonyMod");
            if (harmony == null) return;
            if (Interlocked.CompareExchange(ref stage2Attempted, 1, 0) != 0) return;
            try
            {
                lock (sync)
                {
                    if (Volatile.Read(ref stage2Armed) != 0 || initialized) return;
                    LoadingDiagnostics.Open(packs, true);
                    RuntimeHelpers.RunModuleConstructor(harmony.ManifestModule.ModuleHandle);
                    if (!policyPrepared)
                    {
                        HighMechanismPolicy.Prepare(settings.DisabledHighMechanisms);
                        policyPrepared = true;
                    }
                    LibraryCapabilities.Enable(LibraryCapability.IlDispatch | LibraryCapability.RuntimeIl);
                    ConsumerAssemblyRegistration.Initialize(packs);
                    PreProtectedConsumers = ConsumerAssemblies.Snapshot().Length;
                    bool earlyNuclear = settings.MilitaryMode && settings.NuclearMode
                        && packs.Length > 0 && packs.Length <= LibraryMod.NuclearModeMaxModCount;
                    NativeEntryBackend.Initialize();
                    StartupHubReclaim.ReclaimCriticalHubs();
                    RuntimeProtectionBootstrap.Install(settings.MilitaryMode, earlyNuclear);
                    StartupHubReclaim.PinProtectedHubs();
                    NativeLoadGate.ApplyStartupPolicy(packs, settings);
                    NativeProcessGate.ApplyStartupPolicy(settings, earlyNuclear);
                    NuclearModeBoundary.InitializeAndSweep(packs, settings);
                    Volatile.Write(ref stage2Armed, 1);
                    if (EarlyStage == "None") EarlyStage = "Stage2-AssemblyLoad";
                }
            }
            catch (Exception error)
            {
                RecordEarlyFailure("Stage2-AssemblyLoad", error);
                try { Log.Error("[LihuatLib.Loading] Stage 2 core shield failed (isolated, Stage 3 will continue): " + error); }
                catch { }
            }
        }

        internal static void OnBeforeAssembliesHooks(IReadOnlyList<Assembly> loadedAssemblies)
        {
            if (Stage2Armed || initialized) return;
            if (!VerifyLoadingThread("Stage3A-BeforeFieldInjection", quiet: true)) return;
            try
            {
                MechanismSettings settings = ModLoadingSettings.Read();
                ModContentPack[] packs = LoadedModManager.RunningModsListForReading?.ToArray();
                TryArmStage2CoreShield(settings, packs);
            }
            catch (Exception error)
            {
                RecordEarlyFailure("Stage3A-BeforeFieldInjection", error);
                try { Log.Error("[LihuatLib.Loading] Stage 3A core shield failed (isolated, Stage 3B will continue): " + error); }
                catch { }
            }
        }

        internal static void OnAfterAssembliesLoaded(IReadOnlyList<Assembly> loadedAssemblies)
        {
            Initialize("Stage3-AfterFieldInjection", loadedAssemblies);
        }

        internal static void OnFreePatchEntry()
        {
            // When the after-host ModLoadingHooks bracket is active, defer gameplay/Def boundary
            // installation until PrepatcherCompat (field injection + free-patch field additions) completes.
            if (ModLoadingHookBridge.Registered && ModLoadingHookBridge.AfterHostActive())
            {
                OnBeforeAssembliesHooks(null);
                return;
            }
            Initialize("Stage3-FreePatch", null);
        }

        internal static void Initialize()
        {
            Initialize("Stage3-FreePatch", null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Initialize(string triggerStage, IReadOnlyList<Assembly> loadedAssemblies)
        {
            if (!VerifyLoadingThread(triggerStage, quiet: false)) return;
            try
            {
                lock (sync)
                {
                    if (initialized) return;
                    ModLoadingCapture capture = AcquireCapture(loadedAssemblies);
                    if (capture == null) return;
                    var session = new ModRegistrationSession(capture, loadedAssemblies);
                    session.Restore();
                    LoadingDiagnostics.Open(session.Packs, true);
                    Assembly harmony = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "HarmonyMod");
                    if (harmony != null) RuntimeHelpers.RunModuleConstructor(harmony.ManifestModule.ModuleHandle);
                    if (!policyPrepared)
                    {
                        HighMechanismPolicy.Prepare(capture.Settings.DisabledHighMechanisms);
                        policyPrepared = true;
                    }
                    LibraryCapabilities.Enable(LibraryCapability.IlDispatch | LibraryCapability.RuntimeIl);
                    ConsumerAssemblyRegistration.Initialize(session.Packs);
                    PreProtectedConsumers = ConsumerAssemblies.Snapshot().Length;
                    int stage3PackCount = session.Packs.Count();
                    bool stage3Nuclear = capture.Settings.MilitaryMode && capture.Settings.NuclearMode
                        && stage3PackCount > 0 && stage3PackCount <= LibraryMod.NuclearModeMaxModCount;
                    NativeEntryBackend.Initialize();
                    StartupHubReclaim.ReclaimCriticalHubs();
                    RuntimeProtectionBootstrap.Install(capture.Settings.MilitaryMode, stage3Nuclear);
                    StartupHubReclaim.PinProtectedHubs();
                    NativeLoadGate.ApplyStartupPolicy(session.Packs, capture.Settings);
                    NativeProcessGate.ApplyStartupPolicy(capture.Settings, stage3Nuclear);
                    NuclearModeBoundary.InitializeAndSweep(session.Packs, capture.Settings);
                    var stage3Watch = Stopwatch.StartNew();
                    using (var scope = NativeIlGuards.InstallScope())
                    {
                        ModConstructionBoundary.Install(session);
                        ModConfigurationBoundary.Install();
                        DefinitionLoadBoundary.Install(session);
                        var commitWatch = Stopwatch.StartNew();
                        scope.Commit();
                        Stage3CommitMs = commitWatch.Elapsed.TotalMilliseconds;
                    }
                    Stage3Ms = stage3Watch.Elapsed.TotalMilliseconds;
                    CompleteEarlyStageLocked(triggerStage);
                }
            }
            catch (Exception error)
            {
                RecordEarlyFailure(string.IsNullOrEmpty(triggerStage) ? "Stage3" : triggerStage, error);
                try { Log.Error("[LihuatLib.Loading] Early bootstrap failed (isolated so mod loading continues): " + error); }
                catch { }
            }
        }

        private static void CompleteEarlyStageLocked(string triggerStage)
        {
            string stage = string.IsNullOrEmpty(triggerStage) ? "Stage3" : triggerStage;
            EarlyStage = Volatile.Read(ref stage2Armed) != 0 ? "Stage2-AssemblyLoad+" + stage : stage;
            if (!string.IsNullOrEmpty(EarlyFailure))
            {
                RecoveredEarlyFailure = string.IsNullOrEmpty(RecoveredEarlyFailure)
                    ? EarlyFailure
                    : RecoveredEarlyFailure + "; " + EarlyFailure;
                EarlyFailure = null;
                EarlyRecovered = true;
            }
            initialized = true;
        }

        private static bool VerifyLoadingThread(string triggerStage, bool quiet)
        {
            Thread current = Thread.CurrentThread;
            if (LibraryCapabilities.Frozen)
            {
                if (!quiet) Log.Warning("[LihuatLib.Loading] Ignored early bootstrap after startup freeze: stage=" + triggerStage);
                return false;
            }
            if (current.IsThreadPoolThread)
            {
                if (!quiet) Log.Warning("[LihuatLib.Loading] Ignored early bootstrap on thread-pool thread " + current.ManagedThreadId
                    + ": stage=" + triggerStage);
                return false;
            }
            int boundThread = LibraryCapabilities.PublicationThreadId;
            if (boundThread != 0 && boundThread != current.ManagedThreadId)
            {
                if (!quiet) Log.Warning("[LihuatLib.Loading] Ignored early bootstrap on non-publication thread " + current.ManagedThreadId
                    + " (expected " + boundThread + "): stage=" + triggerStage);
                return false;
            }
            Thread eventThread = longEventThreadField?.GetValue(null) as Thread;
            bool onLoadingThread = eventThread != null
                ? ReferenceEquals(current, eventThread)
                : UnityData.IsInMainThread;
            if (!onLoadingThread)
            {
                if (!quiet) Log.Warning("[LihuatLib.Loading] Ignored early bootstrap outside RimWorld loading thread: stage=" + triggerStage
                    + " thread=" + current.ManagedThreadId
                    + " main=" + UnityData.IsInMainThread
                    + " eventThread=" + (eventThread?.ManagedThreadId.ToString() ?? "null"));
                return false;
            }
            if (!IsInModLoadingPipeline())
            {
                if (!quiet) Log.Warning("[LihuatLib.Loading] Ignored early bootstrap invoked outside LoadedModManager.LoadAllActiveMods: stage="
                    + triggerStage + " thread=" + current.ManagedThreadId);
                return false;
            }
            return true;
        }

        private static bool IsInModLoadingPipeline()
        {
            if (loadAllActiveModsMethod == null) return true;
            StackFrame[] frames = new StackTrace(2, false).GetFrames();
            if (frames == null) return false;
            for (int i = 0; i < frames.Length; i++)
            {
                MethodBase method = frames[i].GetMethod();
                if (method == loadAllActiveModsMethod) return true;
                if (method?.DeclaringType == typeof(LoadedModManager) && method.Name == nameof(LoadedModManager.LoadAllActiveMods))
                    return true;
            }
            return false;
        }

        private static ModLoadingCapture AcquireCapture(IReadOnlyList<Assembly> loadedAssemblies)
        {
            try
            {
                if (LihuatLoading.Bootstrap.Take() is ModLoadingCapture captured) return captured;
            }
            catch (Exception error)
            {
                Log.Warning("[LihuatLib.Loading] Native early capture unavailable, falling back to synchronous Stage 3 capture: "
                    + error.GetType().Name + ": " + error.Message);
            }
            try
            {
                MechanismSettings settings = ModLoadingSettings.Read();
                return ModLoadingCapture.CreateImmediate(settings, loadedAssemblies);
            }
            catch (Exception error)
            {
                Log.Warning("[LihuatLib.Loading] Synchronous Stage 3 capture failed: " + error.GetType().Name + ": " + error.Message);
                return null;
            }
        }
    }
}
