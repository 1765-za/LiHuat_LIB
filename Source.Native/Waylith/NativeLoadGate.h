#pragma once
#include <windows.h>
#include <cstdint>

namespace lihuat {
struct LoaderUnicodeString {
    USHORT Length;
    USHORT MaximumLength;
    PWSTR Buffer;
};

// Bitmask for blocked native DLL feature diagnostics.
enum NativeLoadBlockFlags : uint32_t {
    NativeLoadBlock_DirectSyscall = 1u << 0,
    NativeLoadBlock_NtMemoryTamper = 1u << 1,
    NativeLoadBlock_DebugOrVehHijack = 1u << 2,
    NativeLoadBlock_CodePatchingNative = 1u << 3,
    NativeLoadBlock_ClrInternalTamper = 1u << 4,
    NativeLoadBlock_NuclearNonWhitelist = 1u << 5,
};

// Mode bitmask: 0 = Off, 1 = StrictNative PE static feature gate, 2 = Nuclear non-whitelist block, 3 = Both.
bool AllowNativeDllLoad(PCWSTR dllPath, const LoaderUnicodeString* dllName);
}
