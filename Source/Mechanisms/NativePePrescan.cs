using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal enum PePrescanStatus : uint
    {
        Pending = 0,
        Ready = 1,
        NotFound = 2,
        NotManaged = 3,
        Malformed = 4,
        FileError = 5,
        TooLarge = 6,
    }

    [Flags]
    internal enum PeMethodFlags : uint
    {
        None = 0,
        HasCall = 1u << 0,
        HasIndirectCall = 1u << 1,
        HasDelegateLoad = 1u << 2,
        HasStore = 1u << 3,
        HasFieldAddress = 1u << 4,
        HasNewObj = 1u << 5,
        HasLdToken = 1u << 6,
        InvalidIl = 1u << 7,
        HasTypeOp = 1u << 8,
        EdgesTruncated = 1u << 9,
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PePrescanStats
    {
        internal uint Enqueued;
        internal uint Completed;
        internal uint Ready;
        internal uint Failed;
        internal uint ActiveWorkers;
        internal uint Reserved;
        internal ulong MethodsScanned;
        internal ulong EdgesExtracted;
        internal ulong IlBytesScanned;
        internal ulong ElapsedMicroseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct PeModuleSummary
    {
        internal uint ModuleId;
        internal uint Status;
        internal uint Limited;
        internal uint MethodCount;
        internal uint EdgeCount;
        internal uint IndirectCalls;
        internal ulong FileSize;
        internal long LastWriteUtcTicks;
        internal ulong TotalIlBytes;
        internal ulong ScanMicroseconds;
        internal fixed byte Mvid[16];
        internal fixed byte Sha256[32];

        internal Guid GetMvid()
        {
            var bytes = new byte[16];
            for (int i = 0; i < 16; i++) bytes[i] = Mvid[i];
            return new Guid(bytes);
        }

        internal string GetSha256Hex()
        {
            var chars = new char[64];
            const string Hex = "0123456789ABCDEF";
            for (int i = 0; i < 32; i++)
            {
                byte b = Sha256[i];
                chars[i * 2] = Hex[b >> 4];
                chars[i * 2 + 1] = Hex[b & 0x0F];
            }
            return new string(chars);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PeMethodRecord
    {
        internal uint Token;
        internal uint IlOffset;
        internal uint IlSize;
        internal uint EdgeStart;
        internal uint EdgeCount;
        internal uint IndirectCalls;
        internal uint Flags;
        internal uint Reserved;
        internal ulong IlHash64;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PeCallEdgeRecord
    {
        internal uint TargetToken;
        internal byte CallKind;
        internal byte Reserved0;
        internal ushort Reserved1;
    }

    internal sealed class NativePeModule
    {
        internal readonly uint ModuleId;
        internal readonly string Path;
        internal readonly Guid Mvid;
        internal readonly string Sha256Hex;
        internal readonly ulong FileSize;
        internal readonly long LastWriteUtcTicks;
        internal readonly bool Limited;
        internal readonly uint IndirectCalls;
        internal readonly ulong ScanMicroseconds;
        internal readonly PeMethodRecord[] Methods;
        internal readonly PeCallEdgeRecord[] Edges;
        private readonly Dictionary<uint, int> tokenToIndex;

        internal NativePeModule(string path, in PeModuleSummary summary, PeMethodRecord[] methods, PeCallEdgeRecord[] edges)
        {
            ModuleId = summary.ModuleId;
            Path = path;
            Mvid = summary.GetMvid();
            Sha256Hex = summary.GetSha256Hex();
            FileSize = summary.FileSize;
            LastWriteUtcTicks = summary.LastWriteUtcTicks;
            Limited = summary.Limited != 0;
            IndirectCalls = summary.IndirectCalls;
            ScanMicroseconds = summary.ScanMicroseconds;
            Methods = methods;
            Edges = edges;
            tokenToIndex = new Dictionary<uint, int>(methods.Length);
            for (int i = 0; i < methods.Length; i++) tokenToIndex[methods[i].Token] = i;
        }

        internal bool TryGetMethod(int metadataToken, out PeMethodRecord record)
        {
            if (tokenToIndex.TryGetValue(unchecked((uint)metadataToken), out int index))
            {
                record = Methods[index];
                return true;
            }
            record = default;
            return false;
        }

        internal bool IsProvablyNoEffect(MethodInfo method)
        {
            if (Limited || method == null || RuntimeDynamicVerification.IsMethodMutated(method)) return false;
            return TryGetMethod(method.MetadataToken, out PeMethodRecord rec) && rec.Flags == 0;
        }
    }

    internal static unsafe class NativePePrescan
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int StartCall(ulong authority, uint workerCount);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate uint EnqueueCall(ulong authority, string path);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ControlCall(ulong authority);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int StatsCall(PePrescanStats* outStats, uint size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int GetModuleCall(string path, PeModuleSummary* outSummary, uint size, uint waitMs);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int ScanNowCall(ulong authority, string path, PeModuleSummary* outSummary, uint size, uint waitMs);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReadMethodsCall(uint moduleId, PeMethodRecord* outMethods, uint capacity, uint* outCount);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReadEdgesCall(uint moduleId, PeCallEdgeRecord* outEdges, uint capacity, uint* outCount);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReadIlBodyCall(uint moduleId, uint methodToken, byte* outBuffer, uint capacity, uint* outLength);

        private static readonly object initLock = new();
        private static readonly ConcurrentDictionary<Assembly, NativePeModule> verifiedModules = new();
        private static readonly ConcurrentDictionary<Module, string> verifiedHashes = new();
        private static volatile bool bound;
        private static volatile bool bindFailed;
        private static volatile bool enabled;
        private static volatile bool released;
        private static StartCall startCall;
        private static EnqueueCall enqueueCall;
        private static ControlCall stopCall;
        private static ControlCall releaseCall;
        private static StatsCall statsCall;
        private static GetModuleCall getModuleCall;
        private static ScanNowCall scanNowCall;
        private static ReadMethodsCall readMethodsCall;
        private static ReadEdgesCall readEdgesCall;
        private static ReadIlBodyCall readIlBodyCall;

        private static int graphHits;
        private static int graphFallbacks;
        private static int hashHits;
        private static int bodyReads;
        private static int prunedNoEffect;

        internal static bool Enabled
        {
            get => enabled;
            set => enabled = value;
        }

        internal static bool Available => enabled && !released && EnsureBound();
        internal static int GraphHits => Volatile.Read(ref graphHits);
        internal static int GraphFallbacks => Volatile.Read(ref graphFallbacks);
        internal static int HashHits => Volatile.Read(ref hashHits);
        internal static int BodyReads => Volatile.Read(ref bodyReads);
        internal static int PrunedNoEffect => Volatile.Read(ref prunedNoEffect);
        internal static void RecordPrunedNoEffect() => Interlocked.Increment(ref prunedNoEffect);

        private static bool EnsureBound()
        {
            if (bound) return true;
            if (bindFailed) return false;
            lock (initLock)
            {
                if (bound) return true;
                if (bindFailed) return false;
                try
                {
                    if (NativeModule.Handle == IntPtr.Zero) NativeModule.Preload();
                    if (NativeModule.Handle == IntPtr.Zero)
                    {
                        bindFailed = true;
                        return false;
                    }
                    if (NativeModule.Authority == 0)
                    {
                        // Pre-seal Claim may have been squatted; authority will be recovered when
                        // EnsureAuthority()/VerifyAndSealAuthority() runs. Only latch bindFailed permanently
                        // if authority is already sealed and still zero.
                        if (NativeModule.AuthoritySealed) bindFailed = true;
                        return false;
                    }
                    startCall = NativeModule.Bind<StartCall>("LihuatNative_PePrescan_Start");
                    enqueueCall = NativeModule.Bind<EnqueueCall>("LihuatNative_PePrescan_Enqueue");
                    stopCall = NativeModule.Bind<ControlCall>("LihuatNative_PePrescan_Stop");
                    releaseCall = NativeModule.Bind<ControlCall>("LihuatNative_PePrescan_Release");
                    statsCall = NativeModule.Bind<StatsCall>("LihuatNative_PePrescan_Stats");
                    getModuleCall = NativeModule.Bind<GetModuleCall>("LihuatNative_PePrescan_GetModule");
                    scanNowCall = NativeModule.Bind<ScanNowCall>("LihuatNative_PePrescan_ScanNow");
                    readMethodsCall = NativeModule.Bind<ReadMethodsCall>("LihuatNative_PePrescan_ReadMethods");
                    readEdgesCall = NativeModule.Bind<ReadEdgesCall>("LihuatNative_PePrescan_ReadEdges");
                    readIlBodyCall = NativeModule.Bind<ReadIlBodyCall>("LihuatNative_PePrescan_ReadIlBody");
                    bound = true;
                    return true;
                }
                catch
                {
                    bindFailed = true;
                    return false;
                }
            }
        }

        internal static void Start(uint workerCount = 0)
        {
            if (!enabled || !EnsureBound()) return;
            released = false;
            uint count = workerCount > 0 ? workerCount : (uint)Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
            startCall(NativeModule.Authority, count);
        }

        internal static void StartFromPacks(IEnumerable<ModContentPack> packs)
        {
            if (!enabled || packs == null || !EnsureBound()) return;
            Start();
            foreach (ModContentPack pack in packs)
            {
                if (pack == null) continue;
                try
                {
                    foreach (string dll in EnumeratePackAssemblies(pack))
                        enqueueCall(NativeModule.Authority, dll);
                }
                catch { }
            }
        }

        internal static void StartForAssemblies(IEnumerable<Assembly> assemblies)
        {
            if (!enabled || assemblies == null || !EnsureBound()) return;
            Start();
            foreach (Assembly assembly in assemblies)
                EnqueueAssembly(assembly);
        }

        internal static void EnqueueAssembly(Assembly assembly)
        {
            if (!enabled || released || assembly == null || assembly.IsDynamic || !EnsureBound()) return;
            if (LifePlatformAssemblies.Contains(assembly) || Core.InfrastructureAssemblies.ContainsUnobserved(assembly)) return;
            string location = assembly.Location;
            if (!string.IsNullOrEmpty(location) && File.Exists(location))
                enqueueCall(NativeModule.Authority, location);
        }

        internal static uint EnqueuePath(string path)
        {
            if (!enabled || released || string.IsNullOrEmpty(path) || !EnsureBound()) return 0;
            return enqueueCall(NativeModule.Authority, path);
        }

        internal static bool TryGetStats(out PePrescanStats stats)
        {
            stats = default;
            if (!Available) return false;
            PePrescanStats value = default;
            if (statsCall(&value, (uint)sizeof(PePrescanStats)) != 1) return false;
            stats = value;
            return true;
        }

        internal static bool TryAcquireVerifiedModule(Assembly assembly, out NativePeModule module, bool scanIfMissing = true, bool countGraphStat = true)
        {
            module = null;
            if (!Available || assembly == null)
            {
                if (countGraphStat) Interlocked.Increment(ref graphFallbacks);
                return false;
            }
            if (verifiedModules.TryGetValue(assembly, out NativePeModule cached))
            {
                if (RuntimeDynamicVerification.RequiresFullRuntimeScan(assembly))
                {
                    if (countGraphStat) Interlocked.Increment(ref graphFallbacks);
                    return false;
                }
                module = cached;
                if (countGraphStat) Interlocked.Increment(ref graphHits);
                return true;
            }
            if (!RuntimeDynamicVerification.CanUsePePrescan(assembly, out string location))
            {
                if (countGraphStat) Interlocked.Increment(ref graphFallbacks);
                return false;
            }

            PeModuleSummary summary = default;
            int acquired = scanIfMissing
                ? scanNowCall(NativeModule.Authority, location, &summary, (uint)sizeof(PeModuleSummary), 2000u)
                : getModuleCall(location, &summary, (uint)sizeof(PeModuleSummary), 2000u);
            if (acquired != 1 || (PePrescanStatus)summary.Status != PePrescanStatus.Ready)
            {
                if (countGraphStat) Interlocked.Increment(ref graphFallbacks);
                return false;
            }

            Guid peMvid = summary.GetMvid();
            Guid loadedMvid = assembly.ManifestModule.ModuleVersionId;
            if (peMvid != loadedMvid)
            {
                RuntimeDynamicVerification.RecordMvidMismatch(assembly, peMvid, loadedMvid);
                if (countGraphStat) Interlocked.Increment(ref graphFallbacks);
                return false;
            }

            var methods = summary.MethodCount > 0 ? new PeMethodRecord[summary.MethodCount] : Array.Empty<PeMethodRecord>();
            if (methods.Length > 0)
            {
                uint count = 0;
                fixed (PeMethodRecord* ptr = methods)
                {
                    if (readMethodsCall(summary.ModuleId, ptr, (uint)methods.Length, &count) != 1 || count != methods.Length)
                    {
                        if (countGraphStat) Interlocked.Increment(ref graphFallbacks);
                        return false;
                    }
                }
            }

            var edges = summary.EdgeCount > 0 ? new PeCallEdgeRecord[summary.EdgeCount] : Array.Empty<PeCallEdgeRecord>();
            if (edges.Length > 0)
            {
                uint count = 0;
                fixed (PeCallEdgeRecord* ptr = edges)
                {
                    if (readEdgesCall(summary.ModuleId, ptr, (uint)edges.Length, &count) != 1 || count != edges.Length)
                    {
                        if (countGraphStat) Interlocked.Increment(ref graphFallbacks);
                        return false;
                    }
                }
            }

            var created = new NativePeModule(location, in summary, methods, edges);
            verifiedModules[assembly] = created;
            verifiedHashes[assembly.ManifestModule] = created.Sha256Hex;
            RuntimeDynamicVerification.RecordPeVerified(assembly);
            module = created;
            if (countGraphStat) Interlocked.Increment(ref graphHits);
            return true;
        }

        internal static bool TryGetVerifiedModuleCached(Assembly assembly, out NativePeModule module)
        {
            if (Available && assembly != null && verifiedModules.TryGetValue(assembly, out module)
                && !RuntimeDynamicVerification.RequiresFullRuntimeScan(assembly))
                return true;
            module = null;
            return false;
        }

        internal static bool TryGetVerifiedSha256(Module module, out string sha256)
        {
            sha256 = null;
            if (!Available || module == null || module.Assembly.IsDynamic) return false;
            if (verifiedHashes.TryGetValue(module, out string known))
            {
                Interlocked.Increment(ref hashHits);
                sha256 = known;
                return true;
            }
            string path = module.FullyQualifiedName;
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) return false;
            PeModuleSummary summary = default;
            if (getModuleCall(path, &summary, (uint)sizeof(PeModuleSummary), 250u) != 1
                || (PePrescanStatus)summary.Status != PePrescanStatus.Ready)
                return false;
            if (summary.GetMvid() != module.ModuleVersionId)
            {
                RuntimeDynamicVerification.RecordMvidMismatch(module.Assembly, summary.GetMvid(), module.ModuleVersionId);
                return false;
            }
            var file = new FileInfo(path);
            if (!file.Exists || (ulong)file.Length != summary.FileSize || file.LastWriteTimeUtc.Ticks != summary.LastWriteUtcTicks)
                return false;
            sha256 = summary.GetSha256Hex();
            verifiedHashes[module] = sha256;
            Interlocked.Increment(ref hashHits);
            return true;
        }

        internal static bool TryReadIlBody(Module module, int metadataToken, out byte[] body)
        {
            body = null;
            if (!Available || module == null || module.Assembly.IsDynamic) return false;
            if (RuntimeDynamicVerification.RequiresFullRuntimeScan(module.Assembly)
                || RuntimeDynamicVerification.IsMethodMutated(module, metadataToken))
                return false;
            if (!verifiedModules.TryGetValue(module.Assembly, out NativePeModule pe) || pe.Mvid != module.ModuleVersionId)
                return false;
            if (!pe.TryGetMethod(metadataToken, out PeMethodRecord rec))
                return false;
            if (rec.IlSize == 0) { body = Array.Empty<byte>(); Interlocked.Increment(ref bodyReads); return true; }
            var buffer = new byte[rec.IlSize];
            uint len = 0;
            fixed (byte* ptr = buffer)
            {
                if (readIlBodyCall(pe.ModuleId, rec.Token, ptr, rec.IlSize, &len) != 1 || len != rec.IlSize)
                    return false;
            }
            body = buffer;
            Interlocked.Increment(ref bodyReads);
            return true;
        }

        internal static void Release()
        {
            released = true;
            verifiedModules.Clear();
            verifiedHashes.Clear();
            if (bound)
            {
                try { releaseCall(NativeModule.Authority); }
                catch { }
            }
        }

        internal static void ResetForTesting()
        {
            released = false;
            verifiedModules.Clear();
            verifiedHashes.Clear();
            Interlocked.Exchange(ref graphHits, 0);
            Interlocked.Exchange(ref graphFallbacks, 0);
            Interlocked.Exchange(ref hashHits, 0);
            Interlocked.Exchange(ref bodyReads, 0);
            Interlocked.Exchange(ref prunedNoEffect, 0);
            if (bound)
            {
                try { releaseCall(NativeModule.Authority); }
                catch { }
            }
        }

        private static IEnumerable<string> EnumeratePackAssemblies(ModContentPack pack)
        {
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<string> folders = pack.foldersToLoadDescendingOrder;
            if (folders == null || folders.Count == 0)
            {
                string fallback = Path.Combine(pack.RootDir, "Assemblies");
                if (Directory.Exists(fallback))
                {
                    foreach (string file in Directory.EnumerateFiles(fallback, "*.dll"))
                    {
                        string name = Path.GetFileName(file);
                        if (!name.Equals("0LihuatLoading.dll", StringComparison.OrdinalIgnoreCase) && seenNames.Add(name))
                            yield return file;
                    }
                }
                yield break;
            }
            foreach (string folder in folders)
            {
                if (string.IsNullOrEmpty(folder)) continue;
                string assembliesDir = Path.Combine(folder, "Assemblies");
                if (!Directory.Exists(assembliesDir)) continue;
                foreach (string file in Directory.EnumerateFiles(assembliesDir, "*.dll"))
                {
                    string name = Path.GetFileName(file);
                    if (name.Equals("0LihuatLoading.dll", StringComparison.OrdinalIgnoreCase)) continue;
                    // RimWorld's ModAssemblyHandler skips duplicate DLL filenames in lower-priority load folders.
                    if (seenNames.Add(name)) yield return file;
                }
            }
        }
    }
}
