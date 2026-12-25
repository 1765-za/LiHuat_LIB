#pragma once
#include <windows.h>
#include <cstdint>

namespace lihuat {
enum ProcessBlockFlags : uint32_t {
    ProcessBlock_ClrEnvInjection = 1u << 0,
    ProcessBlock_UnauthorizedSelfRestart = 1u << 1,
    ProcessBlock_UntrustedOrModExecutable = 1u << 2,
    ProcessBlock_ScriptOrLolbinHost = 1u << 3,
    ProcessBlock_NuclearDenyAll = 1u << 4,
    ProcessBlock_UnreadableParams = 1u << 5,
};

// Mode bitmask: 0 = Off (Standard), 1 = Military behavioral gate, 2 = Nuclear deny-all-except-restart, 3 = Both.
bool AllowNativeProcessCreate(PVOID processParameters);
bool RestartProcessAuthorized() noexcept;
}
