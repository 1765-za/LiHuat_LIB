using System;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using HarmonyLib;
using LihuatLib.Core;
using Verse;

namespace LihuatLib.Mechanisms
{
    /// <summary>
    /// Closes the delayed-load / background-thread AssemblyLoadContext TOCTOU window:
    /// - Off-thread raw-byte or post-startup path loads referencing game/runtime/Unsafe/Marshal targets
    ///   are rejected BEFORE CoreCLR loads the PE image into the AppDomain.
    /// - Main-thread stream loads and post-startup path loads synchronously install Field, Hediff,
    ///   and Retirement guards before LoadFromStream / Load / LoadFrom returns to the caller.
    /// </summary>
    internal static class LateAssemblyLoadBoundary
    {
        private static readonly byte[][] sensitiveAsciiMarkers =
        {
            Encoding.ASCII.GetBytes("Assembly-CSharp"),
            Encoding.ASCII.GetBytes("lihuat_lib"),
            Encoding.ASCII.GetBytes("LihuatLib"),
            Encoding.ASCII.GetBytes("Traveler"),
            Encoding.ASCII.GetBytes("0Harmony"),
            Encoding.ASCII.GetBytes("WaylithClr"),
            Encoding.ASCII.GetBytes("MethodBodyUpdater"),
            Encoding.ASCII.GetBytes("CollectionsMarshal"),
            Encoding.ASCII.GetBytes("MemoryMarshal"),
            Encoding.ASCII.GetBytes("SetValueDirect"),
            Encoding.ASCII.GetBytes("TypedReference"),
            Encoding.ASCII.GetBytes("RtFieldInfo"),
            Encoding.ASCII.GetBytes("Pawn_HealthTracker"),
            Encoding.ASCII.GetBytes("HediffSet"),
            Encoding.ASCII.GetBytes("UnsafeAccessor"),
            Encoding.ASCII.GetBytes("FieldRef"),
            Encoding.ASCII.GetBytes("ModuleInitializerAttribute"),
            Encoding.ASCII.GetBytes("System.Runtime.CompilerServices.Unsafe"),
            Encoding.ASCII.GetBytes("System.Reflection.Emit"),
        };

        private static readonly byte[] unsafeTypeMarker = Encoding.ASCII.GetBytes("\0Unsafe\0");
        private static readonly string gameRoot = SafeDirectory(typeof(Pawn).Assembly.Location);
        private static readonly string coreRoot = SafeDirectory(typeof(object).Assembly.Location);
        private static readonly string harmonyRoot = SafeDirectory(typeof(Harmony).Assembly.Location);
        private static long blockedOffThreadLoads;
        private static long synchronousLateScans;
        private static bool installed;

        internal static long BlockedOffThreadLoads => Interlocked.Read(ref blockedOffThreadLoads);
        internal static long SynchronousLateScans => Interlocked.Read(ref synchronousLateScans);

        internal static void Install()
        {
            if (installed || !Configuration.HighMechanismPolicy.NativeProtection) return;
            Type alc = typeof(AssemblyLoadContext);

            MethodInfo internalLoad = alc.GetMethod("InternalLoad",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null,
                new[] { typeof(ReadOnlySpan<byte>), typeof(ReadOnlySpan<byte>) }, null);
            if (internalLoad != null)
            {
                PatchIntegrity.RegisterProtectedHub(internalLoad);
                NativeIlGuards.Guard(internalLoad,
                    AccessTools.DeclaredMethod(typeof(LateAssemblyLoadBoundary), nameof(BeforeLoadBytes)), 1);
                NativeIlGuards.FilterArguments(internalLoad,
                    AccessTools.DeclaredMethod(typeof(LateAssemblyLoadBoundary), nameof(AfterStreamLoad)));
            }

            MethodInfo internalLoadFromPath = alc.GetMethod("InternalLoadFromPath",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null,
                new[] { typeof(string) }, null);
            if (internalLoadFromPath != null)
            {
                PatchIntegrity.RegisterProtectedHub(internalLoadFromPath);
                NativeIlGuards.Guard(internalLoadFromPath,
                    AccessTools.DeclaredMethod(typeof(LateAssemblyLoadBoundary), nameof(BeforeLoadPath)), 1);
                NativeIlGuards.RegisterTransform(internalLoadFromPath,
                    typeof(LateAssemblyLoadBoundary).FullName + ".PathPost", NativeIlGuards.ResultOrder,
                    body => BuildPathResultWrapper(internalLoadFromPath, body));
            }

            MethodInfo loadInMemory = alc.GetMethod("LoadFromInMemoryModule",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly, null,
                new[] { typeof(IntPtr) }, null);
            if (loadInMemory != null && loadInMemory.GetMethodBody() != null)
            {
                PatchIntegrity.RegisterProtectedHub(loadInMemory);
                NativeIlGuards.Guard(loadInMemory,
                    AccessTools.DeclaredMethod(typeof(LateAssemblyLoadBoundary), nameof(BeforeLoadInMemory)));
                NativeIlGuards.FilterArguments(loadInMemory,
                    AccessTools.DeclaredMethod(typeof(LateAssemblyLoadBoundary), nameof(AfterStreamLoad)));
            }

            installed = true;
        }

        private static DynamicMethod BuildPathResultWrapper(MethodInfo original, MethodInfo continuation)
        {
            Type[] signature = IndependentIl.Parameters(original);
            DynamicMethod wrapper = IndependentIl.New(original, signature);
            ILGenerator il = wrapper.GetILGenerator();
            LocalBuilder result = il.DeclareLocal(original.ReturnType);
            for (int i = 0; i < signature.Length; i++) il.Emit(OpCodes.Ldarg, (short)i);
            il.Emit(OpCodes.Call, continuation);
            il.Emit(OpCodes.Stloc, result);
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Call, GeneratedIntegrity.Create(
                AccessTools.DeclaredMethod(typeof(LateAssemblyLoadBoundary), nameof(EnforcePathAssembly))));
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ret);
            return wrapper;
        }

        private static void BeforeLoadBytes(ReadOnlySpan<byte> peBytes)
        {
            if (!DynamicWriteCatalogue.Ready || DynamicWriteCatalogue.Building || DynamicWriteCatalogue.InOwnedEmission)
                return;
            if (LibraryCapabilities.OnPublicationThread) return;
            if (peBytes.IsEmpty) return;
            if (!PeBytesRequireSynchronousGuards(peBytes)) return;
            if (!IsExternalOffThreadLoad()) return;
            Interlocked.Increment(ref blockedOffThreadLoads);
            ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.DynamicEmissionTamper, detail: "OffThreadLoadFromStream");
            throw new UnauthorizedAccessException("Off-thread loading of an assembly referencing protected game or runtime state was rejected.");
        }

        private static void BeforeLoadPath(string assemblyPath)
        {
            if (!DynamicWriteCatalogue.Ready || DynamicWriteCatalogue.Building || DynamicWriteCatalogue.InOwnedEmission)
                return;
            if (LibraryCapabilities.OnPublicationThread) return;
            if (string.IsNullOrEmpty(assemblyPath) || IsRuntimeOrGamePath(assemblyPath)) return;
            if (!LibraryCapabilities.Frozen && !IsExternalOffThreadLoad()) return;
            try
            {
                var info = new FileInfo(assemblyPath);
                if (!info.Exists || info.Length == 0 || info.Length > 16 * 1024 * 1024) return;
                byte[] bytes = File.ReadAllBytes(assemblyPath);
                if (!PeBytesRequireSynchronousGuards(bytes)) return;
            }
            catch { return; }
            Interlocked.Increment(ref blockedOffThreadLoads);
            ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.DynamicEmissionTamper, detail: "OffThreadLoadFromPath");
            throw new UnauthorizedAccessException("Off-thread loading of an assembly referencing protected game or runtime state was rejected.");
        }

        private static void BeforeLoadInMemory()
        {
            if (!DynamicWriteCatalogue.Ready || DynamicWriteCatalogue.Building || DynamicWriteCatalogue.InOwnedEmission)
                return;
            if (LibraryCapabilities.OnPublicationThread || !LibraryCapabilities.Frozen) return;
            if (!IsExternalOffThreadLoad()) return;
            Interlocked.Increment(ref blockedOffThreadLoads);
            ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.DynamicEmissionTamper, detail: "OffThreadLoadInMemory");
            throw new UnauthorizedAccessException("Off-thread loading of an in-memory assembly module was rejected.");
        }

        private static Assembly AfterStreamLoad(Assembly loaded)
        {
            EnforceLoadedAssembly(loaded, forceFullSynchronous: true);
            return loaded;
        }

        private static void EnforcePathAssembly(Assembly loaded)
        {
            EnforceLoadedAssembly(loaded, forceFullSynchronous: LibraryCapabilities.Frozen);
        }

        private static void EnforceLoadedAssembly(Assembly loaded, bool forceFullSynchronous)
        {
            if (loaded == null || loaded.IsDynamic || !DynamicWriteCatalogue.Ready || DynamicWriteCatalogue.Building)
                return;
            if (!LifeRetirementGuard.IsExternalAssembly(loaded)) return;

            if (LibraryCapabilities.OnPublicationThread)
            {
                if (forceFullSynchronous)
                {
                    Interlocked.Increment(ref synchronousLateScans);
                    LifeRetirementGuard.ScanAssemblySynchronously(loaded, includeHediffAndRetirement: true);
                    PreArmingDelegateAudit.AuditAssembly(loaded);
                }
                else
                {
                    LifeRetirementGuard.DrainLoadedAssemblies();
                }
                return;
            }

            // Defense-in-depth post-load check if an obfuscated assembly passed the raw PE pre-scan on a background thread.
            if (LifeRetirementGuard.AssemblyNeedsGuardsReadOnly(loaded))
            {
                LifeRetirementGuard.MarkPendingOffThreadAssembly(loaded);
                Interlocked.Increment(ref blockedOffThreadLoads);
                ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.DynamicEmissionTamper, detail: "OffThreadPostLoadGuard");
                throw new UnauthorizedAccessException("Off-thread loaded assembly requires synchronous main-thread security guards.");
            }
        }

        private static bool IsExternalOffThreadLoad()
        {
            Assembly caller = ScannerSuppressionRegistry.FindExternalCaller(out _);
            if (caller != null) return true;
            return LibraryCapabilities.Frozen;
        }

        internal static bool PeBytesRequireSynchronousGuards(ReadOnlySpan<byte> peBytes)
        {
            if (peBytes.Length < 64) return false;
            if (peBytes.IndexOf(unsafeTypeMarker) >= 0) return true;
            for (int i = 0; i < sensitiveAsciiMarkers.Length; i++)
                if (peBytes.IndexOf(sensitiveAsciiMarkers[i]) >= 0) return true;
            return false;
        }

        private static string SafeDirectory(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try { return Path.GetDirectoryName(Path.GetFullPath(path)); }
            catch { return null; }
        }

        private static bool IsRuntimeOrGamePath(string assemblyPath)
        {
            try
            {
                string full = Path.GetFullPath(assemblyPath);
                if (!string.IsNullOrEmpty(gameRoot) && full.StartsWith(gameRoot, StringComparison.OrdinalIgnoreCase)
                    && !full.Contains(Path.DirectorySeparatorChar + "Mods" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!string.IsNullOrEmpty(coreRoot) && full.StartsWith(coreRoot, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!string.IsNullOrEmpty(harmonyRoot) && full.StartsWith(harmonyRoot, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
            return false;
        }
    }
}
