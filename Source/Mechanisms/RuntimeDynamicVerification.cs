using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal readonly struct RuntimeDynamicVerificationReport
    {
        internal readonly int PeVerifiedAssemblies;
        internal readonly int DynamicAssemblies;
        internal readonly int MemoryLoadedAssemblies;
        internal readonly int MvidMismatchAssemblies;
        internal readonly int HarmonyPatchedObserved;
        internal readonly int MutatedMethods;
        internal readonly int DynamicCandidateTypes;
        internal readonly int DynamicCandidateMethods;
        internal readonly bool DynamicMethodHostObserved;
        internal readonly bool DynamicWriteBoundaryArmed;
        internal readonly string[] DynamicAssemblyNames;
        internal readonly string[] MemoryAssemblyNames;
        internal readonly string[] MvidMismatchNames;

        internal RuntimeDynamicVerificationReport(
            int peVerifiedAssemblies,
            int dynamicAssemblies,
            int memoryLoadedAssemblies,
            int mvidMismatchAssemblies,
            int harmonyPatchedObserved,
            int mutatedMethods,
            int dynamicCandidateTypes,
            int dynamicCandidateMethods,
            bool dynamicMethodHostObserved,
            bool dynamicWriteBoundaryArmed,
            string[] dynamicAssemblyNames,
            string[] memoryAssemblyNames,
            string[] mvidMismatchNames)
        {
            PeVerifiedAssemblies = peVerifiedAssemblies;
            DynamicAssemblies = dynamicAssemblies;
            MemoryLoadedAssemblies = memoryLoadedAssemblies;
            MvidMismatchAssemblies = mvidMismatchAssemblies;
            HarmonyPatchedObserved = harmonyPatchedObserved;
            MutatedMethods = mutatedMethods;
            DynamicCandidateTypes = dynamicCandidateTypes;
            DynamicCandidateMethods = dynamicCandidateMethods;
            DynamicMethodHostObserved = dynamicMethodHostObserved;
            DynamicWriteBoundaryArmed = dynamicWriteBoundaryArmed;
            DynamicAssemblyNames = dynamicAssemblyNames;
            MemoryAssemblyNames = memoryAssemblyNames;
            MvidMismatchNames = mvidMismatchNames;
        }
    }

    internal static class RuntimeDynamicVerification
    {
        private static readonly ConcurrentDictionary<Assembly, byte> peVerified = new();
        private static readonly ConcurrentDictionary<Assembly, byte> dynamicAssemblies = new();
        private static readonly ConcurrentDictionary<Assembly, byte> memoryAssemblies = new();
        private static readonly ConcurrentDictionary<Assembly, (Guid PeMvid, Guid LoadedMvid)> mvidMismatches = new();
        private static readonly ConcurrentDictionary<Assembly, byte> bypassPe = new();
        private static readonly ConcurrentDictionary<MethodInfo, byte> mutatedMethods = new();
        private static readonly ConcurrentDictionary<(Module Module, int Token), byte> mutatedTokens = new();
        private static readonly ConcurrentDictionary<MethodInfo, byte> harmonyPatched = new();
        private static readonly ConcurrentDictionary<Assembly, long> assemblyRevisions = new();
        internal static event Action<Assembly> AssemblyInvalidated;
        private static volatile bool watcherInstalled;
        private static volatile bool dynamicMethodHostObserved;
        private static int dynamicCandidateTypes;
        private static int dynamicCandidateMethods;
        private static double verifyMilliseconds;

        internal static void InstallAssemblyWatcher()
        {
            if (watcherInstalled) return;
            watcherInstalled = true;
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                ObserveAssembly(assembly);
        }

        private static void OnAssemblyLoaded(object sender, AssemblyLoadEventArgs args)
        {
            Assembly loaded = args?.LoadedAssembly;
            if (loaded != null) ObserveAssembly(loaded);
        }

        internal static void ObserveAssembly(Assembly assembly)
        {
            if (assembly == null) return;
            if (assembly.IsDynamic)
            {
                string name = assembly.GetName().Name ?? string.Empty;
                if (IsOwnedDynamicAssembly(name)) return;
                if (IsAnonymousDynamicMethodHost(name))
                {
                    dynamicMethodHostObserved = true;
                    return;
                }
                dynamicAssemblies.TryAdd(assembly, 0);
                bypassPe.TryAdd(assembly, 0);
                return;
            }
            if (InfrastructureAssemblies.ContainsUnobserved(assembly) || LifePlatformAssemblies.Contains(assembly)) return;
            string location = assembly.Location;
            if (string.IsNullOrEmpty(location) || !File.Exists(location))
            {
                memoryAssemblies.TryAdd(assembly, 0);
                bypassPe.TryAdd(assembly, 0);
            }
        }

        internal static bool CanUsePePrescan(Assembly assembly, out string location)
        {
            location = null;
            if (assembly == null) return false;
            ObserveAssembly(assembly);
            if (bypassPe.ContainsKey(assembly) || assembly.IsDynamic) return false;
            string path = assembly.Location;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                memoryAssemblies.TryAdd(assembly, 0);
                bypassPe.TryAdd(assembly, 0);
                return false;
            }
            location = path;
            return true;
        }

        internal static bool RequiresFullRuntimeScan(Assembly assembly) => assembly == null || assembly.IsDynamic || bypassPe.ContainsKey(assembly);
        internal static void RecordPeVerified(Assembly assembly) { if (assembly != null) peVerified.TryAdd(assembly, 0); }

        internal static void RecordMvidMismatch(Assembly assembly, Guid peMvid, Guid loadedMvid)
        {
            if (assembly == null) return;
            mvidMismatches[assembly] = (peMvid, loadedMvid);
            bypassPe.TryAdd(assembly, 0);
            peVerified.TryRemove(assembly, out _);
            NotifyAssemblyInvalidated(assembly);
        }

        internal static void RecordRuntimeBodyMutation(MethodBase method)
        {
            if (method is MethodInfo info)
            {
                MethodInfo decl = MethodIdentity.Declaration(info);
                if (decl == null) return;
                mutatedTokens.TryAdd((decl.Module, decl.MetadataToken), 0);
                mutatedMethods.TryAdd(decl, 0);
                NotifyAssemblyInvalidated(decl.Module.Assembly);
            }
        }

        private static void MarkMethodMutated(MethodInfo decl)
        {
            if (decl == null) return;
            mutatedTokens.TryAdd((decl.Module, decl.MetadataToken), 0);
            if (mutatedMethods.TryAdd(decl, 0))
                NotifyAssemblyInvalidated(decl.Module.Assembly);
        }

        internal static long AssemblyRevision(Assembly assembly)
            => assembly != null && assemblyRevisions.TryGetValue(assembly, out long revision) ? revision : 0;

        private static void NotifyAssemblyInvalidated(Assembly assembly)
        {
            if (assembly == null) return;
            long revision = assemblyRevisions.AddOrUpdate(assembly, 1L, (_, current) => current + 1L);
            try { LifeAnalysisCoordinator.Shared?.CallGraph.Invalidate(assembly, revision); } catch { }
            try { AssemblyInvalidated?.Invoke(assembly); } catch { }
        }

        internal static bool IsMethodMutated(MethodInfo method)
        {
            if (method == null) return false;
            MethodInfo decl = MethodIdentity.Declaration(method);
            return mutatedMethods.ContainsKey(decl);
        }

        internal static bool IsMethodMutated(Module module, int metadataToken)
            => module != null && mutatedTokens.ContainsKey((module, metadataToken));

        internal static bool VerifyMethodAgainstPe(MethodInfo method, in PeMethodRecord peRecord)
        {
            if (method == null) return false;
            MethodInfo decl = MethodIdentity.Declaration(method);
            if (mutatedMethods.ContainsKey(decl)) return false;
            if (!harmonyPatched.ContainsKey(decl)) return true;
            byte[] live = ReadLiveIl(decl);
            if (live == null)
            {
                MarkMethodMutated(decl);
                return false;
            }
            if ((uint)live.Length != peRecord.IlSize || Fnv1a64(live) != peRecord.IlHash64)
            {
                MarkMethodMutated(decl);
                return false;
            }
            return true;
        }

        internal static RuntimeDynamicVerificationReport VerifyAtStartup(IEnumerable<Assembly> modAssemblies = null)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            InstallAssemblyWatcher();
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                ObserveAssembly(assembly);
            if (modAssemblies != null)
            {
                foreach (Assembly assembly in modAssemblies)
                    ObserveAssembly(assembly);
            }

            // Audit Harmony-patched methods and compare their live IL against Native PE fingerprints.
            try
            {
                foreach (MethodBase patched in Harmony.GetAllPatchedMethods())
                {
                    if (patched is not MethodInfo info) continue;
                    MethodInfo decl = MethodIdentity.Declaration(info);
                    harmonyPatched.TryAdd(decl, 0);
                    if (NativePePrescan.TryGetVerifiedModuleCached(decl.Module.Assembly, out NativePeModule pe)
                        && pe.TryGetMethod(decl.MetadataToken, out PeMethodRecord rec))
                    {
                        byte[] live = ReadLiveIl(decl);
                        if (live == null || (uint)live.Length != rec.IlSize || Fnv1a64(live) != rec.IlHash64)
                            MarkMethodMutated(decl);
                    }
                }
            }
            catch { }

            // Audit external dynamic assemblies for custom types and retirement candidates.
            int dynTypes = 0, dynMethods = 0;
            const BindingFlags Declared = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (Assembly dynamicAsm in dynamicAssemblies.Keys)
            {
                Type[] types;
                try { types = dynamicAsm.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                catch { continue; }
                foreach (Type type in types)
                {
                    if (type == null || type.ContainsGenericParameters || type.IsValueType) continue;
                    bool interestingType = !type.IsAbstract && (typeof(ThingComp).IsAssignableFrom(type)
                        || typeof(Hediff).IsAssignableFrom(type) || typeof(HediffComp).IsAssignableFrom(type)
                        || typeof(GameComponent).IsAssignableFrom(type) || typeof(MapComponent).IsAssignableFrom(type));
                    if (interestingType) dynTypes++;
                    MethodInfo[] methods;
                    try { methods = type.GetMethods(Declared); }
                    catch { continue; }
                    foreach (MethodInfo method in methods)
                    {
                        try
                        {
                            if (LifeRetirementRecipient.Candidate(method)) dynMethods++;
                        }
                        catch { }
                    }
                }
            }
            Interlocked.Exchange(ref dynamicCandidateTypes, dynTypes);
            Interlocked.Exchange(ref dynamicCandidateMethods, dynMethods);
            Volatile.Write(ref verifyMilliseconds, watch.Elapsed.TotalMilliseconds);
            return Snapshot();
        }

        internal static RuntimeDynamicVerificationReport Snapshot()
        {
            return new RuntimeDynamicVerificationReport(
                peVerified.Count,
                dynamicAssemblies.Count,
                memoryAssemblies.Count,
                mvidMismatches.Count,
                harmonyPatched.Count,
                mutatedMethods.Count,
                Volatile.Read(ref dynamicCandidateTypes),
                Volatile.Read(ref dynamicCandidateMethods),
                dynamicMethodHostObserved,
                DynamicWriteCatalogue.Ready,
                dynamicAssemblies.Keys.Select(a => a.GetName().Name ?? a.FullName).OrderBy(n => n, StringComparer.Ordinal).ToArray(),
                memoryAssemblies.Keys.Select(a => a.GetName().Name ?? a.FullName).OrderBy(n => n, StringComparer.Ordinal).ToArray(),
                mvidMismatches.Keys.Select(a => a.GetName().Name ?? a.FullName).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        }

        internal static string FormatSummary()
        {
            RuntimeDynamicVerificationReport report = Snapshot();
            NativePePrescan.TryGetStats(out PePrescanStats stats);
            return "peEnqueued=" + stats.Enqueued
                + " peReady=" + stats.Ready
                + " peFailed=" + stats.Failed
                + " peMethods=" + stats.MethodsScanned
                + " peEdges=" + stats.EdgesExtracted
                + " peElapsedMs=" + (stats.ElapsedMicroseconds / 1000.0).ToString("F1")
                + " graphPeHits=" + NativePePrescan.GraphHits
                + " graphFallbacks=" + NativePePrescan.GraphFallbacks
                + " hashHits=" + NativePePrescan.HashHits
                + " bodyReads=" + NativePePrescan.BodyReads
                + " prunedNoEffect=" + NativePePrescan.PrunedNoEffect
                + " dynamicAsm=" + report.DynamicAssemblies
                + " memoryAsm=" + report.MemoryLoadedAssemblies
                + " mvidMismatch=" + report.MvidMismatchAssemblies
                + " harmonyPatched=" + report.HarmonyPatchedObserved
                + " mutatedMethods=" + report.MutatedMethods
                + " dynamicCandidateTypes=" + report.DynamicCandidateTypes
                + " dynamicCandidateMethods=" + report.DynamicCandidateMethods
                + " verifyMs=" + Volatile.Read(ref verifyMilliseconds).ToString("F1")
                + " dynamicMethodHost=" + report.DynamicMethodHostObserved
                + " dynamicWriteGuard=" + report.DynamicWriteBoundaryArmed;
        }

        internal static ulong Fnv1a64(byte[] body)
        {
            if (body == null) return 0;
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < body.Length; i++)
                hash = unchecked((hash ^ body[i]) * 1099511628211UL);
            return hash;
        }

        internal static void ResetForTesting()
        {
            peVerified.Clear();
            dynamicAssemblies.Clear();
            memoryAssemblies.Clear();
            mvidMismatches.Clear();
            bypassPe.Clear();
            mutatedMethods.Clear();
            mutatedTokens.Clear();
            harmonyPatched.Clear();
            assemblyRevisions.Clear();
            dynamicMethodHostObserved = false;
            Interlocked.Exchange(ref dynamicCandidateTypes, 0);
            Interlocked.Exchange(ref dynamicCandidateMethods, 0);
        }

        private static byte[] ReadLiveIl(MethodInfo method)
        {
            using var internalRead = ScannerSuppressionRegistry.EnterInternalRead();
            try
            {
                byte[] captured = NativeRuntime.CapturedSourceBody(method)?.GetILAsByteArray();
                if (captured is { Length: > 0 }) return captured;
            }
            catch { }
            try
            {
                byte[] current = RuntimeMethodBodies.ReadCurrent(method);
                if (current is { Length: > 0 }) return current;
            }
            catch { }
            try
            {
                return NativeRuntime.SourceBody(method)?.GetILAsByteArray()
                    ?? method.GetMethodBody()?.GetILAsByteArray();
            }
            catch { return null; }
        }

        private static bool IsOwnedDynamicAssembly(string name) =>
            name.Equals("LihuatPublications", StringComparison.Ordinal)
            || name.StartsWith("HarmonySharedState", StringComparison.Ordinal);

        private static bool IsAnonymousDynamicMethodHost(string name) =>
            name.Equals("Anonymously Hosted DynamicMethods Assembly", StringComparison.Ordinal);
    }
}
