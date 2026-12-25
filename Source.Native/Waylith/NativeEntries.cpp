#include "HighMechanisms.h"
#include "EntryMemory.h"
#include "EntryWriteIndex.h"
#include "NativeWriteSnapshot.h"
#include "ClrCompilation.h"
#include "ClrInlining.h"
#include "ClrJitSlot.h"
#include "ClrSuspension.h"
#include "NativeAuthority.h"
#include "NativeAuditTotals.h"
#include "NativeMemoryOwnership.h"
#include "GenericBodies.h"
#include "GenerationAdmission.h"
#include "ClrProfilerRequests.h"
#include "NativeMethodGates.h"
#include "NativeWriteScope.h"
#include <cor.h>
#include "ClrProfilerInterfaces.h"
#include "../ThirdParty/MinHook/src/hde/hde64.h"
#include <intrin.h>

namespace lihuat { ICorProfilerInfo10* AcquireProfilerInformation(); }
#include <memory>
#include <unordered_map>
#include <vector>
#include <algorithm>
#include <atomic>

namespace {
constexpr uint8_t MaxControlWords = 4; // Up to 32 bytes of record.control verified & protected
struct Site { uint8_t* address; int64_t original; };
struct VTableSlot { void** slot; void* expected; };
struct Record {
    uint64_t generation;
    void* precode;
    uint8_t* control;
    int64_t controlBytes[MaxControlWords]{};
    uint8_t controlWords = 0;
    int64_t installed;
    void** relay;
    void* pendingPrestub = nullptr;
    uint32_t publications = 0;
    uint32_t failure = 0;
    std::vector<Site> sites;
    std::vector<VTableSlot> vtableSlots;
    // The managed registry retains each metadata method and its loader allocator until removal.
    lihuat::EntryRoute route;
};
struct Snapshot { uint32_t state, publications, sites, intact; void* current; void* control; };
struct BatchRegisterItem {
    void* key;
    void* precode;
    uint8_t* previous;
    int64_t expected;
    uint8_t* control;
    int32_t result;
    int32_t reserved;
};
struct BatchRetainItem {
    void* key;
    uint8_t* address;
    int64_t expected;
    int32_t result;
    int32_t reserved;
};
struct BatchVTableItem {
    void* key;
    void* methodTable;
    uint32_t found;
    uint32_t reserved;
};
struct HijackReport {
    void* key;
    void* slotAddress;
    void* expectedTarget;
    void* hijackerAddress;
    uint32_t kind;
    uint32_t repaired;
};
static_assert(sizeof(BatchRegisterItem) == 48, "BatchRegisterItem ABI mismatch");
static_assert(sizeof(BatchRetainItem) == 32, "BatchRetainItem ABI mismatch");
static_assert(sizeof(BatchVTableItem) == 24, "BatchVTableItem ABI mismatch");
static_assert(sizeof(HijackReport) == 40, "HijackReport ABI mismatch");
constexpr size_t InitialRecords = 4096, InitialSites = 16;
SRWLOCK registryLock = SRWLOCK_INIT;
std::unordered_map<void*, std::unique_ptr<Record>> registry;
std::atomic<uint32_t> activeEntries{0};
std::atomic<uint64_t> staleCompilations{0};
std::atomic<uint64_t> nextGeneration{0};
lihuat::EntryWriteIndex writeEntries;
lihuat::NativeWriteSnapshot writeSnapshot;
thread_local void* publishing = nullptr;
struct Exclusive {
    Exclusive() { AcquireSRWLockExclusive(&registryLock); }
    ~Exclusive() { ReleaseSRWLockExclusive(&registryLock); }
};
struct Shared {
    Shared() { AcquireSRWLockShared(&registryLock); }
    ~Shared() { ReleaseSRWLockShared(&registryLock); }
};

size_t QueryProfilerControlBytesWith(ICorProfilerInfo10* prof, const uint8_t* control) {
    if (!prof || !control) return 0;
    COR_PRF_CODE_INFO pieces[4]{};
    ULONG32 pieceCount = 0;
    size_t bounded = 0;
    const uintptr_t addr = reinterpret_cast<uintptr_t>(control);
    if (SUCCEEDED(prof->GetCodeInfo4(static_cast<UINT_PTR>(addr), 4, &pieceCount, pieces)) && pieceCount > 0) {
        const ULONG32 count = std::min<ULONG32>(pieceCount, 4);
        for (ULONG32 i = 0; i < count; ++i) {
            const uintptr_t start = static_cast<uintptr_t>(pieces[i].startAddress);
            const size_t size = static_cast<size_t>(pieces[i].size);
            if (start && size && addr >= start && addr - start < size) {
                bounded = size - (addr - start);
                break;
            }
        }
    }
    return bounded;
}

size_t QueryProfilerControlBytes(const uint8_t* control) {
    if (!control || lihuat::CodeWriteActive()) return 0;
    ICorProfilerInfo10* prof = lihuat::AcquireProfilerInformation();
    if (!prof) return 0;
    size_t bounded = QueryProfilerControlBytesWith(prof, control);
    prof->Release();
    return bounded;
}

size_t DecodeBoundedControlBytes(const uint8_t* control, size_t maxReadable) {
    constexpr size_t MaxBytes = static_cast<size_t>(MaxControlWords) * sizeof(int64_t);
    const size_t limit = std::min<size_t>(maxReadable, MaxBytes);
    uint8_t buf[MaxBytes + 16]{};
    const size_t fetchLen = lihuat::Readable(control, limit + 15, true) ? (limit + 15) : limit;
    if (!lihuat::TryCopy(control, buf, fetchLen)) return 0;

    // Walk instructions up to MaxBytes, stopping immediately at inter-method padding (0xCC) or
    // unconditional control-flow terminators (ret/jmp/ud2) so short functions NEVER include
    // adjacent method bytes in their snapshot or repair range.
    size_t offset = 0;
    while (offset < limit) {
        if (buf[offset] == 0xCC) break;
        hde64s ins{};
        unsigned size = hde64_disasm(buf + offset, &ins);
        if (!size || (ins.flags & F_ERROR) || offset + size > fetchLen) break;
        offset += size;
        bool terminator = ins.opcode == 0xC3 || ins.opcode == 0xC2 || ins.opcode == 0xCB || ins.opcode == 0xCA
            || ins.opcode == 0xE9 || ins.opcode == 0xEB
            || (ins.opcode == 0xFF && ins.modrm_reg == 4)
            || (ins.opcode == 0x0F && ins.opcode2 == 0x0B); // ud2
        if (terminator) break;
    }
    return offset;
}

uint8_t SnapshotControl(const uint8_t* control, int64_t outWords[MaxControlWords], size_t knownCodeBytes = 0) {
    for (uint8_t i = 0; i < MaxControlWords; ++i) outWords[i] = 0;
    if (!lihuat::Readable(control, 8, true)) return 0;

    constexpr size_t MaxBytes = static_cast<size_t>(MaxControlWords) * sizeof(int64_t);
    size_t maxReadable = 8;
    for (size_t probe = MaxBytes; probe > 8; probe -= 8) {
        if (lihuat::Readable(control, probe, true)) { maxReadable = probe; break; }
    }

    // Prefer exact CoreCLR JIT compiled hot-body size pre-queried via ICorProfilerInfo10::GetCodeInfo4
    // BEFORE entering STW (CodeWriteScope). Fall back to hde64 instruction-boundary decode when profiler
    // code info is unavailable. Never call ICorProfilerInfo::GetCodeInfo4 while runtime is suspended.
    size_t safeBytes = knownCodeBytes;
    if (safeBytes == 0 && !lihuat::CodeWriteActive())
        safeBytes = QueryProfilerControlBytes(control);
    if (safeBytes > 0) {
        safeBytes = std::min<size_t>(safeBytes, maxReadable);
    } else {
        safeBytes = std::min<size_t>(DecodeBoundedControlBytes(control, maxReadable), maxReadable);
    }

    uint8_t words = static_cast<uint8_t>(std::min<size_t>(safeBytes / sizeof(int64_t), MaxControlWords));
    if (words == 0) words = 1; // RegisterLocked & ClrInlining::Allocate guarantee >= 8B aligned control entry
    if (!lihuat::TryCopy(control, outWords, static_cast<size_t>(words) * sizeof(int64_t))) return 0;
    return words;
}

bool RouteRangesEqual(const lihuat::EntryRoute& a, const lihuat::EntryRoute& b) {
    if (a.count != b.count) return false;
    for (size_t i = 0; i < a.count; ++i) {
        if (a.observations[i].address != b.observations[i].address
            || a.observations[i].writeSize != b.observations[i].writeSize)
            return false;
    }
    return true;
}

void IndexWrites() {
    size_t capacity = registry.size() * 5;
    for (const auto& pair : registry)
        capacity += pair.second->route.count + pair.second->sites.size() + pair.second->vtableSlots.size();
    auto previous = writeEntries.Reserve(capacity);
    writeEntries.Clear();
    for (const auto& pair : registry) {
        const Record& record = *pair.second;
        writeEntries.Add(&record, sizeof(record));
        writeEntries.Add(record.sites.data(), record.sites.capacity() * sizeof(Site));
        writeEntries.Add(record.precode, 16);
        writeEntries.Add(record.control, static_cast<size_t>(std::max<uint8_t>(record.controlWords, 1)) * sizeof(int64_t));
        writeEntries.Add(record.relay, sizeof(void*));
        for (size_t i = 0; i < record.route.count; ++i) {
            const auto& observation = record.route.observations[i];
            writeEntries.Add(observation.address, observation.writeSize);
        }
        for (const Site& site : record.sites) writeEntries.Add(site.address, 16);
        for (const VTableSlot& vt : record.vtableSlots) writeEntries.Add(vt.slot, sizeof(void*));
    }
    writeEntries.Seal();
    writeSnapshot.Publish(writeEntries);
}

bool IsOwnedCodeAddress(const Record& record, const void* address) {
    if (!address) return false;
    if (address == record.control) return true;
    for (const Site& site : record.sites) {
        if (site.address == address) return true;
    }
    return false;
}

bool IsOwnedCodeAddressRaw(const uint8_t* control, const Site* sites, size_t siteCount, const void* address) noexcept {
    if (!address) return false;
    if (address == control) return true;
    for (size_t i = 0; i < siteCount; ++i) {
        if (sites[i].address == address) return true;
    }
    return false;
}

bool IsKnownVTableValue(const Record& record, const VTableSlot& vt, const void* value) {
    return value == vt.expected || value == record.precode || IsOwnedCodeAddress(record, value);
}

bool IsLegitimateCoreClrVTableStub(const Record& record, void* candidate) {
    if (!candidate) return false;
    void** stubSlot = nullptr;
    uint8_t* stubBody = nullptr;
    bool stubPending = false;
    bool stubResolved = lihuat::CodeEntry(candidate, stubSlot, stubBody, nullptr, &stubPending);
    if (stubPending || (stubResolved && IsOwnedCodeAddress(record, stubBody))) return true;

    uint8_t bytes[24]{};
    if (!lihuat::Readable(candidate, sizeof(bytes), true) || !lihuat::TryCopy(candidate, bytes, sizeof(bytes)))
        return false;
    const auto* pc = static_cast<const uint8_t*>(candidate);

    // CoreCLR TieredCompilation CallCountingStub (24 bytes):
    // 48 8B 05 <disp32>; 66 FF 08; 74 06; FF 25 <targetDisp32>; FF 25 <thresholdDisp32>
    const uint8_t countingPrefix[] = {0x48, 0x8b, 0x05};
    const uint8_t countingBranch[] = {0x66, 0xff, 0x08, 0x74, 0x06, 0xff, 0x25};
    if (memcmp(bytes, countingPrefix, sizeof(countingPrefix)) == 0
        && memcmp(bytes + 7, countingBranch, sizeof(countingBranch)) == 0
        && bytes[18] == 0xff && bytes[19] == 0x25) {
        int32_t targetDisp = 0;
        memcpy(&targetDisp, bytes + 14, sizeof(targetDisp));
        const void* targetSlot = pc + 18 + targetDisp;
        void* target = nullptr;
        if ((reinterpret_cast<uintptr_t>(targetSlot) & 7) == 0 && lihuat::TryCopy(targetSlot, &target, sizeof(target))) {
            if (target == record.precode || IsOwnedCodeAddress(record, target)) return true;
            void** nestedSlot = nullptr;
            uint8_t* nestedBody = nullptr;
            bool nestedPending = false;
            if (lihuat::CodeEntry(target, nestedSlot, nestedBody, nullptr, &nestedPending)
                && IsOwnedCodeAddress(record, nestedBody))
                return true;
            if (nestedPending) return true;
        }
        return false;
    }

    // CoreCLR StubPrecode (4C 8B 15 <mdDisp32>; FF 25 <targetDisp32>): accept only if target is owned or inside coreclr.dll.
    if (bytes[0] == 0x4c && bytes[1] == 0x8b && bytes[2] == 0x15 && bytes[7] == 0xff && bytes[8] == 0x25) {
        int32_t targetDisp = 0;
        memcpy(&targetDisp, bytes + 9, sizeof(targetDisp));
        const void* targetSlot = pc + 13 + targetDisp;
        void* target = nullptr;
        if ((reinterpret_cast<uintptr_t>(targetSlot) & 7) == 0 && lihuat::TryCopy(targetSlot, &target, sizeof(target))) {
            if (target == record.precode || IsOwnedCodeAddress(record, target)) return true;
            HMODULE coreclr = GetModuleHandleW(L"coreclr.dll");
            HMODULE targetMod = nullptr;
            if (coreclr && GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(target), &targetMod) && targetMod == coreclr)
                return true;
        }
    }
    return false;
}

// Plain POD helper wrapped in zero-cost x64 SEH __try/__except (no C++ objects with destructors on stack)
// so fast read-only probing uses zero syscalls on the happy path and never crashes if a dynamic/collectible
// method or page is unexpectedly unmapped concurrently.
void InspectRecordRawSafe(
    void* const* relay,
    const uint8_t* control,
    const int64_t* controlBytes,
    uint8_t controlWords,
    const Site* sites,
    size_t siteCount,
    int64_t installed,
    const uint8_t* precode,
    uint32_t expectedPrecode4,
    uint16_t expectedPrecode2,
    bool hasPrecodeObs,
    void** termSlot,
    void** rootSlot,
    void* expectedRoot,
    bool hasRootObs,
    void* knownPending,
    const VTableSlot* vtSlots,
    size_t vtCount,
    bool* needsPointerRepair,
    bool* needsCodeRepair) noexcept
{
    __try {
        void* relayTarget = *reinterpret_cast<void* const volatile*>(relay);
        if (relayTarget != control) *needsPointerRepair = true;

        const volatile int64_t* ctrlWords = reinterpret_cast<const volatile int64_t*>(control);
        for (uint8_t w = 0; w < controlWords; ++w) {
            if (ctrlWords[w] != controlBytes[w]) {
                *needsCodeRepair = true;
                break;
            }
        }

        for (size_t i = 0; i < siteCount; ++i) {
            if (*reinterpret_cast<const volatile int64_t*>(sites[i].address) != installed) {
                *needsCodeRepair = true;
                break;
            }
        }

        if (hasPrecodeObs) {
            const volatile uint8_t* precodeBytes = precode;
            uint32_t head4 = *reinterpret_cast<const volatile uint32_t*>(precodeBytes);
            uint16_t tail2 = *reinterpret_cast<const volatile uint16_t*>(precodeBytes + 4);
            if (head4 != expectedPrecode4 || tail2 != expectedPrecode2) *needsPointerRepair = true;
        }

        const void* prestub = precode + 6;
        if (termSlot) {
            void* termVal = *reinterpret_cast<void* const volatile*>(termSlot);
            bool termOk = termVal == prestub
                || (knownPending != nullptr && termVal == knownPending)
                || IsOwnedCodeAddressRaw(control, sites, siteCount, termVal);
            if (!termOk) {
                *needsPointerRepair = true;
            } else if (rootSlot && rootSlot != termSlot) {
                void* rootVal = *reinterpret_cast<void* const volatile*>(rootSlot);
                bool rootOk = rootVal == prestub
                    || (knownPending != nullptr && rootVal == knownPending)
                    || IsOwnedCodeAddressRaw(control, sites, siteCount, rootVal);
                if (!rootOk) {
                    if (!hasRootObs || rootVal != expectedRoot) *needsPointerRepair = true;
                }
            }
        } else {
            *needsPointerRepair = true;
        }

        for (size_t i = 0; i < vtCount; ++i) {
            void* vtVal = *reinterpret_cast<void* const volatile*>(vtSlots[i].slot);
            if (vtVal != nullptr && vtVal != vtSlots[i].expected && vtVal != precode
                && !IsOwnedCodeAddressRaw(control, sites, siteCount, vtVal)) {
                *needsPointerRepair = true;
                break;
            }
        }
    } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
        *needsPointerRepair = true;
    }
}

void InspectRecord(const Record& record, bool& needsPointerRepair, bool& needsCodeRepair) {
    bool hasPrecodeObs = record.route.count >= 1 && record.route.observations[0].size >= 6;
    uint32_t expected4 = 0;
    uint16_t expected2 = 0;
    if (hasPrecodeObs) {
        memcpy(&expected4, record.route.observations[0].bytes, sizeof(expected4));
        memcpy(&expected2, record.route.observations[0].bytes + 4, sizeof(expected2));
    }
    bool hasRootObs = record.route.count >= 2 && record.route.observations[1].size == sizeof(void*);
    void* expectedRoot = nullptr;
    if (hasRootObs) memcpy(&expectedRoot, record.route.observations[1].bytes, sizeof(expectedRoot));
    void** termSlot = record.route.terminalSlot ? record.route.terminalSlot : record.route.slot;
    InspectRecordRawSafe(
        record.relay,
        record.control,
        record.controlBytes,
        record.controlWords,
        record.sites.data(),
        record.sites.size(),
        record.installed,
        static_cast<const uint8_t*>(record.precode),
        expected4,
        expected2,
        hasPrecodeObs,
        termSlot,
        record.route.slot,
        expectedRoot,
        hasRootObs,
        record.pendingPrestub,
        record.vtableSlots.data(),
        record.vtableSlots.size(),
        &needsPointerRepair,
        &needsCodeRepair);
}

uint32_t State(const Record& record, uint8_t*& current) {
    void** slot;
    bool resolved = lihuat::CodeEntry(record.precode, slot, current);
    if (record.failure) return record.failure;
    if (!resolved) return 6;
    bool owned = current == record.control;
    int64_t observedControl[MaxControlWords]{};
    void* relayTarget = nullptr;
    size_t ctrlSize = static_cast<size_t>(record.controlWords) * sizeof(int64_t);
    if (!record.controlWords || !lihuat::Readable(record.control, ctrlSize, true)
        || !lihuat::TryCopy(record.control, observedControl, ctrlSize)
        || memcmp(observedControl, record.controlBytes, ctrlSize) != 0
        || !lihuat::TryCopy(record.relay, &relayTarget, sizeof(relayTarget)) || relayTarget != record.control) return 5;
    int64_t value = 0;
    for (const Site& site : record.sites) {
        if (!lihuat::Readable(site.address, 8, true) || !lihuat::TryRead(site.address, value) || value != record.installed) return 4;
        owned |= current == site.address;
    }
    return owned ? 2 : 3;
}
bool Intact(const Record& record) { uint8_t* current = nullptr; return State(record, current) == 2; }

bool Restore(const Record& record) {
    size_t changed = 0;
    for (; changed < record.sites.size(); ++changed) {
        const Site& site = record.sites[changed];
        if (!lihuat::Exchange(site.address, record.installed, site.original)) break;
    }
    if (changed == record.sites.size()) return true;
    while (changed) {
        const Site& site = record.sites[--changed];
        lihuat::Exchange(site.address, site.original, record.installed);
    }
    return false;
}

int RegisterLocked(void* key, void* precode, uint8_t* previous, int64_t expected, uint8_t* control, size_t knownCodeBytes) {
    void** slot; uint8_t* current;
    if (!key || registry.count(key)) return -1;
    if (!lihuat::CodeEntry(precode, slot, current) || current != control || previous == control) return -2;
    if ((reinterpret_cast<uintptr_t>(previous) & 7) || !lihuat::Readable(previous, 8, true)) return -3;
    int64_t observed;
    if (!lihuat::TryRead(previous, observed) || observed != expected) return -4;
    try {
        auto record = std::make_unique<Record>();
        if (!lihuat::CodeEntry(precode, slot, current, &record->route) || current != control) return -2;
        record->generation = nextGeneration.fetch_add(1, std::memory_order_release) + 1;
        record->precode = precode; record->control = control;
        record->controlWords = SnapshotControl(control, record->controlBytes, knownCodeBytes);
        if (record->controlWords == 0) return -4;
        record->sites.reserve(InitialSites);
        record->sites.push_back({previous, expected});
        record->relay = lihuat::AllocateRelay(control);
        if (!record->relay) return 0;
        record->installed = lihuat::Branch(record->relay);
        Record* value = record.get();
        registry.emplace(key, std::move(record));
        if (!lihuat::Exchange(previous, expected, value->installed)) { registry.erase(key); return 0; }
        activeEntries.store(static_cast<uint32_t>(registry.size()), std::memory_order_release);
        value->publications = 1;
        return 1;
    } catch (...) { return 0; }
}

int RetainLocked(void* key, uint8_t* address, int64_t expected, bool& mutated, bool& reallocated) {
    auto found = registry.find(key);
    if (found == registry.end()) return -1;
    if (!Intact(*found->second)) return -2;
    Record& record = *found->second;
    if (address == record.control) return 1;
    for (const Site& site : record.sites) if (site.address == address) return 1;
    if (reinterpret_cast<uintptr_t>(address) & 7) return -4;
    if (!lihuat::Readable(address, 8, true)) return -5;
    int64_t observed;
    if (!lihuat::TryRead(address, observed) || observed != expected) return -6;
    try {
        const Site* storage = record.sites.data();
        record.sites.reserve(record.sites.size() + 1);
        if (storage != record.sites.data()) reallocated = true;
        if (!lihuat::Exchange(address, expected, record.installed)) return -7;
        record.sites.push_back({address, expected});
        mutated = true;
        return 1;
    } catch (...) { return -8; }
}
}

#define API extern "C" __declspec(dllexport)
API int __cdecl LihuatNative_Publication(uint64_t authority, void* key, void** prior) {
    if (!lihuat::Authorized(authority)) return -10;
    if (!prior) return 0;
    *prior = publishing; publishing = key; return 1;
}
API int __cdecl LihuatNative_ObserveCompilations(uint64_t authority, void* continuation) {
    if (!lihuat::Authorized(authority)) return -10;
    return lihuat::InstallCompilationObserver(continuation) ? 1 : 0;
}
API uint64_t __cdecl LihuatNative_CompilationNotifications(uint64_t authority) {
    if (!lihuat::Authorized(authority)) return 0;
    return lihuat::CompilationNotifications();
}
API void* __cdecl LihuatNative_Code(uint64_t authority, void* precode) {
    if (!lihuat::Authorized(authority)) return nullptr;
    void** slot; uint8_t* code;
    bool pending;
    if (lihuat::CodeEntry(precode, slot, code, nullptr, &pending)) return code;
    return pending ? precode : nullptr;
}
API int __cdecl LihuatNative_Initialize(uint32_t version) {
    if (!lihuat::CallerAllowedForBootstrap(_ReturnAddress())) return 0;
    if (version != 16 || sizeof(void*) != 8 || GetModuleHandleW(L"coreclr.dll") == nullptr) return 0;
    if (!lihuat::InitializeNativeWriteScope()) return 0;
    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return 0;
    if (!lihuat::InitializeNativeImage()) return 0;
    Exclusive lock;
    try { writeEntries.Reserve(InitialRecords * (InitialSites + 5 + lihuat::EntryRoute::MaxObservations)); }
    catch (...) { return 0; }
    return 1;
}

API int __cdecl LihuatNative_Overlaps(uint64_t authority, void* address, uint32_t length) {
    if (!lihuat::Authorized(authority)) return -10;
    return lihuat::NativeWritesOverlap(address, length) ? 1 : 0;
}

bool lihuat::NativeWritesOverlap(const void* address, size_t length) {
    uintptr_t start = reinterpret_cast<uintptr_t>(address);
    if (!start || !length || start > UINTPTR_MAX - length) return 0;
    if (lihuat::NativeMemoryOverlaps(address, length) || lihuat::CompilationSlotOverlaps(address, length)
        || lihuat::GenericBodyOverlaps(address, length) || lihuat::ProfilerRequestsOverlaps(address, length)
        || lihuat::GenerationAdmissionOverlaps(address, length) || lihuat::NativeMethodGatesOverlap(address, length)) return true;
    return writeSnapshot.Overlaps(address, length);
}

bool lihuat::NativeOutputAllowed(const void* address, size_t length) {
    uintptr_t start = reinterpret_cast<uintptr_t>(address);
    return start && length && length <= UINTPTR_MAX - start && !NativeWritesOverlap(address, length);
}

API int __cdecl LihuatNative_Register(uint64_t authority, void* key, void* precode, uint8_t* previous, int64_t expected, uint8_t* control) {
    if (!lihuat::Authorized(authority)) return -10;
    const size_t knownCodeBytes = QueryProfilerControlBytes(control);
    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return -11;
    lihuat::CodeWriteScope writing;
    if (!writing) return -9;
    Exclusive lock;
    int result = RegisterLocked(key, precode, previous, expected, control, knownCodeBytes);
    if (result == 1) IndexWrites();
    return result;
}

API int __cdecl LihuatNative_RegisterBatch(uint64_t authority, BatchRegisterItem* items, uint32_t count) {
    if (!lihuat::Authorized(authority)) return -10;
    if (count == 0) return 1;
    if (!items || count > (SIZE_MAX / sizeof(BatchRegisterItem))
        || !lihuat::NativeOutputAllowed(items, static_cast<size_t>(count) * sizeof(BatchRegisterItem))) return -12;
    // Query CoreCLR JIT hot-body sizes BEFORE entering STW (CodeWriteScope) so we never call
    // ICorProfilerInfo::GetCodeInfo4 while the runtime is suspended or holding writers lock.
    std::vector<size_t> codeSizes;
    try { codeSizes.resize(count, 0); }
    catch (...) { return -13; }
    if (ICorProfilerInfo10* prof = lihuat::AcquireProfilerInformation()) {
        for (uint32_t i = 0; i < count; ++i) {
            if (items[i].control) codeSizes[i] = QueryProfilerControlBytesWith(prof, items[i].control);
        }
        prof->Release();
    }
    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return -11;
    lihuat::CodeWriteScope writing;
    if (!writing) return -9;
    Exclusive lock;
    bool mutated = false;
    for (uint32_t i = 0; i < count; ++i) {
        int result = RegisterLocked(items[i].key, items[i].precode, items[i].previous, items[i].expected, items[i].control, codeSizes[i]);
        items[i].result = result;
        if (result == 1) mutated = true;
    }
    if (mutated) IndexWrites();
    return 1;
}

API int __cdecl LihuatNative_Publish(uint64_t authority, void* key, uint8_t* previous, int64_t expected, uint8_t* control) {
    if (!lihuat::Authorized(authority)) return -10;
    const size_t knownCodeBytes = QueryProfilerControlBytes(control);
    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return -11;
    lihuat::CodeWriteScope writing;
    if (!writing) return -9;
    Exclusive lock;
    auto found = registry.find(key);
    if (found == registry.end()) return 0;
    Record& record = *found->second;
    try {
        record.sites.reserve(record.sites.size() + 2);
    } catch (const std::bad_alloc&) { return 0; }
    void** slot; uint8_t* current;
    uint64_t revision = record.route.revision;
    if (!lihuat::CodeEntry(record.precode, slot, current, &record.route) || current != control) return 0;
    if (control == record.control) {
        if (revision != record.route.revision) IndexWrites();
        return Intact(record) ? 1 : 0;
    }
    int64_t observed = 0;
    int64_t oldObserved[MaxControlWords]{};
    int64_t newControlBytes[MaxControlWords]{};
    for (const Site& site : record.sites)
        if (site.address == control || !lihuat::Readable(site.address, 8, true)
            || !lihuat::TryRead(site.address, observed) || observed != record.installed) return 0;
    size_t oldCtrlSize = static_cast<size_t>(record.controlWords) * sizeof(int64_t);
    if (!record.controlWords || !lihuat::Readable(record.control, oldCtrlSize, true)
        || !lihuat::TryCopy(record.control, oldObserved, oldCtrlSize)
        || memcmp(oldObserved, record.controlBytes, oldCtrlSize) != 0) return 0;
    uint8_t newControlWords = SnapshotControl(control, newControlBytes, knownCodeBytes);
    if (newControlWords == 0) return 0;
    bool includePrevious = previous != record.control;
    if (includePrevious && ((reinterpret_cast<uintptr_t>(previous) & 7)
        || !lihuat::Readable(previous, 8, true) || !lihuat::TryRead(previous, observed) || observed != expected)) return 0;
    uint8_t* oldControl = record.control;
    int64_t oldHead = record.controlBytes[0];
    if (!lihuat::UpdateRelay(record.relay, control)) return 0;
    if (!lihuat::Exchange(oldControl, oldHead, record.installed)) {
        lihuat::UpdateRelay(record.relay, oldControl); return 0;
    }
    if (includePrevious && !lihuat::Exchange(previous, expected, record.installed)) {
        lihuat::Exchange(oldControl, record.installed, oldHead);
        lihuat::UpdateRelay(record.relay, oldControl); return 0;
    }
    record.sites.push_back({oldControl, oldHead});
    if (includePrevious) record.sites.push_back({previous, expected});
    record.control = control;
    memcpy(record.controlBytes, newControlBytes, sizeof(record.controlBytes));
    record.controlWords = newControlWords;
    record.publications++;
    IndexWrites();
    return Intact(record) ? 1 : 0;
}

API int __cdecl LihuatNative_Retain(uint64_t authority, void* key, uint8_t* address, int64_t expected) {
    if (!lihuat::Authorized(authority)) return -10;
    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return -11;
    lihuat::CodeWriteScope writing;
    if (!writing) return -9;
    Exclusive lock;
    bool mutated = false, reallocated = false;
    int result = RetainLocked(key, address, expected, mutated, reallocated);
    if (reallocated) IndexWrites();
    else if (mutated) {
        auto previous = writeEntries.Include(address, 16);
        writeSnapshot.Publish(writeEntries);
    }
    return result;
}

API int __cdecl LihuatNative_RetainBatch(uint64_t authority, BatchRetainItem* items, uint32_t count) {
    if (!lihuat::Authorized(authority)) return -10;
    if (count == 0) return 1;
    if (!items || count > (SIZE_MAX / sizeof(BatchRetainItem))
        || !lihuat::NativeOutputAllowed(items, static_cast<size_t>(count) * sizeof(BatchRetainItem))) return -12;
    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return -11;
    lihuat::CodeWriteScope writing;
    if (!writing) return -9;
    Exclusive lock;
    bool mutated = false, reallocated = false;
    for (uint32_t i = 0; i < count; ++i) {
        items[i].result = RetainLocked(items[i].key, items[i].address, items[i].expected, mutated, reallocated);
    }
    if (mutated || reallocated) IndexWrites();
    return 1;
}

API int __cdecl LihuatNative_Status(uint64_t authority, void* key, Snapshot* status, uint32_t size) {
    if (!lihuat::Authorized(authority)) return 0;
    if (size != sizeof(Snapshot) || !lihuat::NativeOutputAllowed(status, size)) return 0;
    Shared lock;
    auto found = registry.find(key);
    if (found == registry.end()) return 0;
    const Record& record = *found->second;
    uint8_t* current = nullptr;
    uint32_t state = State(record, current);
    *status = {state, record.publications, static_cast<uint32_t>(record.sites.size() + 1), state == 2 ? 1u : 0u,
        current, record.control};
    return 1;
}

bool lihuat::HasProtectedEntries() { return activeEntries.load(std::memory_order_acquire) != 0; }
bool lihuat::PublishedMethod(void* method) {
    if (method == publishing) return true;
    Shared lock;
    return registry.find(method) != registry.end();
}
uint32_t lihuat::ProtectedEntryCount() { return activeEntries.load(std::memory_order_acquire); }
uint64_t lihuat::RegistrationRevision() { return nextGeneration.load(std::memory_order_acquire); }
uint64_t lihuat::StaleCompilations() { return staleCompilations.load(std::memory_order_relaxed); }
bool lihuat::PreventInlining(void* method) {
    if (!HasProtectedEntries()) return false;
    Shared lock;
    return registry.find(method) != registry.end();
}
uint64_t lihuat::CompilationGeneration(void* key) {
    if (key == publishing) return 0;
    Shared lock;
    auto found = registry.find(key);
    return found == registry.end() ? 0 : found->second->generation;
}
bool lihuat::Compiled(void* key, uint64_t generation, uint8_t* code, uint64_t size, uint8_t* writable) {
    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return false;
    if (key == publishing) return true;
    if (!generation) {
        Shared lock;
        if (registry.find(key) == registry.end()) return true;
    }
    Exclusive lock;
    auto found = registry.find(key);
    if (found == registry.end()) {
        if (generation) staleCompilations.fetch_add(1, std::memory_order_relaxed);
        return true;
    }
    Record& record = *found->second;
    if (generation && record.generation != generation) staleCompilations.fetch_add(1, std::memory_order_relaxed);
    if (code == record.control) return true;
    for (const Site& site : record.sites) if (site.address == code) return true;
    int64_t original;
    // The runtime can copy its writable buffer into the executable mapping after compileMethod returns.
    uint8_t* emitted = writable ? writable : code;
    if (size < 8 || !lihuat::TryRead(emitted, original)) { record.failure = 6; return false; }
    try {
        const Site* storage = record.sites.data();
        record.sites.push_back({code, original});
        if (!lihuat::ExchangeUnpublished(code, emitted, original, record.installed)) {
            record.sites.pop_back(); record.failure = 4;
            if (storage != record.sites.data()) IndexWrites();
            return false;
        }
        ++record.publications;
        if (storage != record.sites.data()) IndexWrites();
        else { auto previous = writeEntries.Include(code, 16); writeSnapshot.Publish(writeEntries); }
        return true;
    } catch (const std::bad_alloc&) { record.failure = 6; return false; }
}

API int __cdecl LihuatNative_Flush(uint64_t authority, void*) {
    if (!lihuat::Authorized(authority)) return -10;
    return !lihuat::NativeProtectionEnabled() || lihuat::RepairCompilationSlot() ? 1 : -1;
}

API int __cdecl LihuatNative_Remove(uint64_t authority, void* key) {
    if (!lihuat::Authorized(authority)) return -10;
    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return -11;
    lihuat::CodeWriteScope writing;
    if (!writing) return 0;
    Exclusive lock;
    auto found = registry.find(key);
    if (found == registry.end()) return 0;
    if (!Intact(*found->second) || !Restore(*found->second)) return 0;
    registry.erase(found);
    activeEntries.store(static_cast<uint32_t>(registry.size()), std::memory_order_release);
    IndexWrites();
    return 1;
}

API int __cdecl LihuatNative_TrackVTableBatch(uint64_t authority, BatchVTableItem* items, uint32_t count) {
    if (!lihuat::Authorized(authority)) return -10;
    if (count == 0) return 1;
    if (!items || count > (SIZE_MAX / sizeof(BatchVTableItem))
        || !lihuat::NativeOutputAllowed(items, static_cast<size_t>(count) * sizeof(BatchVTableItem))) return -12;
    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return -11;
    Exclusive lock;
    bool mutated = false;
    for (uint32_t i = 0; i < count; ++i) {
        items[i].found = 0;
        auto it = registry.find(items[i].key);
        if (it == registry.end() || !items[i].methodTable) continue;
        Record& record = *it->second;
        const void* targets[16]{};
        size_t targetCount = 0;
        if (record.precode) targets[targetCount++] = record.precode;
        if (record.control && targetCount < 16) targets[targetCount++] = record.control;
        for (const Site& site : record.sites) {
            if (targetCount >= 16) break;
            if (site.address) targets[targetCount++] = site.address;
        }
        void** discovered[16]{};
        size_t discoveredCount = lihuat::FindVTableSlots(items[i].methodTable, targets, targetCount, discovered, 16);
        uint32_t added = 0;
        for (size_t d = 0; d < discoveredCount; ++d) {
            void** slotPtr = discovered[d];
            bool exists = false;
            for (const VTableSlot& existing : record.vtableSlots) {
                if (existing.slot == slotPtr) { exists = true; break; }
            }
            if (exists) continue;
            void* currentVal = nullptr;
            if (!lihuat::TryCopy(slotPtr, &currentVal, sizeof(currentVal)) || !currentVal) continue;
            try {
                record.vtableSlots.push_back({slotPtr, currentVal});
                ++added;
                mutated = true;
            } catch (...) { break; }
        }
        items[i].found = added;
    }
    if (mutated) IndexWrites();
    return 1;
}

API int __cdecl LihuatNative_AuditAndRepairEntries(uint64_t authority, HijackReport* reports, uint32_t capacity,
    lihuat::NativeAuditTotals* output, uint32_t outputSize) {
    if (!lihuat::Authorized(authority)) return -10;
    if (!output || outputSize != sizeof(*output) || !lihuat::NativeOutputAllowed(output, sizeof(*output))) return -12;
    if (capacity > 0 && (!reports || capacity > (SIZE_MAX / sizeof(HijackReport))
        || !lihuat::NativeOutputAllowed(reports, static_cast<size_t>(capacity) * sizeof(HijackReport)))) return -12;
    *output = {};
    if (activeEntries.load(std::memory_order_acquire) == 0) return 1;

    std::vector<void*> suspectKeys;
    bool anyPointer = false;
    bool anyCode = false;
    {
        Shared lock;
        for (const auto& pair : registry) {
            bool entryPointer = false;
            bool entryCode = false;
            InspectRecord(*pair.second, entryPointer, entryCode);
            if (entryPointer || entryCode) {
                anyPointer |= entryPointer;
                anyCode |= entryCode;
                try { suspectKeys.push_back(pair.first); }
                catch (...) { break; }
            }
        }
    }
    if (!anyPointer && !anyCode) return 1;

    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return -11;
    struct OptionalCodeWrite {
        bool active = false;
        explicit OptionalCodeWrite(bool needed) : active(needed && lihuat::BeginCodeWrite()) {}
        ~OptionalCodeWrite() { if (active) lihuat::EndCodeWrite(); }
        OptionalCodeWrite(const OptionalCodeWrite&) = delete;
        OptionalCodeWrite& operator=(const OptionalCodeWrite&) = delete;
    };
    OptionalCodeWrite codeWrite(anyCode);
    Exclusive lock;
    lihuat::NativeAuditTotals totals{};
    bool routeMutated = false;

    auto emit = [&](void* key, void* slotAddress, void* expectedTarget, void* hijackerAddress, uint32_t kind, bool repaired) {
        totals.Record(kind, repaired);
        if (totals.reported < capacity) {
            reports[totals.reported++] = {key, slotAddress, expectedTarget, hijackerAddress, kind, repaired ? 1u : 0u};
        }
    };

    auto auditRecord = [&](void* key, Record& record) {
        void* relayVal = nullptr;
        if (lihuat::TryCopy(record.relay, &relayVal, sizeof(relayVal)) && relayVal != record.control) {
            bool ok = lihuat::UpdateRelay(record.relay, record.control);
            emit(key, record.relay, record.control, relayVal, 4, ok);
        }

        if (codeWrite.active) {
            for (uint8_t w = 0; w < record.controlWords; ++w) {
                uint8_t* wordAddr = record.control + static_cast<size_t>(w) * sizeof(int64_t);
                int64_t ctrlVal = 0;
                if (lihuat::TryRead(wordAddr, ctrlVal) && ctrlVal != record.controlBytes[w]) {
                    bool ok = lihuat::Exchange(wordAddr, ctrlVal, record.controlBytes[w]);
                    emit(key, wordAddr, reinterpret_cast<void*>(static_cast<uintptr_t>(record.controlBytes[w])),
                        reinterpret_cast<void*>(static_cast<uintptr_t>(ctrlVal)), 5, ok);
                }
            }
            for (const Site& site : record.sites) {
                int64_t siteVal = 0;
                if (lihuat::TryRead(site.address, siteVal) && siteVal != record.installed) {
                    bool ok = lihuat::Exchange(site.address, siteVal, record.installed);
                    emit(key, site.address, reinterpret_cast<void*>(static_cast<uintptr_t>(record.installed)),
                        reinterpret_cast<void*>(static_cast<uintptr_t>(siteVal)), 3, ok);
                }
            }
        }

        void** curSlot = nullptr;
        uint8_t* curBody = nullptr;
        bool pending = false;
        bool resolved = lihuat::CodeEntry(record.precode, curSlot, curBody, nullptr, &pending);
        if (pending) {
            void* prestub = static_cast<uint8_t*>(record.precode) + 6;
            void* rootVal = nullptr;
            if (record.route.slot && lihuat::TryCopy(record.route.slot, &rootVal, sizeof(rootVal)) && rootVal == prestub) {
                record.route.terminalSlot = record.route.slot;
                record.pendingPrestub = prestub;
            } else {
                void** pendingSlot = record.route.terminalSlot ? record.route.terminalSlot : (curSlot ? curSlot : record.route.slot);
                void* pendingVal = nullptr;
                if (pendingSlot && lihuat::TryCopy(pendingSlot, &pendingVal, sizeof(pendingVal)) && pendingVal != nullptr) {
                    record.pendingPrestub = pendingVal;
                }
            }
        } else if (resolved && IsOwnedCodeAddress(record, curBody)) {
            record.pendingPrestub = nullptr;
            lihuat::EntryRoute refreshed{};
            void** refreshedSlot = nullptr;
            uint8_t* refreshedBody = nullptr;
            if (lihuat::CodeEntry(record.precode, refreshedSlot, refreshedBody, &refreshed)
                && IsOwnedCodeAddress(record, refreshedBody)) {
                if (!RouteRangesEqual(record.route, refreshed)) routeMutated = true;
                record.route = refreshed;
            }
        } else if (resolved) {
            void** repairSlot = nullptr;
            void* slotObserved = nullptr;
            void** preferredSlot = record.route.terminalSlot ? record.route.terminalSlot : record.route.slot;
            if (preferredSlot && lihuat::TryCopy(preferredSlot, &slotObserved, sizeof(slotObserved))
                && slotObserved == curBody) {
                repairSlot = preferredSlot;
            } else if (record.route.slot && lihuat::TryCopy(record.route.slot, &slotObserved, sizeof(slotObserved))
                && slotObserved != nullptr && !IsOwnedCodeAddress(record, slotObserved)) {
                repairSlot = record.route.slot;
            } else if (curSlot && lihuat::TryCopy(curSlot, &slotObserved, sizeof(slotObserved))
                && slotObserved != nullptr && !IsOwnedCodeAddress(record, slotObserved)) {
                repairSlot = curSlot;
            }
            bool ok = repairSlot && lihuat::WriteSlotAtomic(repairSlot, slotObserved, record.control);
            if (ok) {
                record.pendingPrestub = nullptr;
                void** refreshedSlot = nullptr;
                uint8_t* refreshedBody = nullptr;
                lihuat::CodeEntry(record.precode, refreshedSlot, refreshedBody, &record.route);
                routeMutated = true;
            }
            emit(key, repairSlot ? static_cast<void*>(repairSlot) : record.precode, record.control, curBody, 1, ok);
        } else if (record.route.slot != nullptr) {
            void* rootVal = nullptr;
            void* prestub = static_cast<uint8_t*>(record.precode) + 6;
            if (lihuat::TryCopy(record.route.slot, &rootVal, sizeof(rootVal))
                && rootVal != nullptr && rootVal != prestub && !IsOwnedCodeAddress(record, rootVal)) {
                bool ok = lihuat::WriteSlotAtomic(record.route.slot, rootVal, record.control);
                if (ok) {
                    record.pendingPrestub = nullptr;
                    void** refreshedSlot = nullptr;
                    uint8_t* refreshedBody = nullptr;
                    lihuat::CodeEntry(record.precode, refreshedSlot, refreshedBody, &record.route);
                    routeMutated = true;
                }
                emit(key, record.route.slot, record.control, rootVal, 1, ok);
            }
        }

        for (VTableSlot& vt : record.vtableSlots) {
            void* vtVal = nullptr;
            if (!lihuat::TryCopy(vt.slot, &vtVal, sizeof(vtVal)) || vtVal == nullptr || IsKnownVTableValue(record, vt, vtVal))
                continue;
            // CoreCLR legitimately transitions VTable slots to/from its own FixupPrecode, CallCountingStub,
            // and StubPrecode entries (verified to route to our control/sites or CoreCLR prestub).
            if (IsLegitimateCoreClrVTableStub(record, vtVal)) {
                vt.expected = vtVal;
                continue;
            }
            bool ok = lihuat::WriteSlotAtomic(vt.slot, vtVal, vt.expected);
            emit(key, vt.slot, vt.expected, vtVal, 2, ok);
        }
    };

    if (!suspectKeys.empty()) {
        for (void* key : suspectKeys) {
            auto found = registry.find(key);
            if (found != registry.end()) auditRecord(found->first, *found->second);
        }
    } else {
        for (auto& pair : registry) auditRecord(pair.first, *pair.second);
    }

    if (routeMutated) IndexWrites();
    *output = totals;
    return 1;
}
