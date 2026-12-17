using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace LihuatLib.Mechanisms
{
    internal static class CoreClrEntryAddress
    {
        [ThreadStatic] private static RuntimeMethodHandle requestedPrecode;
        [ThreadStatic] private static int compilingControl;

        internal static bool ReadingPrecode(RuntimeMethodHandle handle) => requestedPrecode.Equals(handle);
        internal static bool CompilingControl => compilingControl != 0;

        internal static IntPtr CompileControl(MethodBase method)
        {
            compilingControl++;
            try { return Code(method); }
            finally { compilingControl--; }
        }

        internal static IntPtr Precode(MethodBase method)
        {
            RuntimeMethodHandle handle = method.MethodHandle;
            RuntimeMethodHandle previous = requestedPrecode;
            requestedPrecode = handle;
            try { return handle.GetFunctionPointer(); }
            finally { requestedPrecode = previous; }
        }

        internal static IntPtr Code(MethodBase method)
        {
            IntPtr precode = IntPtr.Zero;
            IntPtr result = IntPtr.Zero;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                RuntimeHelpers.PrepareMethod(method.MethodHandle);
                precode = Precode(method);
                result = NativeEntryBackend.Code(precode);
                // Tier transitions can reset a prepared entry to its prestub before the snapshot is read.
                if (result != precode) break;
            }
            if (result == IntPtr.Zero || result == precode || (result.ToInt64() & 7) != 0)
                throw new NotSupportedException("CoreCLR code entry is unavailable or unaligned: " + method
                    + " precode=" + precode.ToString("X") + " code=" + result.ToString("X"));
            return result;
        }
    }
}
