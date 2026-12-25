#include <windows.h>
#include <cstdint>
#include <cstring>
#include <vector>
#include "ClrSuspension.h"
#include "NativeAuthority.h"
#include "NativeMemoryOwnership.h"
#include "NativeWriteScope.h"

namespace {
struct Region { void* address; size_t length; DWORD protection; bool changed = false; };
bool Copy(void* destination, const void* source, size_t length) {
    __try { memmove(destination, source, length); return true; }
    __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) { return false; }
}
bool WriteAtomicAligned64(void* target, const void* expectedBytes, const void* source, size_t length) {
    __try {
        auto word = reinterpret_cast<volatile LONG64*>(target);
        LONG64 expected = 0;
        memcpy(&expected, expectedBytes, sizeof(expected));
        LONG64 desired = expected;
        memcpy(&desired, source, length);
        return InterlockedCompareExchange64(word, desired, expected) == expected;
    } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) { return false; }
}
bool Restore(std::vector<Region>& regions) {
    bool success = true;
    for (auto entry = regions.rbegin(); entry != regions.rend(); ++entry) {
        if (!entry->changed) continue;
        DWORD previous = 0;
        if (VirtualProtect(entry->address, entry->length, entry->protection, &previous)) entry->changed = false;
        else success = false;
    }
    return success;
}
bool IsExecutableProtect(DWORD protect) noexcept {
    return (protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)) != 0;
}
bool QueryRegions(uintptr_t begin, uintptr_t end, std::vector<Region>& regions, bool& anyExecutable) {
    regions.clear();
    uintptr_t cursor = begin;
    while (cursor < end) {
        MEMORY_BASIC_INFORMATION memory{};
        if (VirtualQuery(reinterpret_cast<void*>(cursor), &memory, sizeof(memory)) != sizeof(memory)
            || memory.State != MEM_COMMIT || (memory.Protect & (PAGE_NOACCESS | PAGE_GUARD))) return false;
        uintptr_t limit = reinterpret_cast<uintptr_t>(memory.BaseAddress) + memory.RegionSize;
        if (limit <= cursor) return false;
        size_t bytes = (limit < end ? limit : end) - cursor;
        if (IsExecutableProtect(memory.Protect)) anyExecutable = true;
        regions.push_back({reinterpret_cast<void*>(cursor), bytes, memory.Protect});
        cursor += bytes;
    }
    return !regions.empty();
}
}

extern "C" __declspec(dllexport) int __cdecl LihuatNative_PatchBytes(uint64_t authority, void* target,
    const void* source, size_t length, void* backup, size_t backupLength, int executable) {
    if (!lihuat::Authorized(authority)) return -10;
    if (!length) return 1;
    uintptr_t begin = reinterpret_cast<uintptr_t>(target);
    if (!begin || !source || length > UINTPTR_MAX - begin) return -11;
    bool save = backup && backupLength >= length;
    if (!lihuat::NativeWriteAuthorized() && (lihuat::NativeWritesOverlap(target, length)
        || (save && lihuat::NativeWritesOverlap(backup, length)))) return -12;
    lihuat::NativeWriteScope writing;
    if (!writing) return -13;
    try {
        const uintptr_t end = begin + length;
        const bool alignedSingleQword = length <= 8 && (begin & 7) == 0;
        std::vector<Region> regions;
        std::vector<uint8_t> original(length);

        // Lock-order invariant: OptionalCodeWrite (STW) ALWAYS precedes PageProtectGuard (leaf lock).
        // Estimate whether STW is needed before locking, then capture authoritative regions, page
        // protections, and original bytes strictly INSIDE the locks so concurrent writers never race
        // on stale backup bytes or stale page protections.
        bool forceStw = executable != 0 && !alignedSingleQword;
        if (!forceStw && !alignedSingleQword) {
            bool probeExec = false;
            if (!QueryRegions(begin, end, regions, probeExec)) return -14;
            if (probeExec) forceStw = true;
        }

        for (int pass = 0; pass < 2; ++pass) {
            struct OptionalCodeWrite {
                bool active = false;
                explicit OptionalCodeWrite(bool needed) : active(needed && lihuat::BeginCodeWrite()) {}
                ~OptionalCodeWrite() { if (active) lihuat::EndCodeWrite(); }
                OptionalCodeWrite(const OptionalCodeWrite&) = delete;
                OptionalCodeWrite& operator=(const OptionalCodeWrite&) = delete;
            };
            OptionalCodeWrite stw(forceStw);
            if (forceStw && !stw.active) return -9;

            lihuat::PageProtectGuard pageLock;
            bool anyExecutable = executable != 0;
            if (!QueryRegions(begin, end, regions, anyExecutable)) return -14;

            const bool atomicSingleQword = anyExecutable && alignedSingleQword;
            const bool needsStw = anyExecutable && !atomicSingleQword;
            if (needsStw && !stw.active) {
                // Page became executable between pre-flight and lock acquisition; release leaf lock
                // and retry once with STW held to preserve lock ordering.
                forceStw = true;
                continue;
            }

            // Capture authoritative pre-write original bytes under PageProtectGuard (and STW if needed).
            if (!Copy(original.data(), target, length)) return -14;
            uint64_t originalQword = 0;
            if (atomicSingleQword && !Copy(&originalQword, target, sizeof(originalQword))) return -14;
            if (save && !Copy(backup, original.data(), length)) return -15;

            for (auto& region : regions) {
                DWORD previous = 0;
                bool code = anyExecutable || IsExecutableProtect(region.protection);
                if (!VirtualProtect(region.address, region.length, code ? PAGE_EXECUTE_READWRITE : PAGE_READWRITE, &previous)) {
                    Restore(regions); return -16;
                }
                region.changed = true;
            }

            bool targetMutated = false;
            bool copied = false;
            if (atomicSingleQword) {
                copied = WriteAtomicAligned64(target, &originalQword, source, length);
                targetMutated = copied;
            } else {
                copied = Copy(target, source, length);
                targetMutated = true;
            }
            bool flushed = copied && (!anyExecutable || FlushInstructionCache(GetCurrentProcess(), target, length));
            if (!copied || !flushed) {
                if (targetMutated) {
                    if (atomicSingleQword) {
                        auto word = reinterpret_cast<volatile LONG64*>(target);
                        InterlockedExchange64(word, static_cast<LONG64>(originalQword));
                    } else {
                        Copy(target, original.data(), length);
                    }
                    if (anyExecutable) FlushInstructionCache(GetCurrentProcess(), target, length);
                }
                Restore(regions);
                return -17;
            }
            return Restore(regions) ? 1 : -18;
        }
        return -17;
    } catch (...) { return -19; }
}
