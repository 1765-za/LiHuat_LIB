#include <windows.h>
#include <atomic>
#include "ClrCompilation.h"
#include "ClrInlining.h"
#include "ClrJitSlot.h"
#include "NativeMemoryOwnership.h"
#include "GenericBodies.h"

namespace {
using MethodInfoPrefix = lihuat::MethodBodyInput;
using CompileMethod = int(__stdcall*)(void*, void*, MethodInfoPrefix*, unsigned, uint8_t**, uint32_t*);
CompileMethod previous = nullptr;
CompileMethod directCompile = nullptr;
std::atomic<uint64_t> notifications{0};
std::atomic<uint64_t> guarded{0};
std::atomic<uint64_t> osr{0}, rejected{0};
std::atomic<uint64_t> missingFlags{0}, missingAllocation{0}, writeRejected{0};
bool prepared = false;
SRWLOCK installationLock = SRWLOCK_INIT;

CompileMethod ResolveDirectCompileMethod(HMODULE jitModule, void* jit, void** table) {
    if (!jitModule || !table) return nullptr;
    const auto base = reinterpret_cast<uintptr_t>(jitModule);
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return nullptr;
    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) return nullptr;
    const uint32_t imageSize = nt->OptionalHeader.SizeOfImage;
    const auto sections = IMAGE_FIRST_SECTION(nt);
    const uint16_t sectionCount = nt->FileHeader.NumberOfSections;

    auto isExecutableInJit = [&](uintptr_t address) -> bool {
        if (address < base || address - base >= imageSize) return false;
        const uint32_t rva = static_cast<uint32_t>(address - base);
        for (uint16_t i = 0; i < sectionCount; ++i) {
            const uint32_t va = sections[i].VirtualAddress;
            const uint32_t vsize = sections[i].Misc.VirtualSize;
            const uint32_t rsize = sections[i].SizeOfRawData;
            const uint32_t span = vsize > rsize ? vsize : rsize;
            if (rva >= va && rva - va < span)
                return (sections[i].Characteristics & IMAGE_SCN_MEM_EXECUTE) != 0;
        }
        return false;
    };

    const uintptr_t live = reinterpret_cast<uintptr_t>(table[0]);
    if (isExecutableInJit(live)) return reinterpret_cast<CompileMethod>(live);

    auto rvaToFileOffset = [&](uint32_t rva, uint32_t& fileOffset) -> bool {
        for (uint16_t i = 0; i < sectionCount; ++i) {
            const uint32_t va = sections[i].VirtualAddress;
            const uint32_t rawSize = sections[i].SizeOfRawData;
            if (rawSize >= sizeof(uint64_t) && rva >= va && rva - va <= rawSize - sizeof(uint64_t)) {
                fileOffset = sections[i].PointerToRawData + (rva - va);
                return true;
            }
        }
        return false;
    };

    // Table[0] was already replaced in memory (e.g. by MonoMod): read the pristine vtable[0] from clrjit.dll on disk.
    wchar_t path[MAX_PATH * 4]{};
    const DWORD length = GetModuleFileNameW(jitModule, path, static_cast<DWORD>(_countof(path)));
    if (length == 0 || length >= _countof(path)) return nullptr;
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return nullptr;

    auto readU64 = [&](uint32_t fileOffset, uint64_t& value) -> bool {
        LARGE_INTEGER offset{};
        offset.QuadPart = static_cast<LONGLONG>(fileOffset);
        DWORD bytesRead = 0;
        return SetFilePointerEx(file, offset, nullptr, FILE_BEGIN) != 0
            && ReadFile(file, &value, sizeof(value), &bytesRead, nullptr) != 0
            && bytesRead == sizeof(value);
    };

    const uint32_t imageBaseOffset = static_cast<uint32_t>(dos->e_lfanew)
        + static_cast<uint32_t>(offsetof(IMAGE_NT_HEADERS64, OptionalHeader))
        + static_cast<uint32_t>(offsetof(IMAGE_OPTIONAL_HEADER64, ImageBase));
    uint64_t diskPreferredBase = 0;
    uint32_t tableRva = 0;
    bool haveTableRva = false;
    const uintptr_t tableAddress = reinterpret_cast<uintptr_t>(table);
    const uintptr_t jitAddress = reinterpret_cast<uintptr_t>(jit);
    bool ok = readU64(imageBaseOffset, diskPreferredBase);
    if (ok) {
        if (tableAddress >= base && tableAddress - base <= imageSize - sizeof(uint64_t)) {
            tableRva = static_cast<uint32_t>(tableAddress - base);
            haveTableRva = true;
        } else if (jitAddress >= base && jitAddress - base <= imageSize - sizeof(uint64_t)) {
            uint32_t jitFileOffset = 0;
            uint64_t diskVftVa = 0;
            if (rvaToFileOffset(static_cast<uint32_t>(jitAddress - base), jitFileOffset)
                && readU64(jitFileOffset, diskVftVa)
                && diskVftVa >= diskPreferredBase
                && diskVftVa - diskPreferredBase <= imageSize - sizeof(uint64_t)) {
                tableRva = static_cast<uint32_t>(diskVftVa - diskPreferredBase);
                haveTableRva = true;
            }
        }
    }

    uint32_t tableFileOffset = 0;
    uint64_t diskEntry = 0;
    ok = ok && haveTableRva && rvaToFileOffset(tableRva, tableFileOffset) && readU64(tableFileOffset, diskEntry);
    CloseHandle(file);
    if (!ok) return nullptr;

    if (diskEntry < diskPreferredBase || diskEntry - diskPreferredBase >= imageSize) return nullptr;
    const uintptr_t resolved = base + static_cast<uintptr_t>(diskEntry - diskPreferredBase);
    return isExecutableInJit(resolved) ? reinterpret_cast<CompileMethod>(resolved) : nullptr;
}

int __stdcall Compile(void* compiler, void* context, MethodInfoPrefix* method, unsigned flags,
    uint8_t** entry, uint32_t* size) {
    bool genericProtected = false;
    if (context && method && !lihuat::GenericBodyAllowed(context, *method, &genericProtected)) {
        if (entry) *entry = nullptr;
        if (size) *size = 0;
        return static_cast<int>(0x80000001);
    }
    uint64_t revision = lihuat::RegistrationRevision();
    uint64_t generation = method ? lihuat::CompilationGeneration(method->method) : 0;
    bool bypassHooks = directCompile && method && (genericProtected || lihuat::PublishedMethod(method->method));
    lihuat::InliningContext proxy{lihuat::InliningTable(), context};
    bool protect = context && lihuat::HasProtectedEntries();
    if (protect) guarded.fetch_add(1, std::memory_order_relaxed);
    CompileMethod target = bypassHooks ? directCompile : previous;
    int result = target(compiler, context ? &proxy : context, method, flags, entry, size);
    DWORD error = GetLastError();
    if (result == 0 && method && entry && *entry && size && *size) {
        notifications.fetch_add(1, std::memory_order_relaxed);
        if (context && !lihuat::GenericBodyCompiled(context, method->method, *entry, *size)) {
            *entry = nullptr; *size = 0; SetLastError(error);
            return static_cast<int>(0x80000003);
        }
        if ((generation || revision != lihuat::RegistrationRevision()) && lihuat::CompilationGeneration(method->method)) {
            constexpr uint64_t Osr = uint64_t{1} << 7;
            if (proxy.flagsRead && (proxy.flags & Osr)) osr.fetch_add(1, std::memory_order_relaxed);
            else {
                uintptr_t address = reinterpret_cast<uintptr_t>(*entry), start = reinterpret_cast<uintptr_t>(proxy.hot);
                bool allocation = start && proxy.writable && address >= start && address - start <= proxy.capacity && proxy.capacity - (address - start) >= 8;
                if (!proxy.flagsRead || !allocation || !lihuat::Compiled(method->method, generation, *entry,
                    proxy.capacity - (address - start), proxy.writable + (address - start))) {
                    if (!proxy.flagsRead) missingFlags.fetch_add(1, std::memory_order_relaxed);
                    else if (!allocation) missingAllocation.fetch_add(1, std::memory_order_relaxed);
                    else writeRejected.fetch_add(1, std::memory_order_relaxed);
                    rejected.fetch_add(1, std::memory_order_relaxed);
                    *entry = nullptr; *size = 0;
                    result = static_cast<int>(0x80000003);
                }
            }
        }
    }
    SetLastError(error);
    return result;
}
}

struct CompilationAdmission { uint64_t osr, rejected, missingFlags, missingAllocation, writeRejected; };
extern "C" __declspec(dllexport) int __cdecl LihuatNative_CompilationAdmission(CompilationAdmission* status, uint32_t bytes) {
    if (bytes != sizeof(CompilationAdmission) || !lihuat::NativeOutputAllowed(status, bytes)) return 0;
    *status = {osr.load(std::memory_order_relaxed), rejected.load(std::memory_order_relaxed),
        missingFlags.load(std::memory_order_relaxed), missingAllocation.load(std::memory_order_relaxed), writeRejected.load(std::memory_order_relaxed)};
    return 1;
}

namespace lihuat {
bool InstallCompilationObserver(void* continuation) {
    AcquireSRWLockExclusive(&installationLock);
    if (prepared) {
        bool result = (!continuation || reinterpret_cast<void*>(previous) == continuation) && RepairCompilationSlot();
        ReleaseSRWLockExclusive(&installationLock); return result;
    }
    HMODULE jitModule = GetModuleHandleW(L"clrjit.dll");
    auto getJit = jitModule ? reinterpret_cast<void*(__stdcall*)()>(GetProcAddress(jitModule, "getJit")) : nullptr;
    if (!getJit) { ReleaseSRWLockExclusive(&installationLock); return false; }
    void* jit = getJit();
    void** table = *static_cast<void***>(jit);
    GUID version{};
    reinterpret_cast<void(__stdcall*)(void*, GUID*)>(table[2])(jit, &version);
    const GUID expected = {0x7a8cbc56, 0x9e19, 0x4321, {0x80, 0xb9, 0xa0, 0xd2, 0xc5, 0x78, 0xc9, 0x45}};
    if (version != expected) { ReleaseSRWLockExclusive(&installationLock); return false; }
    if (!InitializeInlining()) { ReleaseSRWLockExclusive(&installationLock); return false; }
    HMODULE ownModule;
    // The CLR can retain this callback until process shutdown.
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
        reinterpret_cast<LPCWSTR>(&Compile), &ownModule)) { ReleaseSRWLockExclusive(&installationLock); return false; }
    previous = reinterpret_cast<CompileMethod>(continuation ? continuation : table[0]);
    directCompile = ResolveDirectCompileMethod(jitModule, jit, table);
    if (!directCompile) { ReleaseSRWLockExclusive(&installationLock); return false; }
    prepared = true;
    bool changed = OwnCompilationSlot(jit, table, reinterpret_cast<void*>(&Compile), reinterpret_cast<void*>(previous));
    ReleaseSRWLockExclusive(&installationLock);
    return changed;
}
bool CompilationObserverActive() { return CompilationSlotActive(); }
uint64_t CompilationNotifications() { return notifications.load(std::memory_order_relaxed); }
}

extern "C" __declspec(dllexport) int __cdecl LihuatNative_CompilationStatus(lihuat::CompilationStatus* status, uint32_t bytes) {
    if (bytes != sizeof(lihuat::CompilationStatus) || !lihuat::NativeOutputAllowed(status, bytes)) return 0;
    *status = {lihuat::CompilationNotifications(), guarded.load(std::memory_order_relaxed),
        lihuat::BlockedInlines(), lihuat::StaleCompilations(), lihuat::ProtectedEntryCount(), lihuat::CompilationObserverActive() ? 1u : 0u};
    return 1;
}
