using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using LihuatLib.Configuration;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class NativeProcessGate
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct BlockedProcessRecord
        {
            internal ulong Sequence;
            internal uint Flags;
            internal uint PathChars;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            internal string Path;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ConfigureCall(ulong authority, uint mode);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SetRestartAuthCall(ulong authority, int enter);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong BlockedCountCall(ulong authority);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReadBlockedCall(ulong authority, [Out] BlockedProcessRecord[] records, uint capacity, out uint count);

        private static ConfigureCall configure;
        private static SetRestartAuthCall setRestartAuth;
        private static BlockedCountCall blockedCount;
        private static ReadBlockedCall readBlocked;
        private static readonly BlockedProcessRecord[] buffer = new BlockedProcessRecord[32];
        private static ulong lastReportedSeq;
        private static int draining;
        private static uint activeMode;

        internal static uint ActiveMode => Volatile.Read(ref activeMode);
        internal static ulong BlockedCount
        {
            get
            {
                if (!NativeEntryBackend.Initialized) return 0;
                EnsureBound();
                return blockedCount != null ? blockedCount(NativeModule.Authority) : 0;
            }
        }

        private static void EnsureBound()
        {
            if (configure != null || !NativeEntryBackend.Initialized) return;
            configure = NativeModule.Bind<ConfigureCall>("LihuatNative_ConfigureProcessGate");
            setRestartAuth = NativeModule.Bind<SetRestartAuthCall>("LihuatNative_SetRestartAuthorization");
            blockedCount = NativeModule.Bind<BlockedCountCall>("LihuatNative_BlockedProcessCount");
            readBlocked = NativeModule.Bind<ReadBlockedCall>("LihuatNative_ReadBlockedProcessLaunches");
        }

        internal static void ApplyStartupPolicy(MechanismSettings settings, bool? nuclearOverride = null)
        {
            if (!HighMechanismPolicy.NativeProtection || !NativeEntryBackend.Initialized) return;
            EnsureBound();
            if (configure == null) return;

            uint mode = 0;
            bool military = settings != null && settings.MilitaryMode;
            bool nuclear = military && (nuclearOverride ?? (LibraryMod.NuclearModeActive || NuclearModeBoundary.Active));
            if (military) mode |= 1u;
            if (nuclear) mode |= 2u;

            if (configure(NativeModule.Authority, mode) == 1)
                Volatile.Write(ref activeMode, mode);
        }

        internal static bool BeginAuthorizedRestart()
        {
            if (Volatile.Read(ref activeMode) == 0 || !NativeEntryBackend.Initialized) return false;
            EnsureBound();
            return setRestartAuth != null && setRestartAuth(NativeModule.Authority, 1) == 1;
        }

        internal static void EndAuthorizedRestart()
        {
            if (!NativeEntryBackend.Initialized) return;
            EnsureBound();
            setRestartAuth?.Invoke(NativeModule.Authority, 0);
        }

        internal static void DrainBlockedLaunches()
        {
            if (Volatile.Read(ref activeMode) == 0 || !NativeEntryBackend.Initialized) return;
            EnsureBound();
            if (blockedCount == null || readBlocked == null) return;
            if (blockedCount(NativeModule.Authority) <= Volatile.Read(ref lastReportedSeq)
                || Interlocked.CompareExchange(ref draining, 1, 0) != 0) return;
            try
            {
                if (readBlocked(NativeModule.Authority, buffer, (uint)buffer.Length, out uint read) != 1 || read == 0)
                    return;
                Array.Sort(buffer, 0, (int)read, Comparer<BlockedProcessRecord>.Create((a, b) => a.Sequence.CompareTo(b.Sequence)));
                for (int i = 0; i < (int)read; i++)
                {
                    BlockedProcessRecord rec = buffer[i];
                    if (rec.Sequence <= lastReportedSeq) continue;
                    try
                    {
                        Log.Warning("[LihuatLib.ProcessGate] Blocked native process launch: image="
                            + (rec.Path ?? "<unknown>") + " reasons=[" + FormatReasons(rec.Flags) + "]");
                    }
                    catch { return; }
                    Volatile.Write(ref lastReportedSeq, rec.Sequence);
                }
            }
            finally { Volatile.Write(ref draining, 0); }
        }

        internal static string FormatReasons(uint flags)
        {
            var list = new List<string>(4);
            if ((flags & (1u << 0)) != 0) list.Add("ClrEnvInjection");
            if ((flags & (1u << 1)) != 0) list.Add("UnauthorizedSelfRestart");
            if ((flags & (1u << 2)) != 0) list.Add("UntrustedOrModExecutable");
            if ((flags & (1u << 3)) != 0) list.Add("ScriptOrLolbinHost");
            if ((flags & (1u << 4)) != 0) list.Add("NuclearDenyAll");
            if ((flags & (1u << 5)) != 0) list.Add("UnreadableParams");
            return list.Count == 0 ? "0x" + flags.ToString("X") : string.Join(",", list);
        }
    }
}
