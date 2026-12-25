#include "EntryMemory.h"
#include <algorithm>
#include <cstring>
#include "ClrSuspension.h"
#include "NativeMemoryOwnership.h"
#include "NativeWriteScope.h"

namespace lihuat {
bool Readable(const void* address, size_t size, bool executable) {
    NativeWriteScope nativeWrite;
    if (!nativeWrite) return false;
    MEMORY_BASIC_INFORMATION memory{};
    if (!address || !size || VirtualQuery(address, &memory, sizeof(memory)) != sizeof(memory)
        || memory.State != MEM_COMMIT || (memory.Protect & (PAGE_NOACCESS | PAGE_GUARD))) return false;
    uintptr_t start = reinterpret_cast<uintptr_t>(address);
    uintptr_t base = reinterpret_cast<uintptr_t>(memory.BaseAddress);
    if (start < base || size > memory.RegionSize || start - base > memory.RegionSize - size) return false;
    return !executable || (memory.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY));
}

bool TryCopy(const void* address, void* destination, size_t size) {
    NativeWriteScope nativeWrite;
    if (!nativeWrite) return false;
    SIZE_T copied = 0;
    return address && size && ReadProcessMemory(GetCurrentProcess(), address, destination, size, &copied) && copied == size;
}
bool TryRead(const uint8_t* address, int64_t& value) { return TryCopy(address, &value, sizeof(value)); }

bool EntryRoute::Matches(void* precode) const {
    if (entry != precode || !body) return false;
    for (size_t i = 0; i < count; ++i) {
        const Observation& value = observations[i];
        uint8_t bytes[sizeof(value.bytes)];
        if (!TryCopy(value.address, bytes, value.size) || memcmp(bytes, value.bytes, value.size) != 0) return false;
    }
    return true;
}

const uint8_t* EntryRoute::Observe(const void* address, size_t size, size_t writeSize) {
    if (count == MaxObservations || size > sizeof(observations[0].bytes)) return nullptr;
    Observation& value = observations[count];
    if (!TryCopy(address, value.bytes, size)) return nullptr;
    value.address = static_cast<const uint8_t*>(address);
    value.size = static_cast<uint8_t>(size);
    value.writeSize = static_cast<uint8_t>(writeSize ? writeSize : size);
    ++count;
    return value.bytes;
}

bool CodeEntry(void* precode, void**& slot, uint8_t*& body, EntryRoute* route, bool* pending) {
    if (pending) *pending = false;
    if (route && route->Matches(precode)) { slot = route->slot; body = route->body; return true; }
    if (route) { route->count = 0; route->body = nullptr; route->slot = nullptr; route->terminalSlot = nullptr; ++route->revision; }
    auto entry = static_cast<uint8_t*>(precode);
    if (!Readable(entry, 6, true)) return false;
    uint8_t direct[24];
    const uint8_t* entryBytes = route ? route->Observe(entry, 6) : TryCopy(entry, direct, 6) ? direct : nullptr;
    if (!entryBytes) return false;
    if (entryBytes[0] != 0xff || entryBytes[1] != 0x25) return false;
    int32_t displacement;
    memcpy(&displacement, entryBytes + 2, sizeof(displacement));
    slot = reinterpret_cast<void**>(entry + 6 + displacement);
    void** finalSlot = slot;
    if ((reinterpret_cast<uintptr_t>(slot) & 7) || !Readable(slot, sizeof(void*))) return false;
    if (route) {
        const uint8_t* bytes = route->Observe(slot, sizeof(void*));
        if (!bytes) return false;
        memcpy(&body, bytes, sizeof(body));
    } else if (!TryCopy(slot, &body, sizeof(body))) return false;
    if (body == entry + 6) { if (pending) *pending = true; return false; }
    for (size_t hop = 0; ; ++hop) {
        size_t readSize = Readable(body, 24, true) ? 24 : Readable(body, 16, true) ? 16 : 0;
        if (!readSize) break;
        const uint8_t* bodyBytes = route ? route->Observe(body, readSize, 16) : TryCopy(body, direct, readSize) ? direct : nullptr;
        if (!bodyBytes) return false;
        const uint8_t prefix[] = {0x48, 0x8b, 0x05};
        const uint8_t branch[] = {0x66, 0xff, 0x08, 0x74, 0x06, 0xff, 0x25};
        bool precodeThunk = readSize >= 20 && bodyBytes[0] == 0xff && bodyBytes[1] == 0x25 && bodyBytes[6] == 0x4c && bodyBytes[7] == 0x8b
            && bodyBytes[8] == 0x15 && bodyBytes[13] == 0xff && bodyBytes[14] == 0x25;
        bool stubPrecode = !precodeThunk && readSize >= 16 && bodyBytes[0] == 0x4c && bodyBytes[1] == 0x8b
            && bodyBytes[2] == 0x15 && bodyBytes[7] == 0xff && bodyBytes[8] == 0x25;
        bool countingThunk = readSize == 24 && memcmp(bodyBytes, prefix, 3) == 0 && memcmp(bodyBytes + 7, branch, 7) == 0
            && bodyBytes[18] == 0xff && bodyBytes[19] == 0x25;
        // ValueType interface/delegate methods expose a fixed CoreCLR unboxing stub (add rcx/rdx, 8; jmp unboxedPrecode).
        bool unboxPrefix = bodyBytes[0] == 0x48 && bodyBytes[1] == 0x83
            && (bodyBytes[2] == 0xc1 || bodyBytes[2] == 0xc2) && bodyBytes[3] == 0x08;
        bool unboxAbs64 = unboxPrefix && bodyBytes[4] == 0x48 && bodyBytes[5] == 0xb8
            && bodyBytes[14] == 0xff && bodyBytes[15] == 0xe0;
        bool unboxRel32 = unboxPrefix && bodyBytes[4] == 0xe9;
        bool unboxIndirect = unboxPrefix && bodyBytes[4] == 0xff && bodyBytes[5] == 0x25;
        if (!precodeThunk && !stubPrecode && !countingThunk && !unboxAbs64 && !unboxRel32 && !unboxIndirect) break;
        if (route && (precodeThunk || stubPrecode || countingThunk)) route->observations[route->count - 1].writeSize = 24;
        if (hop == EntryRoute::MaxHops) return false;
        if (unboxAbs64) {
            memcpy(&body, bodyBytes + 6, sizeof(body));
            if (!body) return false;
            continue;
        }
        if (unboxRel32) {
            int32_t relative;
            memcpy(&relative, bodyBytes + 5, sizeof(relative));
            body = body + 9 + relative;
            continue;
        }
        int32_t targetOffset;
        int instructionEnd = precodeThunk ? 6 : stubPrecode ? 13 : unboxIndirect ? 10 : 18;
        memcpy(&targetOffset, bodyBytes + instructionEnd - 4, sizeof(targetOffset));
        auto target = reinterpret_cast<void**>(body + instructionEnd + targetOffset);
        if ((reinterpret_cast<uintptr_t>(target) & 7) || !Readable(target, sizeof(void*))) return false;
        finalSlot = target;
        uint8_t* prestub = precodeThunk ? body + 6 : nullptr;
        if (route) {
            const uint8_t* bytes = route->Observe(target, sizeof(void*));
            if (!bytes) return false;
            memcpy(&body, bytes, sizeof(body));
        } else if (!TryCopy(target, &body, sizeof(body))) return false;
        if (body == prestub && prestub) { if (pending) *pending = true; return false; }
        if (stubPrecode && body != nullptr) {
            HMODULE coreclr = GetModuleHandleW(L"coreclr.dll");
            HMODULE targetMod = nullptr;
            if (coreclr && GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(body), &targetMod) && targetMod == coreclr) {
                if (pending) *pending = true;
                return false;
            }
        }
    }
    if (body == precode || (reinterpret_cast<uintptr_t>(body) & 7) || !Readable(body, 8, true)) return false;
    if (route) {
        if (!route->Observe(body, 8)) return false;
        route->entry = precode; route->slot = slot; route->terminalSlot = finalSlot; route->body = body;
    }
    return true;
}

bool Exchange(uint8_t* address, int64_t expected, int64_t desired) {
    if (!CodeWriteActive()) return false;
    return ExchangeUnpublished(address, address, expected, desired);
}

bool ExchangeUnpublished(uint8_t* address, uint8_t* writable, int64_t expected, int64_t desired) {
    NativeWriteScope nativeWrite;
    if (!nativeWrite) return false;
    if ((reinterpret_cast<uintptr_t>(address) & 7) || !Readable(address, 8, true)) return false;
    if (!writable || (reinterpret_cast<uintptr_t>(writable) & 7) || !Readable(writable, 8)) return false;
    PageProtectGuard pageLock;
    DWORD previous = 0, ignored = 0;
    if (!VirtualProtect(writable, 8, PAGE_EXECUTE_READWRITE, &previous)) return false;
    auto word = reinterpret_cast<volatile LONG64*>(writable);
    bool changed = InterlockedCompareExchange64(word, desired, expected) == expected;
    bool flushed = changed && FlushInstructionCache(GetCurrentProcess(), address, 8);
    if (flushed && VirtualProtect(writable, 8, previous, &ignored)) return true;
    if (changed) {
        InterlockedCompareExchange64(word, expected, desired);
        FlushInstructionCache(GetCurrentProcess(), address, 8);
    }
    VirtualProtect(writable, 8, previous, &ignored);
    return false;
}

bool WriteSlotAtomic(void** slot, void* expected, void* desired) {
    NativeWriteScope nativeWrite;
    if (!nativeWrite) return false;
    if (!slot || (reinterpret_cast<uintptr_t>(slot) & 7) || !Readable(slot, sizeof(void*))) return false;
    MEMORY_BASIC_INFORMATION memory{};
    if (VirtualQuery(slot, &memory, sizeof(memory)) != sizeof(memory)
        || memory.State != MEM_COMMIT || (memory.Protect & (PAGE_NOACCESS | PAGE_GUARD))) return false;
    if (memory.Protect & (PAGE_READWRITE | PAGE_EXECUTE_READWRITE)) {
        bool changed = InterlockedCompareExchangePointer(slot, desired, expected) == expected;
        if (changed && (memory.Protect & PAGE_EXECUTE_READWRITE))
            FlushInstructionCache(GetCurrentProcess(), slot, sizeof(void*));
        return changed;
    }
    PageProtectGuard pageLock;
    DWORD previous = 0, ignored = 0;
    DWORD rwProtect = (memory.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_WRITECOPY))
        ? PAGE_EXECUTE_READWRITE : PAGE_READWRITE;
    if (!VirtualProtect(slot, sizeof(void*), rwProtect, &previous)) return false;
    bool changed = InterlockedCompareExchangePointer(slot, desired, expected) == expected;
    if (changed && rwProtect == PAGE_EXECUTE_READWRITE)
        FlushInstructionCache(GetCurrentProcess(), slot, sizeof(void*));
    VirtualProtect(slot, sizeof(void*), previous, &ignored);
    return changed;
}

namespace {
constexpr uintptr_t RelayArenaSize = 0x10000;
constexpr size_t RelaySlotsPerArena = RelayArenaSize / sizeof(void*);
struct RelayArena {
    void** base = nullptr;
    size_t used = 0;
};
SRWLOCK relayLock = SRWLOCK_INIT;
RelayArena relayArenas[MaxRelayArenas]{};
size_t relayArenaCount = 0;

bool WriteRelaySlotLocked(void** slot, void* destination) {
    void* page = reinterpret_cast<void*>(reinterpret_cast<uintptr_t>(slot) & ~static_cast<uintptr_t>(0xFFF));
    PageProtectGuard pageLock;
    DWORD previous = 0, ignored = 0;
    if (!VirtualProtect(page, 0x1000, PAGE_READWRITE, &previous)) return false;
    InterlockedExchangePointer(slot, destination);
    bool restored = VirtualProtect(page, 0x1000, PAGE_READONLY, &ignored) != FALSE;
    return restored;
}

void** AllocateNewRelayArenaLocked() {
    if (relayArenaCount >= MaxRelayArenas) return nullptr;
    constexpr uintptr_t limit = 0x80000000;
    for (uintptr_t cursor = RelayArenaSize; cursor < limit;) {
        MEMORY_BASIC_INFORMATION memory{};
        if (!VirtualQuery(reinterpret_cast<void*>(cursor), &memory, sizeof(memory))) break;
        uintptr_t end = reinterpret_cast<uintptr_t>(memory.BaseAddress) + memory.RegionSize;
        if (end <= cursor) break;
        if (memory.State == MEM_FREE) {
            uintptr_t first = (cursor + RelayArenaSize - 1) & ~(RelayArenaSize - 1);
            if (first < limit && end - first >= RelayArenaSize) {
                auto allocated = static_cast<void**>(VirtualAlloc(reinterpret_cast<void*>(first), RelayArenaSize,
                    MEM_RESERVE | MEM_COMMIT, PAGE_READONLY));
                if (allocated) {
                    OwnRelayArena(allocated, RelayArenaSize);
                    relayArenas[relayArenaCount] = {allocated, 0};
                    ++relayArenaCount;
                    return allocated;
                }
            }
        }
        cursor = end;
    }
    return nullptr;
}
}

void** AllocateRelay(void* destination) {
    NativeWriteScope nativeWrite;
    if (!nativeWrite) return nullptr;
    AcquireSRWLockExclusive(&relayLock);
    if (relayArenaCount == 0 || relayArenas[relayArenaCount - 1].used >= RelaySlotsPerArena) {
        if (!AllocateNewRelayArenaLocked()) {
            ReleaseSRWLockExclusive(&relayLock);
            return nullptr;
        }
    }
    // A caller can already have fetched the jump before removal. Slots are never reused,
    // and multi-arena growth supports up to 64 * 8,192 = 524,288 slots below 2 GB.
    RelayArena& current = relayArenas[relayArenaCount - 1];
    void** slot = current.base + current.used;
    if (!WriteRelaySlotLocked(slot, destination)) {
        ReleaseSRWLockExclusive(&relayLock);
        return nullptr;
    }
    ++current.used;
    ReleaseSRWLockExclusive(&relayLock);
    return slot;
}

bool UpdateRelay(void** relay, void* destination) {
    if (!relay) return false;
    NativeWriteScope nativeWrite;
    if (!nativeWrite) return false;
    AcquireSRWLockExclusive(&relayLock);
    bool valid = false;
    for (size_t i = 0; i < relayArenaCount; ++i) {
        const RelayArena& arena = relayArenas[i];
        if (arena.base != nullptr && relay >= arena.base
            && static_cast<size_t>(relay - arena.base) < arena.used) {
            valid = true;
            break;
        }
    }
    bool ok = valid && WriteRelaySlotLocked(relay, destination);
    ReleaseSRWLockExclusive(&relayLock);
    return ok;
}

int64_t Branch(void** relay) {
    uint8_t code[8] = {0xff, 0x24, 0x25, 0, 0, 0, 0, 0x90};
    uint32_t address = static_cast<uint32_t>(reinterpret_cast<uintptr_t>(relay));
    memcpy(code + 3, &address, sizeof(address));
    int64_t result;
    memcpy(&result, code, sizeof(result));
    return result;
}

size_t FindVTableSlots(void* methodTable, const void* const* targets, size_t targetCount, void*** outSlots, size_t maxSlots) {
    if (!methodTable || !targets || !targetCount || !outSlots || !maxSlots) return 0;
    uintptr_t mtAddress = reinterpret_cast<uintptr_t>(methodTable);
    if (mtAddress < 0x10000 || (mtAddress & 7)) return 0;
    const auto* mt = static_cast<const uint8_t*>(methodTable);
    uint16_t numVirtuals = 0;
    if (!TryCopy(mt + 0x0C, &numVirtuals, sizeof(numVirtuals)) || numVirtuals == 0 || numVirtuals > 4096) return 0;
    const size_t chunkCount = (static_cast<size_t>(numVirtuals) + 7) / 8;
    size_t found = 0;
    void** chunkBatch[64]{};
    for (size_t baseChunk = 0; baseChunk < chunkCount && found < maxSlots; baseChunk += 64) {
        const size_t batch = std::min<size_t>(64, chunkCount - baseChunk);
        if (!TryCopy(mt + 0x40 + baseChunk * sizeof(void*), chunkBatch, batch * sizeof(void*))) break;
        for (size_t b = 0; b < batch && found < maxSlots; ++b) {
            void** chunkPtr = chunkBatch[b];
            uintptr_t chunkAddr = reinterpret_cast<uintptr_t>(chunkPtr);
            if (chunkAddr < 0x10000 || (chunkAddr & 7)) continue;
            const size_t chunkIndex = baseChunk + b;
            const size_t slotsInChunk = std::min<size_t>(8, static_cast<size_t>(numVirtuals) - chunkIndex * 8);
            void* values[8]{};
            if (!TryCopy(chunkPtr, values, slotsInChunk * sizeof(void*))) continue;
            for (size_t s = 0; s < slotsInChunk && found < maxSlots; ++s) {
                void* candidate = values[s];
                if (!candidate) continue;
                bool matched = false;
                for (size_t t = 0; t < targetCount; ++t) {
                    if (targets[t] && candidate == targets[t]) { matched = true; break; }
                }
                if (!matched) continue;
                void** slotPtr = chunkPtr + s;
                bool duplicate = false;
                for (size_t k = 0; k < found; ++k) {
                    if (outSlots[k] == slotPtr) { duplicate = true; break; }
                }
                if (!duplicate) outSlots[found++] = slotPtr;
            }
        }
    }
    return found;
}
}
