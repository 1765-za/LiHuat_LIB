using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using LihuatLib.Configuration;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class NativeLoadGate
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct BlockedLoadRecord
        {
            internal ulong Sequence;
            internal uint Flags;
            internal uint PathChars;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            internal string Path;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ConfigureCall(ulong authority, uint mode);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int SetRootsCall(ulong authority, [MarshalAs(UnmanagedType.LPWStr)] string multiSz, uint charCount);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong BlockedCountCall(ulong authority);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReadBlockedCall(ulong authority, [Out] BlockedLoadRecord[] records, uint capacity, out uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int NuclearAllReturnNativeModulesCall(
            ulong authority, out uint modulesPatched, out uint exportsPatched, [Out] char[] names, uint namesCap);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NuclearAllReturnPrecodeBatchCall(ulong authority, IntPtr[] precodes, uint count, out uint patched);

        private static ConfigureCall configure;
        private static SetRootsCall setAllowedRoots;
        private static SetRootsCall setBlockedRoots;
        private static BlockedCountCall blockedCount;
        private static ReadBlockedCall readBlocked;
        private static NuclearAllReturnNativeModulesCall nuclearAllReturnModules;
        private static NuclearAllReturnPrecodeBatchCall nuclearAllReturnPrecodes;
        private static readonly BlockedLoadRecord[] buffer = new BlockedLoadRecord[32];
        private static readonly char[] patchedNamesBuffer = new char[512];
        private static ulong lastReportedSeq;
        private static ulong lastObservedCount;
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
            configure = NativeModule.Bind<ConfigureCall>("LihuatNative_ConfigureNativeLoadGate");
            setAllowedRoots = NativeModule.Bind<SetRootsCall>("LihuatNative_SetAllowedNativeRoots");
            setBlockedRoots = NativeModule.Bind<SetRootsCall>("LihuatNative_SetBlockedNativeRoots");
            blockedCount = NativeModule.Bind<BlockedCountCall>("LihuatNative_BlockedNativeLoadCount");
            readBlocked = NativeModule.Bind<ReadBlockedCall>("LihuatNative_ReadBlockedNativeLoads");
            nuclearAllReturnModules = NativeModule.Bind<NuclearAllReturnNativeModulesCall>("LihuatNative_NuclearAllReturnNativeModules");
            nuclearAllReturnPrecodes = NativeModule.Bind<NuclearAllReturnPrecodeBatchCall>("LihuatNative_NuclearAllReturnPrecodeBatch");
        }

        internal static bool NuclearAllReturnLoadedNativeModules(out uint modulesPatched, out uint exportsPatched, out string moduleNames)
        {
            modulesPatched = 0;
            exportsPatched = 0;
            moduleNames = string.Empty;
            if ((Volatile.Read(ref activeMode) & 2u) == 0 || !NativeEntryBackend.Initialized) return false;
            EnsureBound();
            if (nuclearAllReturnModules == null) return false;
            patchedNamesBuffer[0] = '\0';
            if (nuclearAllReturnModules(NativeModule.Authority, out modulesPatched, out exportsPatched,
                patchedNamesBuffer, (uint)patchedNamesBuffer.Length) != 1)
                return false;
            int end = Array.IndexOf(patchedNamesBuffer, '\0');
            if (end < 0) end = patchedNamesBuffer.Length;
            if (end > 0) moduleNames = new string(patchedNamesBuffer, 0, end);
            return true;
        }

        internal static uint NuclearAllReturnPrecodeEntries(IntPtr[] precodes)
        {
            if (precodes == null || precodes.Length == 0 || (Volatile.Read(ref activeMode) & 2u) == 0 || !NativeEntryBackend.Initialized)
                return 0;
            EnsureBound();
            if (nuclearAllReturnPrecodes == null) return 0;
            return nuclearAllReturnPrecodes(NativeModule.Authority, precodes, (uint)precodes.Length, out uint patched) == 1
                ? patched : 0u;
        }

        internal static void ApplyStartupPolicy(IEnumerable<ModContentPack> mods, MechanismSettings settings)
        {
            if (!HighMechanismPolicy.NativeProtection || !NativeEntryBackend.Initialized) return;
            EnsureBound();
            if (configure == null) return;

            uint mode = 0;
            if (LibraryMod.StrictNativeModeActive) mode |= 1u;
            if (LibraryMod.NuclearModeActive) mode |= 2u;

            if (mods != null && (setAllowedRoots != null || setBlockedRoots != null))
            {
                var allowedSb = new StringBuilder();
                var blockedSb = new StringBuilder();
                var seenAllowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seenBlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ModContentPack mod in mods)
                {
                    if (mod == null || string.IsNullOrEmpty(mod.RootDir)) continue;
                    string full;
                    try { full = Path.GetFullPath(mod.RootDir).TrimEnd('\\', '/') + "\\"; }
                    catch { continue; }
                    if (NuclearModeBoundary.IsWhitelistedMod(mod, settings))
                    {
                        if (seenAllowed.Add(full))
                        {
                            allowedSb.Append(full);
                            allowedSb.Append('\0');
                        }
                    }
                    else if (seenBlocked.Add(full))
                    {
                        blockedSb.Append(full);
                        blockedSb.Append('\0');
                    }
                }
                if (setAllowedRoots != null)
                {
                    string allowedMultiSz = allowedSb.ToString();
                    setAllowedRoots(NativeModule.Authority, allowedMultiSz, (uint)allowedMultiSz.Length);
                }
                if (setBlockedRoots != null)
                {
                    string blockedMultiSz = blockedSb.ToString();
                    setBlockedRoots(NativeModule.Authority, blockedMultiSz, (uint)blockedMultiSz.Length);
                }
            }

            if (configure(NativeModule.Authority, mode) == 1)
                Volatile.Write(ref activeMode, mode);
        }

        internal static void DrainBlockedLoads()
        {
            if (Volatile.Read(ref activeMode) == 0 || !NativeEntryBackend.Initialized) return;
            EnsureBound();
            if (blockedCount == null || readBlocked == null) return;
            ulong count = blockedCount(NativeModule.Authority);
            if (count == Volatile.Read(ref lastObservedCount)) return;
            Volatile.Write(ref lastObservedCount, count);

            if (readBlocked(NativeModule.Authority, buffer, (uint)buffer.Length, out uint read) != 1 || read == 0)
                return;

            Array.Sort(buffer, 0, (int)read, Comparer<BlockedLoadRecord>.Create((a, b) => a.Sequence.CompareTo(b.Sequence)));
            ulong prevSeq = Volatile.Read(ref lastReportedSeq);
            ulong maxSeq = prevSeq;
            for (int i = 0; i < (int)read; i++)
            {
                BlockedLoadRecord rec = buffer[i];
                if (rec.Sequence <= prevSeq) continue;
                if (rec.Sequence > maxSeq) maxSeq = rec.Sequence;
                try
                {
                    Log.Warning("[LihuatLib.NativeLoadGate] Blocked native DLL load before DllMain: path="
                        + (rec.Path ?? "<unknown>") + " reasons=[" + FormatReasons(rec.Flags) + "]");
                }
                catch { }
            }
            Volatile.Write(ref lastReportedSeq, maxSeq);
        }

        internal static string FormatReasons(uint flags)
        {
            var list = new List<string>(4);
            if ((flags & (1u << 0)) != 0) list.Add("DirectSyscall");
            if ((flags & (1u << 1)) != 0) list.Add("NtMemoryTamper");
            if ((flags & (1u << 2)) != 0) list.Add("DebugOrVehHijack");
            if ((flags & (1u << 3)) != 0) list.Add("CodePatchingNative");
            if ((flags & (1u << 4)) != 0) list.Add("ClrInternalTamper");
            if ((flags & (1u << 5)) != 0) list.Add("NuclearNonWhitelist");
            return list.Count == 0 ? "0x" + flags.ToString("X") : string.Join(",", list);
        }
    }
}
