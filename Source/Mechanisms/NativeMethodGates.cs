using System;
using System.Runtime.InteropServices;
using LihuatLib.Configuration;

namespace LihuatLib.Mechanisms
{
    internal static class NativeMethodGates
    {
        internal const uint ExpectedGateCount = 21;

        [StructLayout(LayoutKind.Sequential)]
        internal struct Snapshot
        {
            internal uint State, Count, Mask, Failure;
            internal ulong Allowed, Rejected;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InstallCall(ulong authority);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int StatusCall(ulong authority, out Snapshot status, uint bytes);

        internal static (uint State, uint Count, uint Mask, uint Failure, ulong Allowed, ulong Rejected) ReadStatus()
        {
            var read = NativeModule.Bind<StatusCall>("LihuatNative_MethodGateStatus");
            if (read(NativeModule.Authority, out Snapshot status, (uint)Marshal.SizeOf<Snapshot>()) != 1)
                throw new InvalidOperationException("Unable to read native method status.");
            return (status.State, status.Count, status.Mask, status.Failure, status.Allowed, status.Rejected);
        }

        internal static void Install()
        {
            if (!HighMechanismPolicy.NativeProtection) return;
            ulong auth = NativeModule.Authority;
            int result = NativeModule.Bind<InstallCall>("LihuatNative_InstallMethodGates")(auth);
            var status = ReadStatus();
            if (result != 1
                || status.State != 1 || status.Count != ExpectedGateCount || status.Mask != (1u << (int)ExpectedGateCount) - 1)
                throw new InvalidOperationException("Native memory method installation failed: result=" + result
                    + " count=" + status.Count + " mask=" + status.Mask + " entry=" + status.Failure);
        }
    }
}
