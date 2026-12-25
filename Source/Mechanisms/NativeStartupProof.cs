using System;
using System.Runtime.InteropServices;

namespace LihuatLib.Mechanisms
{
    internal static class NativeStartupProof
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SlotStatus
        {
            internal IntPtr Slot, Current, Control, Continuation, Displaced;
            internal ulong Publications, Contentions, Failures;
            internal uint Active, Reserved;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReadSlot(ulong authority, out SlotStatus status, uint bytes);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int OwnsMemory(ulong authority, IntPtr address, uint bytes);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, out IntPtr value, nuint bytes, out nuint read);

        internal static void Verify()
        {
            ulong auth = NativeModule.Authority;
            var read = NativeModule.Bind<ReadSlot>("LihuatNative_JitSlotStatus");
            if (read(auth, out SlotStatus status, (uint)Marshal.SizeOf<SlotStatus>()) != 1
                || status.Active != 1 || status.Control == IntPtr.Zero || status.Continuation == IntPtr.Zero
                || status.Current != status.Control
                || !ReadProcessMemory(GetCurrentProcess(), status.Slot, out IntPtr current, (nuint)IntPtr.Size, out nuint bytes)
                || bytes != (nuint)IntPtr.Size || current != status.Control)
                throw new InvalidOperationException("Native JIT ownership did not match the live compilation slot.");
            var owns = NativeModule.Bind<OwnsMemory>("LihuatNative_Overlaps");
            if (owns(auth, NativeModule.Handle, 1) != 1 || owns(auth, status.Control, 1) != 1 || owns(auth, status.Slot, (uint)IntPtr.Size) != 1)
                throw new InvalidOperationException("Native startup did not retain its image and compilation slot ownership.");
        }
    }
}
