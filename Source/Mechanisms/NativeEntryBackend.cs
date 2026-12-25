using System;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace LihuatLib.Mechanisms
{
    internal static class NativeEntryBackend
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct Snapshot { internal uint State, Publications, Sites, Intact; internal IntPtr Current, Control; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct BatchRegisterItem
        {
            internal IntPtr Key;
            internal IntPtr Precode;
            internal IntPtr Previous;
            internal long Expected;
            internal IntPtr Control;
            internal int Result;
            internal int Reserved;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct BatchRetainItem
        {
            internal IntPtr Key;
            internal IntPtr Address;
            internal long Expected;
            internal int Result;
            internal int Reserved;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct BatchVTableItem
        {
            internal IntPtr Key;
            internal IntPtr MethodTable;
            internal uint Found;
            internal uint Reserved;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct AuditTotals
        {
            internal uint Reported, Repaired, Failed, Precode, VTable, Site, Relay, Control;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct HijackReport
        {
            internal IntPtr Key;
            internal IntPtr SlotAddress;
            internal IntPtr ExpectedTarget;
            internal IntPtr HijackerAddress;
            internal uint Kind;
            internal uint Repaired;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct CodeOwnerInfo
        {
            internal uint Kind;
            internal uint MethodToken;
            internal ulong ModuleId;
            internal IntPtr ModuleBase;
            internal uint PathChars;
            internal uint Reserved;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            internal string Path;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct ForeignModuleRecord
        {
            internal ulong Sequence;
            internal IntPtr DllBase;
            internal uint SizeOfImage;
            internal uint PathChars;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            internal string Path;
        }
        private static readonly uint snapshotSize = (uint)Marshal.SizeOf<Snapshot>();
        private static readonly uint auditTotalsSize = (uint)Marshal.SizeOf<AuditTotals>();
        private static readonly uint codeOwnerInfoSize = (uint)Marshal.SizeOf<CodeOwnerInfo>();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CodeCall(ulong authority, IntPtr precode);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int OverlapsCall(ulong authority, IntPtr address, uint length);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RegisterCall(ulong authority, IntPtr key, IntPtr precode, IntPtr previous, long expected, IntPtr control);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RegisterBatchCall(ulong authority, [In, Out] BatchRegisterItem[] items, uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EntryCall(ulong authority, IntPtr key);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PublishCall(ulong authority, IntPtr key, IntPtr previous, long expected, IntPtr control);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RetainCall(ulong authority, IntPtr key, IntPtr address, long expected);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RetainBatchCall(ulong authority, [In, Out] BatchRetainItem[] items, uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PublicationCall(ulong authority, IntPtr key, out IntPtr previous);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ObserveCall(ulong authority, IntPtr continuation);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadyCall();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EnsureProfilerRequestsCall(ulong authority);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong NotificationsCall(ulong authority);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int StatusCall(ulong authority, IntPtr key, out Snapshot status, uint size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int TrackVTableBatchCall(ulong authority, [In, Out] BatchVTableItem[] items, uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AuditAndRepairCall(ulong authority, [Out] HijackReport[] reports, uint capacity, out AuditTotals totals, uint totalsSize);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ResolveCodeOwnerCall(ulong authority, IntPtr codeAddress, out CodeOwnerInfo info, uint bytes);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InstallModuleObserverCall(ulong authority);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong ForeignModuleGenCall(ulong authority);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadForeignModulesCall(ulong authority, [Out] ForeignModuleRecord[] records, uint capacity, out uint count);
        private static IntPtr module;
        private static ulong authority;
        private static readonly object initialization = new object();
        private static ExceptionDispatchInfo failure;
        private static CodeCall code;
        private static OverlapsCall overlaps;
        private static RegisterCall register;
        private static RegisterBatchCall registerBatch;
        private static EntryCall remove, flush;
        private static PublishCall publish;
        private static RetainCall retain;
        private static RetainBatchCall retainBatch;
        private static PublicationCall publication;
        private static NotificationsCall notifications;
        private static StatusCall status;
        private static ObserveCall observe;
        private static TrackVTableBatchCall trackVTableBatch;
        private static AuditAndRepairCall auditAndRepair;
        private static ResolveCodeOwnerCall resolveCodeOwner;
        private static ForeignModuleGenCall foreignModuleGen;
        private static ReadForeignModulesCall readForeignModules;
        private static int registerCalls, registerBatchCalls, registerBatchItems, publishCalls, retainCalls, retainBatchCalls, removeCalls;
        internal static bool Initialized => Volatile.Read(ref module) != IntPtr.Zero;
        internal static string Path => NativeModule.Path;
        internal static string FormatCallStats() =>
            "reg=" + Volatile.Read(ref registerCalls)
            + " regBatch=" + Volatile.Read(ref registerBatchCalls) + "(" + Volatile.Read(ref registerBatchItems) + ")"
            + " pub=" + Volatile.Read(ref publishCalls)
            + " ret=" + Volatile.Read(ref retainCalls)
            + " retBatch=" + Volatile.Read(ref retainBatchCalls)
            + " rem=" + Volatile.Read(ref removeCalls);

        internal static void Initialize()
        {
            if (Initialized) return;
            lock (initialization)
            {
                if (Initialized) return;
                failure?.Throw();
                InitializeSession();
            }
        }

        private static void InitializeSession()
        {
            string stage = "module preparation";
            try
            {
                NativeModule.Require();
                stage = "Harmony JIT preparation";
                Integrations.HarmonyJitSetup.Install();
                stage = "CLR suspension initialization";
                var ready = NativeModule.Bind<ReadyCall>("LihuatNative_SuspensionReady");
                if (ready() == 0) ClrProfilerAttach.Attach(Path);
                if (ready() == 0) throw new InvalidOperationException("CLR code-write suspension is unavailable.");
                stage = "authority identity verification";
                NativeModule.VerifyAndSealAuthority();
                stage = "profiler request boundary";
                var ensureProfilerRequests = NativeModule.Bind<EnsureProfilerRequestsCall>("LihuatNative_EnsureProfilerRequests");
                if (ensureProfilerRequests(NativeModule.Authority) != 1)
                    throw new InvalidOperationException("Native profiler request protection could not be installed.");
                stage = "native export binding";
                var nextRegister = NativeModule.Bind<RegisterCall>("LihuatNative_Register");
                var nextRegisterBatch = NativeModule.Bind<RegisterBatchCall>("LihuatNative_RegisterBatch");
                var nextCode = NativeModule.Bind<CodeCall>("LihuatNative_Code");
                var nextOverlaps = NativeModule.Bind<OverlapsCall>("LihuatNative_Overlaps");
                var nextPublish = NativeModule.Bind<PublishCall>("LihuatNative_Publish");
                var nextRetain = NativeModule.Bind<RetainCall>("LihuatNative_Retain");
                var nextRetainBatch = NativeModule.Bind<RetainBatchCall>("LihuatNative_RetainBatch");
                var nextRemove = NativeModule.Bind<EntryCall>("LihuatNative_Remove");
                var nextStatus = NativeModule.Bind<StatusCall>("LihuatNative_Status");
                var nextPublication = NativeModule.Bind<PublicationCall>("LihuatNative_Publication");
                var nextNotifications = NativeModule.Bind<NotificationsCall>("LihuatNative_CompilationNotifications");
                var nextFlush = NativeModule.Bind<EntryCall>("LihuatNative_Flush");
                var nextObserve = NativeModule.Bind<ObserveCall>("LihuatNative_ObserveCompilations");
                var nextTrackVTableBatch = NativeModule.Bind<TrackVTableBatchCall>("LihuatNative_TrackVTableBatch");
                var nextAuditAndRepair = NativeModule.Bind<AuditAndRepairCall>("LihuatNative_AuditAndRepairEntries");
                var nextResolveCodeOwner = NativeModule.Bind<ResolveCodeOwnerCall>("LihuatNative_ResolveCodeOwner");
                var nextInstallModuleObserver = NativeModule.Bind<InstallModuleObserverCall>("LihuatNative_InstallModuleObserver");
                var nextForeignModuleGen = NativeModule.Bind<ForeignModuleGenCall>("LihuatNative_ForeignModuleGeneration");
                var nextReadForeignModules = NativeModule.Bind<ReadForeignModulesCall>("LihuatNative_ReadForeignModules");
                stage = "JIT observation initialization";
                if (nextObserve(NativeModule.Authority, Integrations.HarmonyJitSetup.Address) != 1)
                    throw new InvalidOperationException("CoreCLR JIT compilation boundary does not match this runtime.");
                stage = "live startup verification";
                if (ready() != 1) throw new InvalidOperationException("CLR code-write suspension was lost during native startup.");
                NativeStartupProof.Verify();
                stage = "native memory method installation";
                NativeMethodGates.Install();
                if (Configuration.HighMechanismPolicy.NativeProtection)
                    nextInstallModuleObserver(NativeModule.Authority);
                register = nextRegister; registerBatch = nextRegisterBatch; code = nextCode; overlaps = nextOverlaps;
                publish = nextPublish; retain = nextRetain; retainBatch = nextRetainBatch; remove = nextRemove;
                status = nextStatus; publication = nextPublication; notifications = nextNotifications;
                flush = nextFlush; observe = nextObserve;
                trackVTableBatch = nextTrackVTableBatch; auditAndRepair = nextAuditAndRepair;
                resolveCodeOwner = nextResolveCodeOwner; foreignModuleGen = nextForeignModuleGen;
                readForeignModules = nextReadForeignModules;
                authority = NativeModule.Authority;
                stage = "infrastructure method protection";
                InfrastructureMethodProtection.Install();
                Volatile.Write(ref module, NativeModule.Handle);
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(new InvalidOperationException("Native startup failed during " + stage + ".", error));
                failure.Throw();
            }
        }

        internal static void Register(IntPtr key, IntPtr precode, IntPtr previous, long expected, IntPtr control)
        {
            Interlocked.Increment(ref registerCalls);
            int result = register(authority, key, precode, previous, expected, control);
            if (result != 1)
                throw new InvalidOperationException("Native entry registration rejected its code identity or publication: code=" + result
                    + " previous=" + previous.ToString("X") + " control=" + control.ToString("X"));
        }

        internal static void RegisterBatch(BatchRegisterItem[] items, int count)
        {
            if (items == null || count <= 0) return;
            if (count > items.Length) throw new ArgumentOutOfRangeException(nameof(count));
            Interlocked.Increment(ref registerBatchCalls);
            Interlocked.Add(ref registerBatchItems, count);
            int result = registerBatch(authority, items, (uint)count);
            if (result != 1)
                throw new InvalidOperationException("Native batch entry registration failed: code=" + result + " count=" + count);
        }

        internal static void Publish(IntPtr key, IntPtr previous, long expected, IntPtr control)
        {
            Interlocked.Increment(ref publishCalls);
            if (publish(authority, key, previous, expected, control) != 1) throw new InvalidOperationException("Native entry publication lost its code identity.");
        }

        internal static void Retain(IntPtr key, IntPtr address, long expected)
        {
            Interlocked.Increment(ref retainCalls);
            int result = retain(authority, key, address, expected);
            if (result != 1)
            {
                Snapshot snapshot = Status(key);
                throw new InvalidOperationException("Retained entry rejected: result=" + result + " state=" + snapshot.State
                    + " sites=" + snapshot.Sites + " publications=" + snapshot.Publications
                    + " address=" + address.ToString("X") + " expected=" + expected.ToString("X16"));
            }
        }

        internal static void RetainBatch(BatchRetainItem[] items, int count)
        {
            if (items == null || count <= 0) return;
            if (count > items.Length) throw new ArgumentOutOfRangeException(nameof(count));
            Interlocked.Increment(ref retainBatchCalls);
            int result = retainBatch(authority, items, (uint)count);
            if (result != 1)
                throw new InvalidOperationException("Native batch entry retention failed: code=" + result + " count=" + count);
        }

        internal static Snapshot Status(IntPtr key) => Initialized
            && status(authority, key, out Snapshot value, snapshotSize) == 1 ? value : default;

        internal static bool Remove(IntPtr key) { Interlocked.Increment(ref removeCalls); return remove(authority, key) == 1; }
        internal static IntPtr Publication(IntPtr key)
        {
            if (publication(authority, key, out IntPtr previous) != 1)
                throw new InvalidOperationException("Native publication authority was rejected.");
            return previous;
        }
        internal static ulong CompilationNotifications => notifications(authority);
        internal static void Flush(IntPtr key)
        {
            if (Configuration.HighMechanismPolicy.NativeProtection && Initialized && flush(authority, key) < 0)
                throw new InvalidOperationException("CoreCLR JIT slot ownership could not be restored.");
        }
        internal static void EnsureCompilationObserver()
        {
            if (Configuration.HighMechanismPolicy.NativeProtection && observe(authority, IntPtr.Zero) != 1) throw new InvalidOperationException("CoreCLR JIT slot ownership could not be restored.");
        }
        internal static IntPtr Code(IntPtr precode) => code(authority, precode);
        internal static bool Overlaps(IntPtr address, int length) => Initialized && length > 0
            && overlaps(authority, address, (uint)length) == 1;

        internal static int TrackVTableBatch(BatchVTableItem[] items, int count)
        {
            if (!Initialized || trackVTableBatch == null || items == null || count <= 0) return 0;
            if (count > items.Length) throw new ArgumentOutOfRangeException(nameof(count));
            if (trackVTableBatch(authority, items, (uint)count) != 1) return 0;
            int total = 0;
            for (int i = 0; i < count; i++) total += (int)items[i].Found;
            return total;
        }

        internal static int AuditAndRepairEntries(HijackReport[] reports, out AuditTotals totals)
        {
            totals = default;
            if (!Initialized || auditAndRepair == null) return 0;
            uint capacity = reports == null ? 0u : (uint)reports.Length;
            return auditAndRepair(authority, reports, capacity, out totals, auditTotalsSize);
        }

        internal static bool ResolveCodeOwner(IntPtr codeAddress, out CodeOwnerInfo info)
        {
            info = default;
            return Initialized && resolveCodeOwner != null && codeAddress != IntPtr.Zero
                && resolveCodeOwner(authority, codeAddress, out info, codeOwnerInfoSize) == 1;
        }

        internal static ulong ForeignModuleGeneration()
            => Initialized && foreignModuleGen != null ? foreignModuleGen(authority) : 0UL;

        internal static bool ReadForeignModules(ForeignModuleRecord[] buffer, out uint count)
        {
            count = 0;
            if (!Initialized || readForeignModules == null || buffer == null || buffer.Length == 0) return false;
            return readForeignModules(authority, buffer, (uint)buffer.Length, out count) == 1;
        }
    }
}
