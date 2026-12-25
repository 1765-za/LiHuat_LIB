using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace LihuatLib.Mechanisms
{
    internal static class NativeModule
    {
        internal static readonly string Path = System.IO.Path.Combine(
            Directory.GetParent(System.IO.Path.GetDirectoryName(typeof(NativeModule).Assembly.Location)).FullName,
            "Native", "LihuatNative.dll");
        internal const uint ExpectedAbiVersion = 16;
        internal static IntPtr Handle { get; private set; }
        internal static ulong Authority { get; private set; }
        internal static bool AuthoritySealed { get; private set; }
        private static ExceptionDispatchInfo failure;

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool FreeLibrary(IntPtr module);

        // Only image loading and native-only initialization run while the CLR holds the module initialization lock.
        [ModuleInitializer]
        [SuppressMessage("Usage", "CA2255", Justification = "The native image must be pinned before the library's mod or protection code executes.")]
        internal static unsafe void Preload()
        {
            if (Handle != IntPtr.Zero || failure != null) return;
            IntPtr loaded = IntPtr.Zero;
            string stage = "image loading";
            try
            {
                if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                    throw new PlatformNotSupportedException("Native entries require Windows x64 CoreCLR.");
                loaded = LoadLibraryExW(Path, IntPtr.Zero, 0x00000100 | 0x00000800);
                if (loaded == IntPtr.Zero) throw new DllNotFoundException("Cannot load " + Path + "; Win32=" + Marshal.GetLastPInvokeError());
                stage = "ABI initialization";
                var initialize = (delegate* unmanaged[Cdecl]<uint, int>)Export(loaded, "LihuatNative_Initialize");
                if (initialize(ExpectedAbiVersion) != 1)
                    throw new InvalidOperationException("Native entry runtime or ABI does not match (expected ABI " + ExpectedAbiVersion + ").");
                stage = "authority acquisition";
                ulong authority = 0;
                var claim = (delegate* unmanaged[Cdecl]<ulong*, int>)Export(loaded, "LihuatNative_Claim");
                if (claim(&authority) == 1 && authority != 0)
                    Authority = authority;
                // Keep the loaded handle even if an earlier module squatted pre-seal Claim:
                // VerifyAndSealAuthority() runs immediately after ICorProfilerInfo10 attach to prove
                // sibling lihuat_lib.dll identity, rotate to a fresh cryptographic token, and revoke squatters.
                Handle = loaded;
            }
            catch (Exception error)
            {
                if (loaded != IntPtr.Zero) FreeLibrary(loaded);
                failure = ExceptionDispatchInfo.Capture(new InvalidOperationException("Native startup failed during " + stage + ".", error));
            }
            // Lock-free delegate CAS: safe under CLR module-init lock and backs up 0LihuatLoading's early hook.
            Loading.ModLoadingHookBridge.Prepend(Loading.ModLoadingBootstrap.OnAfterAssembliesLoaded);
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReadyCall();

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void EnsureAuthority()
        {
            Require();
            if (Authority != 0) return;
            if (AuthoritySealed)
                throw new InvalidOperationException("Native authority is sealed without a valid token.");
            // Pre-seal Claim was squatted before Preload(): attach the profiler first (with ProfilerRequests
            // deferred until HighMechanisms is configured) so VerifyAndSealAuthority() can prove our sibling
            // lihuat_lib.dll identity via ICorProfilerInfo10, rotate the token, and revoke the squatter.
            var ready = Bind<ReadyCall>("LihuatNative_SuspensionReady");
            if (ready() == 0) ClrProfilerAttach.Attach(Path);
            if (ready() == 0)
                throw new InvalidOperationException("CLR profiler attachment is required to recover squatted native authority.");
            VerifyAndSealAuthority();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static unsafe void VerifyAndSealAuthority()
        {
            Require();
            if (AuthoritySealed) return;
            ulong verified = 0;
            var seal = (delegate* unmanaged[Cdecl]<ulong*, int>)Export(Handle, "LihuatNative_VerifyAndSealAuthority");
            if (seal(&verified) != 1 || verified == 0)
                throw new InvalidOperationException("Native authority verification and sealing rejected caller identity.");
            Authority = verified;
            AuthoritySealed = true;
        }

        internal static void Require()
        {
            failure?.Throw();
            if (Handle == IntPtr.Zero) throw new InvalidOperationException("Native module preparation did not complete.");
        }

        internal static T Bind<T>(string name) where T : Delegate
            => Marshal.GetDelegateForFunctionPointer<T>(Address(name));

        internal static IntPtr Address(string name)
        {
            Require();
            return Export(Handle, name);
        }

        private static IntPtr Export(IntPtr module, string name)
        {
            IntPtr entry = GetProcAddress(module, name);
            if (entry == IntPtr.Zero) throw new EntryPointNotFoundException(name + "; Win32=" + Marshal.GetLastPInvokeError());
            return entry;
        }
    }
}
