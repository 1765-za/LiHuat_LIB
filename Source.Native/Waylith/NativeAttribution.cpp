#include <windows.h>
#include <cor.h>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <algorithm>
#include "ClrProfilerInterfaces.h"
#include "EntryMemory.h"
#include "NativeAuthority.h"
#include "NativeMemoryOwnership.h"

namespace lihuat {
ICorProfilerInfo10* AcquireProfilerInformation();
}

namespace {
struct CodeOwnerInfo {
    uint32_t kind;        // 0 = Unknown, 1 = ManagedJit, 2 = NativeModule
    uint32_t methodToken;
    uint64_t moduleId;
    void* moduleBase;
    uint32_t pathChars;
    uint32_t reserved;
    wchar_t path[260];
};
struct ForeignModuleRecord {
    uint64_t sequence;
    void* dllBase;
    uint32_t sizeOfImage;
    uint32_t pathChars;
    wchar_t path[260];
};
static_assert(sizeof(CodeOwnerInfo) == 552, "CodeOwnerInfo ABI mismatch");
static_assert(sizeof(ForeignModuleRecord) == 544, "ForeignModuleRecord ABI mismatch");

bool ResolveDirectOwner(void* codeAddress, CodeOwnerInfo& outInfo) {
    if (!codeAddress) return false;
    ICorProfilerInfo10* profiler = lihuat::AcquireProfilerInformation();
    if (profiler) {
        FunctionID functionId = 0;
        HRESULT hr = profiler->GetFunctionFromIP(static_cast<LPCBYTE>(codeAddress), &functionId);
        if (SUCCEEDED(hr) && functionId != 0) {
            ClassID classId = 0;
            ModuleID moduleId = 0;
            mdToken token = 0;
            hr = profiler->GetFunctionInfo(functionId, &classId, &moduleId, &token);
            if (SUCCEEDED(hr) && moduleId != 0) {
                LPCBYTE baseLoad = nullptr;
                ULONG nameLen = 0;
                AssemblyID assemblyId = 0;
                outInfo.kind = 1;
                outInfo.methodToken = static_cast<uint32_t>(token);
                outInfo.moduleId = static_cast<uint64_t>(moduleId);
                if (SUCCEEDED(profiler->GetModuleInfo(moduleId, &baseLoad, 259, &nameLen, outInfo.path, &assemblyId))) {
                    outInfo.moduleBase = const_cast<uint8_t*>(baseLoad);
                    uint32_t chars = nameLen > 0 ? static_cast<uint32_t>(std::min<ULONG>(nameLen - 1, 259)) : 0u;
                    outInfo.path[chars] = L'\0';
                    outInfo.pathChars = chars;
                }
                profiler->Release();
                return true;
            }
        }
        profiler->Release();
    }

    HMODULE module = nullptr;
    if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        reinterpret_cast<LPCWSTR>(codeAddress), &module) && module) {
        DWORD copied = GetModuleFileNameW(module, outInfo.path, 259);
        outInfo.kind = 2;
        outInfo.moduleBase = static_cast<void*>(module);
        uint32_t chars = copied < 260 ? static_cast<uint32_t>(copied) : 259u;
        outInfo.path[chars] = L'\0';
        outInfo.pathChars = chars;
        return true;
    }
    return false;
}

void* DecodeSingleJumpTarget(void* codeAddress) {
    uint8_t raw[32]{};
    if (!lihuat::TryCopy(codeAddress, raw, sizeof(raw))) return nullptr;
    const auto* basePc = static_cast<const uint8_t*>(codeAddress);
    size_t skip = 0;
    while (skip + 4 <= 16) {
        if (raw[skip] == 0x90) { ++skip; continue; }
        if (raw[skip] == 0x66 && raw[skip + 1] == 0x90) { skip += 2; continue; }
        if (raw[skip] == 0xF3 && raw[skip + 1] == 0x0F && raw[skip + 2] == 0x1E && raw[skip + 3] == 0xFA) {
            skip += 4; continue; // endbr64
        }
        break;
    }
    const uint8_t* bytes = raw + skip;
    const uint8_t* pc = basePc + skip;
    const size_t avail = sizeof(raw) - skip;
    if (avail < 2) return nullptr;

    // 1. mov r64(rax..rdi), imm64; jmp r64 (48 B8..BF <imm64> FF E0..E7)
    if (avail >= 12 && bytes[0] == 0x48 && bytes[1] >= 0xB8 && bytes[1] <= 0xBF
        && bytes[10] == 0xFF && bytes[11] == static_cast<uint8_t>(0xE0 + (bytes[1] - 0xB8))) {
        void* target = nullptr;
        std::memcpy(&target, bytes + 2, sizeof(target));
        return target;
    }
    // 2. mov r64(r8..r15), imm64; jmp r64 (49 B8..BF <imm64> 41 FF E0..E7)
    if (avail >= 13 && bytes[0] == 0x49 && bytes[1] >= 0xB8 && bytes[1] <= 0xBF
        && bytes[10] == 0x41 && bytes[11] == 0xFF && bytes[12] == static_cast<uint8_t>(0xE0 + (bytes[1] - 0xB8))) {
        void* target = nullptr;
        std::memcpy(&target, bytes + 2, sizeof(target));
        return target;
    }
    // 3. mov r64(rax..rdi), imm64; push r64; ret (48 B8..BF <imm64> 50..57 C3)
    if (avail >= 12 && bytes[0] == 0x48 && bytes[1] >= 0xB8 && bytes[1] <= 0xBF
        && bytes[10] == static_cast<uint8_t>(0x50 + (bytes[1] - 0xB8)) && bytes[11] == 0xC3) {
        void* target = nullptr;
        std::memcpy(&target, bytes + 2, sizeof(target));
        return target;
    }
    // 4. mov r64(r8..r15), imm64; push r64; ret (49 B8..BF <imm64> 41 50..57 C3)
    if (avail >= 13 && bytes[0] == 0x49 && bytes[1] >= 0xB8 && bytes[1] <= 0xBF
        && bytes[10] == 0x41 && bytes[11] == static_cast<uint8_t>(0x50 + (bytes[1] - 0xB8)) && bytes[12] == 0xC3) {
        void* target = nullptr;
        std::memcpy(&target, bytes + 2, sizeof(target));
        return target;
    }
    // 5. push lo32; mov dword ptr [rsp+4], hi32; ret (68 <lo32> C7 44 24 04 <hi32> C3)
    if (avail >= 14 && bytes[0] == 0x68 && bytes[5] == 0xC7 && bytes[6] == 0x44
        && bytes[7] == 0x24 && bytes[8] == 0x04 && bytes[13] == 0xC3) {
        uint32_t lo = 0, hi = 0;
        std::memcpy(&lo, bytes + 1, sizeof(lo));
        std::memcpy(&hi, bytes + 9, sizeof(hi));
        uintptr_t addr = (static_cast<uintptr_t>(hi) << 32) | static_cast<uintptr_t>(lo);
        return reinterpret_cast<void*>(addr);
    }
    // 6. push imm32; ret (68 <imm32> C3)
    if (avail >= 6 && bytes[0] == 0x68 && bytes[5] == 0xC3) {
        int32_t imm = 0;
        std::memcpy(&imm, bytes + 1, sizeof(imm));
        return reinterpret_cast<void*>(static_cast<intptr_t>(imm));
    }
    // 7. jmp qword ptr [rip + disp32] (FF 25 <disp32>)
    if (avail >= 6 && bytes[0] == 0xFF && bytes[1] == 0x25) {
        int32_t disp = 0;
        std::memcpy(&disp, bytes + 2, sizeof(disp));
        const void* slot = pc + 6 + disp;
        void* target = nullptr;
        if (lihuat::TryCopy(slot, &target, sizeof(target))) return target;
        return nullptr;
    }
    // 8. jmp qword ptr [abs32] (FF 24 25 <abs32>)
    if (avail >= 7 && bytes[0] == 0xFF && bytes[1] == 0x24 && bytes[2] == 0x25) {
        uint32_t absSlot = 0;
        std::memcpy(&absSlot, bytes + 3, sizeof(absSlot));
        void* target = nullptr;
        if (lihuat::TryCopy(reinterpret_cast<const void*>(static_cast<uintptr_t>(absSlot)), &target, sizeof(target)))
            return target;
        return nullptr;
    }
    // 9. jmp rel32 (E9 <rel32>)
    if (avail >= 5 && bytes[0] == 0xE9) {
        int32_t rel = 0;
        std::memcpy(&rel, bytes + 1, sizeof(rel));
        return const_cast<uint8_t*>(pc + 5 + rel);
    }
    // 10. jmp rel8 (EB <rel8>)
    if (avail >= 2 && bytes[0] == 0xEB) {
        int8_t rel = static_cast<int8_t>(bytes[1]);
        return const_cast<uint8_t*>(pc + 2 + rel);
    }
    return nullptr;
}

bool ResolveOwnerWithChain(void* startAddress, CodeOwnerInfo& outInfo) {
    constexpr size_t MaxHops = 8;
    void* visited[MaxHops + 1]{};
    size_t visitedCount = 0;
    void* cur = startAddress;
    for (size_t hop = 0; hop <= MaxHops && cur != nullptr; ++hop) {
        for (size_t v = 0; v < visitedCount; ++v) {
            if (visited[v] == cur) return false;
        }
        visited[visitedCount++] = cur;
        if (ResolveDirectOwner(cur, outInfo)) return true;
        cur = DecodeSingleJumpTarget(cur);
    }
    return false;
}

struct UnicodeString {
    USHORT Length;
    USHORT MaximumLength;
    PWSTR Buffer;
};
struct LdrDllLoadedData {
    ULONG Flags;
    const UnicodeString* FullDllName;
    const UnicodeString* BaseDllName;
    PVOID DllBase;
    ULONG SizeOfImage;
};
union LdrDllNotificationData {
    LdrDllLoadedData Loaded;
    LdrDllLoadedData Unloaded;
};
using LdrDllNotificationCallback = VOID(CALLBACK*)(ULONG reason, const LdrDllNotificationData* data, PVOID context);
using LdrRegisterDllNotificationFn = LONG(NTAPI*)(ULONG flags, LdrDllNotificationCallback callback, PVOID context, PVOID* cookie);

constexpr size_t ForeignRingCapacity = 32;
struct RingSlot {
    std::atomic<uint64_t> sequence{0};
    void* dllBase = nullptr;
    uint32_t sizeOfImage = 0;
    uint32_t pathChars = 0;
    wchar_t path[260]{};
};

RingSlot foreignRing[ForeignRingCapacity];
std::atomic<uint64_t> foreignNextSeq{0};
std::atomic<uint64_t> foreignGeneration{0};
std::atomic<bool> observerInstalled{false};
PVOID observerCookie = nullptr;

// Cached once during LihuatNative_InstallModuleObserver BEFORE callback registration so
// OnDllNotification runs strictly lock-free with zero Win32/NT calls under the OS loader lock.
struct ObserverRoots {
    PVOID selfBase = nullptr;
    wchar_t selfVersionRoot[512]{};
    size_t selfVersionRootLen = 0;
    wchar_t windowsRoot[260]{};
    size_t windowsRootLen = 0;
    wchar_t dotnetRoot[260]{};
    size_t dotnetRootLen = 0;
    wchar_t gameRoot[260]{};
    size_t gameRootLen = 0;
};
ObserverRoots observerRoots;

wchar_t FoldAsciiLower(wchar_t c) noexcept {
    if (c == L'/') return L'\\';
    return (c >= L'A' && c <= L'Z') ? static_cast<wchar_t>(c - L'A' + L'a') : c;
}

bool StartsWithPath(const wchar_t* text, size_t len, const wchar_t* prefix, size_t prefixLen) noexcept {
    if (!text || !prefix || prefixLen == 0) return false;
    if (len >= 4 && text[0] == L'\\' && text[1] == L'\\' && text[2] == L'?' && text[3] == L'\\') {
        text += 4; len -= 4;
    }
    if (len < prefixLen) return false;
    for (size_t i = 0; i < prefixLen; ++i) {
        if (FoldAsciiLower(text[i]) != FoldAsciiLower(prefix[i])) return false;
    }
    return true;
}

bool ContainsPathFragment(const wchar_t* text, size_t len, const wchar_t* needle, size_t needleLen) noexcept {
    if (!text || !needle || needleLen == 0 || len < needleLen) return false;
    for (size_t i = 0; i <= len - needleLen; ++i) {
        size_t j = 0;
        for (; j < needleLen; ++j) {
            if (FoldAsciiLower(text[i + j]) != needle[j]) break;
        }
        if (j == needleLen) return true;
    }
    return false;
}

bool EqualsAsciiIgnoreCase(const wchar_t* text, size_t len, const wchar_t* expected, size_t expectedLen) noexcept {
    if (!text || len != expectedLen) return false;
    for (size_t i = 0; i < len; ++i) {
        if (FoldAsciiLower(text[i]) != expected[i]) return false;
    }
    return true;
}

void AppendSlash(wchar_t* buf, size_t cap, size_t& len) {
    if (len > 0 && len + 1 < cap && buf[len - 1] != L'\\' && buf[len - 1] != L'/') {
        buf[len++] = L'\\';
        buf[len] = L'\0';
    }
}

void CacheObserverRoots() {
    HMODULE self = lihuat::NativeImageModule();
    observerRoots.selfBase = static_cast<PVOID>(self);
    if (self) {
        wchar_t selfPath[512]{};
        DWORD n = GetModuleFileNameW(self, selfPath, 511);
        if (n > 0 && n < 511) {
            selfPath[n] = L'\0';
            if (wchar_t* slash = std::wcsrchr(selfPath, L'\\')) {
                *slash = L'\0';
                // Walk up one level if inside \Native\ so both \Native\ and \Assemblies\ under the exact same
                // lihuat_lib version root match, while an impostor in another directory does NOT.
                if (wchar_t* parent = std::wcsrchr(selfPath, L'\\')) {
                    if (EqualsAsciiIgnoreCase(parent + 1, std::wcslen(parent + 1), L"native", 6)) {
                        *(parent + 1) = L'\0';
                    } else {
                        *slash = L'\\';
                        *(slash + 1) = L'\0';
                    }
                }
                observerRoots.selfVersionRootLen = std::wcslen(selfPath);
                std::wmemcpy(observerRoots.selfVersionRoot, selfPath, observerRoots.selfVersionRootLen + 1);
            }
        }
    }
    UINT wn = GetSystemWindowsDirectoryW(observerRoots.windowsRoot, 258);
    if (wn > 0 && wn < 258) {
        observerRoots.windowsRootLen = wn;
        AppendSlash(observerRoots.windowsRoot, 260, observerRoots.windowsRootLen);
    }
    DWORD pf = GetEnvironmentVariableW(L"ProgramFiles", observerRoots.dotnetRoot, 240);
    if (pf > 0 && pf < 240) {
        size_t len = pf;
        AppendSlash(observerRoots.dotnetRoot, 260, len);
        const wchar_t suffix[] = L"dotnet\\";
        std::wmemcpy(observerRoots.dotnetRoot + len, suffix, 8);
        observerRoots.dotnetRootLen = len + 7;
    }
    DWORD gn = GetModuleFileNameW(nullptr, observerRoots.gameRoot, 258);
    if (gn > 0 && gn < 258) {
        if (wchar_t* slash = std::wcsrchr(observerRoots.gameRoot, L'\\')) {
            observerRoots.gameRootLen = static_cast<size_t>(slash - observerRoots.gameRoot + 1);
            observerRoots.gameRoot[observerRoots.gameRootLen] = L'\0';
        }
    }
}

bool IsSelfNativeModule(const LdrDllLoadedData& loaded) noexcept {
    if (loaded.DllBase && observerRoots.selfBase && loaded.DllBase == observerRoots.selfBase)
        return true;
    if (!loaded.FullDllName || !loaded.FullDllName->Buffer || !loaded.BaseDllName || !loaded.BaseDllName->Buffer)
        return false;
    if (observerRoots.selfVersionRootLen == 0) return false;
    const wchar_t* fullPath = loaded.FullDllName->Buffer;
    const size_t fullLen = loaded.FullDllName->Length / sizeof(wchar_t);
    if (!StartsWithPath(fullPath, fullLen, observerRoots.selfVersionRoot, observerRoots.selfVersionRootLen))
        return false;
    const wchar_t* base = loaded.BaseDllName->Buffer;
    const size_t baseLen = loaded.BaseDllName->Length / sizeof(wchar_t);
    return EqualsAsciiIgnoreCase(base, baseLen, L"lihuatnative.dll", 16)
        || EqualsAsciiIgnoreCase(base, baseLen, L"lihuatclrhost.dll", 17)
        || EqualsAsciiIgnoreCase(base, baseLen, L"lihuatvcruntime.dll", 19);
}

void StripExtendedPrefix(const wchar_t*& text, size_t& len) noexcept {
    if (text && len >= 4 && text[0] == L'\\' && text[1] == L'\\' && text[2] == L'?' && text[3] == L'\\') {
        text += 4;
        len -= 4;
    }
}

bool StartsWithPathRaw(const wchar_t* text, size_t len, const wchar_t* prefix, size_t prefixLen) noexcept {
    if (!text || !prefix || prefixLen == 0) return false;
    StripExtendedPrefix(text, len);
    StripExtendedPrefix(prefix, prefixLen);
    if (len < prefixLen) return false;
    for (size_t i = 0; i < prefixLen; ++i) {
        if (FoldAsciiLower(text[i]) != FoldAsciiLower(prefix[i])) return false;
    }
    return true;
}

bool IsRelativeModPath(const wchar_t* rel, size_t relLen) noexcept {
    if (!rel || relLen == 0) return false;
    // Check relative path AFTER gameRoot so a sandbox parent directory containing "\mods\"
    // (e.g. D:\rim\mods\...\Run\Game\vulkan\vulkan-1.dll) NEVER misclassifies host DLLs.
    if (StartsWithPathRaw(rel, relLen, L"mods\\", 5)) return true;
    if (ContainsPathFragment(rel, relLen, L"\\mods\\", 6)) return true;
    if (ContainsPathFragment(rel, relLen, L"\\workshop\\content\\294100\\", 25)) return true;
    return false;
}

bool IsTrustedSystemOrHostDll(const wchar_t* fullPath, size_t fullLen) noexcept {
    StripExtendedPrefix(fullPath, fullLen);
    if (StartsWithPathRaw(fullPath, fullLen, observerRoots.windowsRoot, observerRoots.windowsRootLen))
        return true;
    if (StartsWithPathRaw(fullPath, fullLen, observerRoots.dotnetRoot, observerRoots.dotnetRootLen))
        return true;
    const wchar_t* gameRoot = observerRoots.gameRoot;
    size_t gameRootLen = observerRoots.gameRootLen;
    StripExtendedPrefix(gameRoot, gameRootLen);
    if (StartsWithPathRaw(fullPath, fullLen, gameRoot, gameRootLen)) {
        const wchar_t* rel = fullPath + gameRootLen;
        const size_t relLen = fullLen - gameRootLen;
        if (!IsRelativeModPath(rel, relLen)) return true;
    }
    return false;
}

// Runs under the OS loader lock: strictly lock-free, zero heap allocations, zero Win32/NT calls.
// Default-captures ALL non-system / non-host DLLs regardless of directory (including Temp/AppData/arbitrary paths).
VOID CALLBACK OnDllNotification(ULONG reason, const LdrDllNotificationData* data, PVOID) {
    if (reason != 1 || !data || !data->Loaded.FullDllName || !data->Loaded.FullDllName->Buffer) return;
    if (IsSelfNativeModule(data->Loaded)) return;
    const wchar_t* fullPath = data->Loaded.FullDllName->Buffer;
    const size_t fullLen = data->Loaded.FullDllName->Length / sizeof(wchar_t);
    if (IsTrustedSystemOrHostDll(fullPath, fullLen)) return;

    const uint64_t seq = foreignNextSeq.fetch_add(1, std::memory_order_acq_rel) + 1;
    RingSlot& slot = foreignRing[(seq - 1) % ForeignRingCapacity];
    // Mark odd sequence while writing (seqlock writer bracket) so readers never observe torn copies.
    slot.sequence.store(seq * 2 - 1, std::memory_order_release);
    slot.dllBase = data->Loaded.DllBase;
    slot.sizeOfImage = data->Loaded.SizeOfImage;
    const size_t copyChars = std::min<size_t>(fullLen, 259);
    for (size_t i = 0; i < copyChars; ++i) slot.path[i] = fullPath[i];
    slot.path[copyChars] = L'\0';
    slot.pathChars = static_cast<uint32_t>(copyChars);
    slot.sequence.store(seq * 2, std::memory_order_release);
    foreignGeneration.fetch_add(1, std::memory_order_release);
}
}

#define API extern "C" __declspec(dllexport)

API int __cdecl LihuatNative_ResolveCodeOwner(uint64_t authority, void* codeAddress, CodeOwnerInfo* outInfo, uint32_t bytes) {
    if (!lihuat::Authorized(authority)) return -10;
    if (bytes != sizeof(CodeOwnerInfo) || !outInfo || !lihuat::NativeOutputAllowed(outInfo, bytes)) return -12;
    std::memset(outInfo, 0, sizeof(CodeOwnerInfo));
    if (!codeAddress) return 1;
    ResolveOwnerWithChain(codeAddress, *outInfo);
    return 1;
}

API int __cdecl LihuatNative_InstallModuleObserver(uint64_t authority) {
    if (!lihuat::Authorized(authority)) return -10;
    if (observerInstalled.load(std::memory_order_acquire)) return 1;
    HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    if (!ntdll) return 0;
    auto registerFn = reinterpret_cast<LdrRegisterDllNotificationFn>(GetProcAddress(ntdll, "LdrRegisterDllNotification"));
    if (!registerFn) return 0;
    bool expected = false;
    if (!observerInstalled.compare_exchange_strong(expected, true, std::memory_order_acq_rel)) return 1;
    CacheObserverRoots();
    LONG status = registerFn(0, OnDllNotification, nullptr, &observerCookie);
    if (status < 0) {
        observerInstalled.store(false, std::memory_order_release);
        return 0;
    }
    return 1;
}

API uint64_t __cdecl LihuatNative_ForeignModuleGeneration(uint64_t authority) {
    if (!lihuat::Authorized(authority)) return 0;
    return foreignGeneration.load(std::memory_order_acquire);
}

API int __cdecl LihuatNative_ReadForeignModules(uint64_t authority, ForeignModuleRecord* outRecords,
    uint32_t capacity, uint32_t* outCount) {
    if (!lihuat::Authorized(authority)) return -10;
    if (!outCount || !lihuat::NativeOutputAllowed(outCount, sizeof(uint32_t))) return -12;
    if (capacity > 0 && (!outRecords || capacity > (SIZE_MAX / sizeof(ForeignModuleRecord))
        || !lihuat::NativeOutputAllowed(outRecords, static_cast<size_t>(capacity) * sizeof(ForeignModuleRecord)))) return -12;
    *outCount = 0;
    uint32_t written = 0;
    for (size_t i = 0; i < ForeignRingCapacity && written < capacity; ++i) {
        const RingSlot& slot = foreignRing[i];
        for (int attempt = 0; attempt < 4; ++attempt) {
            uint64_t seq1 = slot.sequence.load(std::memory_order_acquire);
            if (seq1 == 0 || (seq1 & 1) != 0) break;
            ForeignModuleRecord copy{};
            copy.sequence = seq1 / 2;
            copy.dllBase = slot.dllBase;
            copy.sizeOfImage = slot.sizeOfImage;
            copy.pathChars = std::min<uint32_t>(slot.pathChars, 259u);
            std::memcpy(copy.path, slot.path, (copy.pathChars + 1) * sizeof(wchar_t));
            std::atomic_thread_fence(std::memory_order_acquire);
            uint64_t seq2 = slot.sequence.load(std::memory_order_acquire);
            if (seq1 == seq2) {
                outRecords[written++] = copy;
                break;
            }
        }
    }
    *outCount = written;
    return 1;
}
