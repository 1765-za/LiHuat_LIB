#include "NativeMemoryRules.h"
#include "NativeMemoryOwnership.h"
#include "NativeWriteScope.h"
#include <cstdint>

namespace {
using CompareObjectHandlesFn = BOOL(WINAPI*)(HANDLE, HANDLE);

INIT_ONCE selfHandleInit = INIT_ONCE_STATIC_INIT;
HANDLE cachedSelfHandle = nullptr;
CompareObjectHandlesFn compareObjectHandles = nullptr;

BOOL CALLBACK InitSelfComparison(PINIT_ONCE, PVOID, PVOID*) {
    if (HMODULE kernelbase = GetModuleHandleW(L"kernelbase.dll")) {
        compareObjectHandles = reinterpret_cast<CompareObjectHandlesFn>(GetProcAddress(kernelbase, "CompareObjectHandles"));
    }
    // Open a real handle to our own EPROCESS for kernel-level object comparison via CompareObjectHandles
    // (which works even when an attacker's handle lacks PROCESS_QUERY_INFORMATION / PROCESS_QUERY_LIMITED_INFORMATION).
    cachedSelfHandle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, GetCurrentProcessId());
    return TRUE;
}

bool CurrentProcess(HANDLE process) {
    if (process == GetCurrentProcess()) return true;
    if (!process) return false;
    DWORD savedError = GetLastError();
    DWORD pid = GetProcessId(process);
    if (pid != 0) {
        SetLastError(savedError);
        return pid == GetCurrentProcessId();
    }
    // GetProcessId failed (e.g. handle opened with PROCESS_VM_WRITE | PROCESS_VM_OPERATION only, no QUERY right).
    // Verify against our kernel EPROCESS object via CompareObjectHandles (requires zero rights on 'process').
    // Fail CLOSED (return true) whenever we cannot prove 'process' refers to a different process.
    InitOnceExecuteOnce(&selfHandleInit, InitSelfComparison, nullptr, nullptr);
    bool isSelfOrUnknown = true;
    if (compareObjectHandles && cachedSelfHandle) {
        SetLastError(ERROR_SUCCESS);
        BOOL same = compareObjectHandles(process, cachedSelfHandle);
        DWORD cmpErr = GetLastError();
        if (same) {
            isSelfOrUnknown = true;
        } else if (cmpErr == ERROR_SUCCESS) {
            // Confirm 'process' is at least a valid handle to a distinct object; invalid handles fail in kernel anyway,
            // and if GetHandleInformation succeeds while CompareObjectHandles == FALSE, it is genuinely a different object.
            DWORD flags = 0;
            isSelfOrUnknown = GetHandleInformation(process, &flags) == FALSE;
        } else {
            isSelfOrUnknown = true;
        }
    }
    SetLastError(savedError);
    return isSelfOrUnknown;
}
}

bool lihuat::NativeWriteAllowed(const void* address, size_t length, bool pages) {
    if (NativeWriteAuthorized()) return true;
    if (!length) return true;
    uintptr_t begin = reinterpret_cast<uintptr_t>(address);
    // Fail closed on address + length integer overflow (wrap-around bypass).
    if (length > UINTPTR_MAX - begin) return false;
    // Fail closed if a NULL-based range is large enough to span beyond the 64 KB null-guard zone.
    if (!begin) return length <= 0x10000;
    uintptr_t end = begin + length;
    auto stack = reinterpret_cast<const NT_TIB*>(NtCurrentTeb());
    if (begin >= reinterpret_cast<uintptr_t>(stack->StackLimit)
        && end <= reinterpret_cast<uintptr_t>(stack->StackBase)) return true;
    if (pages) {
        constexpr uintptr_t mask = 0xfff;
        begin &= ~mask;
        if (end > UINTPTR_MAX - mask) return false;
        end = (end + mask) & ~mask;
    }
    return !NativeWritesOverlap(reinterpret_cast<const void*>(begin), end - begin);
}

bool lihuat::NativeProcessWriteAllowed(HANDLE process, const void* address, size_t length, bool pages) {
    return NativeWriteAuthorized() || !CurrentProcess(process) || NativeWriteAllowed(address, length, pages);
}

bool lihuat::NativeAllocationReleaseAllowed(HANDLE process, const void* address) {
    if (NativeWriteAuthorized() || !address || !CurrentProcess(process)) return true;
    MEMORY_BASIC_INFORMATION memory{};
    if (VirtualQuery(address, &memory, sizeof(memory)) != sizeof(memory)) return false;
    if (memory.State == MEM_FREE || !memory.AllocationBase) return true;
    const void* allocation = memory.AllocationBase;
    uintptr_t cursor = reinterpret_cast<uintptr_t>(allocation);
    if (memory.BaseAddress != allocation && VirtualQuery(allocation, &memory, sizeof(memory)) != sizeof(memory)) return false;
    do {
        if (NativeWritesOverlap(memory.BaseAddress, memory.RegionSize)) return false;
        uintptr_t next = reinterpret_cast<uintptr_t>(memory.BaseAddress) + memory.RegionSize;
        if (next <= cursor) return false;
        cursor = next;
    } while (VirtualQuery(reinterpret_cast<const void*>(cursor), &memory, sizeof(memory)) == sizeof(memory)
        && memory.AllocationBase == allocation);
    return true;
}

bool lihuat::NativeMemoryInput(void* const* address, const size_t* length, const void*& value, size_t& bytes) {
    __try {
        if (!address || !length) return false;
        value = *address; bytes = *length; return true;
    } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) { return false; }
}
