#include <windows.h>
#include <bcrypt.h>
#include <cor.h>
#include <intrin.h>
#include <algorithm>
#include <atomic>
#include <cwchar>
#include "ClrProfilerInterfaces.h"
#include "NativeAuthority.h"
#include "NativeMemoryOwnership.h"

namespace lihuat {
ICorProfilerInfo10* AcquireProfilerInformation();
}

namespace {
std::atomic<uint64_t> owner{0}, rejected{0};
std::atomic<bool> sealed{false};
SRWLOCK authorityLock = SRWLOCK_INIT;

wchar_t FoldAscii(wchar_t c) noexcept {
    if (c == L'/') return L'\\';
    return (c >= L'A' && c <= L'Z') ? static_cast<wchar_t>(c - L'A' + L'a') : c;
}

bool PathsEqualNormalized(const wchar_t* a, size_t aLen, const wchar_t* b, size_t bLen) noexcept {
    // Strip optional \\?\ long-path prefix if present on either side.
    if (aLen >= 4 && a[0] == L'\\' && a[1] == L'\\' && a[2] == L'?' && a[3] == L'\\') { a += 4; aLen -= 4; }
    if (bLen >= 4 && b[0] == L'\\' && b[1] == L'\\' && b[2] == L'?' && b[3] == L'\\') { b += 4; bLen -= 4; }
    if (aLen != bLen || aLen == 0) return false;
    for (size_t i = 0; i < aLen; ++i) {
        if (FoldAscii(a[i]) != FoldAscii(b[i])) return false;
    }
    return true;
}

bool BuildExpectedSiblingPaths(wchar_t* asmPath, size_t asmCap, size_t& asmLen,
    wchar_t* sameDirPath, size_t sameCap, size_t& sameLen) {
    asmLen = 0;
    sameLen = 0;
    HMODULE self = lihuat::NativeImageModule();
    if (!self) return false;
    wchar_t selfPath[512]{};
    DWORD n = GetModuleFileNameW(self, selfPath, 511);
    if (n == 0 || n >= 511) return false;
    selfPath[n] = L'\0';
    wchar_t* lastSlash = std::wcsrchr(selfPath, L'\\');
    if (!lastSlash) return false;

    // 1. Same directory fallback (offline test harness): <NativeDir>\lihuat_lib.dll
    size_t dirLen = static_cast<size_t>(lastSlash - selfPath);
    const wchar_t suffixSame[] = L"\\lihuat_lib.dll";
    constexpr size_t suffixSameLen = 15;
    if (dirLen + suffixSameLen < sameCap) {
        std::wmemcpy(sameDirPath, selfPath, dirLen);
        std::wmemcpy(sameDirPath + dirLen, suffixSame, suffixSameLen + 1);
        sameLen = dirLen + suffixSameLen;
    }

    // 2. Standard Mod layout: <ModVersionDir>\Native\LihuatNative.dll -> <ModVersionDir>\Assemblies\lihuat_lib.dll
    *lastSlash = L'\0';
    wchar_t* parentSlash = std::wcsrchr(selfPath, L'\\');
    if (parentSlash) {
        size_t parentLen = static_cast<size_t>(parentSlash - selfPath);
        const wchar_t suffixAsm[] = L"\\Assemblies\\lihuat_lib.dll";
        constexpr size_t suffixAsmLen = 26;
        if (parentLen + suffixAsmLen < asmCap) {
            std::wmemcpy(asmPath, selfPath, parentLen);
            std::wmemcpy(asmPath + parentLen, suffixAsm, suffixAsmLen + 1);
            asmLen = parentLen + suffixAsmLen;
        }
    }
    return asmLen > 0 || sameLen > 0;
}

bool GenerateToken(uint64_t& outToken) {
    for (int attempt = 0; attempt < 4; ++attempt) {
        uint64_t candidate = 0;
        if (BCryptGenRandom(nullptr, reinterpret_cast<PUCHAR>(&candidate), sizeof(candidate), BCRYPT_USE_SYSTEM_PREFERRED_RNG) >= 0
            && candidate != 0) {
            outToken = candidate;
            return true;
        }
    }
    return false;
}
}

bool lihuat::Authorized(uint64_t authority) {
    if (authority && authority == owner.load(std::memory_order_acquire)) return true;
    rejected.fetch_add(1, std::memory_order_relaxed);
    return false;
}

bool lihuat::CallerAllowedForBootstrap(const void* returnAddress) {
    if (!returnAddress) return false;
    HMODULE callerMod = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        reinterpret_cast<LPCWSTR>(returnAddress), &callerMod) || !callerMod) {
        // Managed CoreCLR JIT code lives outside Win32 PE modules; allowed during pre-profiler bootstrap
        // and subsequently verified cryptographically/runtime-bound via LihuatNative_VerifyAndSealAuthority.
        return true;
    }
    HMODULE self = NativeImageModule();
    HMODULE coreclr = GetModuleHandleW(L"coreclr.dll");
    HMODULE mainExe = GetModuleHandleW(nullptr);
    if (callerMod == self || (coreclr && callerMod == coreclr) || (mainExe && callerMod == mainExe))
        return true;
    return false;
}

bool lihuat::IsCallerSiblingLihuatLib(const void* returnAddress) {
    if (!returnAddress) return false;
    ICorProfilerInfo10* profiler = AcquireProfilerInformation();
    if (!profiler) return false;
    bool matched = false;
    FunctionID functionId = 0;
    if (SUCCEEDED(profiler->GetFunctionFromIP(static_cast<LPCBYTE>(returnAddress), &functionId)) && functionId != 0) {
        ClassID classId = 0;
        ModuleID moduleId = 0;
        mdToken token = 0;
        if (SUCCEEDED(profiler->GetFunctionInfo(functionId, &classId, &moduleId, &token)) && moduleId != 0) {
            LPCBYTE baseLoad = nullptr;
            ULONG nameLen = 0;
            AssemblyID assemblyId = 0;
            wchar_t modPath[512]{};
            if (SUCCEEDED(profiler->GetModuleInfo(moduleId, &baseLoad, 511, &nameLen, modPath, &assemblyId)) && nameLen > 1) {
                size_t actualLen = std::min<size_t>(static_cast<size_t>(nameLen - 1), 511u);
                modPath[actualLen] = L'\0';
                wchar_t asmPath[512]{}, samePath[512]{};
                size_t asmLen = 0, sameLen = 0;
                if (BuildExpectedSiblingPaths(asmPath, 512, asmLen, samePath, 512, sameLen)) {
                    matched = (asmLen > 0 && PathsEqualNormalized(modPath, actualLen, asmPath, asmLen))
                        || (sameLen > 0 && PathsEqualNormalized(modPath, actualLen, samePath, sameLen));
                }
            }
        }
    }
    profiler->Release();
    return matched;
}

extern "C" __declspec(dllexport) int __cdecl LihuatNative_Claim(uint64_t* authority) {
    if (!lihuat::InitializeNativeImage() || !lihuat::NativeOutputAllowed(authority, sizeof(*authority))) return 0;
    const void* caller = _ReturnAddress();
    if (!lihuat::CallerAllowedForBootstrap(caller)) {
        *authority = 0;
        rejected.fetch_add(1, std::memory_order_relaxed);
        return 0;
    }
    // If CoreCLR profiler is already attached, require caller to be the verified sibling lihuat_lib.dll.
    if (ICorProfilerInfo10* prof = lihuat::AcquireProfilerInformation()) {
        prof->Release();
        if (!lihuat::IsCallerSiblingLihuatLib(caller)) {
            *authority = 0;
            rejected.fetch_add(1, std::memory_order_relaxed);
            return 0;
        }
    }
    AcquireSRWLockExclusive(&authorityLock);
    if (sealed.load(std::memory_order_acquire) || owner.load(std::memory_order_acquire) != 0) {
        ReleaseSRWLockExclusive(&authorityLock);
        *authority = 0;
        rejected.fetch_add(1, std::memory_order_relaxed);
        return 0;
    }
    uint64_t candidate = 0;
    if (!GenerateToken(candidate)) {
        ReleaseSRWLockExclusive(&authorityLock);
        *authority = 0;
        return 0;
    }
    owner.store(candidate, std::memory_order_release);
    ReleaseSRWLockExclusive(&authorityLock);
    *authority = candidate;
    return 1;
}

extern "C" __declspec(dllexport) int __cdecl LihuatNative_VerifyAndSealAuthority(uint64_t* authority) {
    if (!lihuat::InitializeNativeImage() || !lihuat::NativeOutputAllowed(authority, sizeof(*authority))) return 0;
    const void* caller = _ReturnAddress();
    if (!lihuat::IsCallerSiblingLihuatLib(caller)) {
        *authority = 0;
        rejected.fetch_add(1, std::memory_order_relaxed);
        return 0;
    }
    AcquireSRWLockExclusive(&authorityLock);
    if (sealed.load(std::memory_order_acquire)) {
        ReleaseSRWLockExclusive(&authorityLock);
        *authority = 0;
        rejected.fetch_add(1, std::memory_order_relaxed);
        return 0;
    }
    uint64_t fresh = 0;
    if (!GenerateToken(fresh)) {
        ReleaseSRWLockExclusive(&authorityLock);
        *authority = 0;
        return 0;
    }
    // Atomically rotate owner token (revoking any unauthorized pre-seal squatter) and seal permanently.
    owner.store(fresh, std::memory_order_release);
    sealed.store(true, std::memory_order_release);
    ReleaseSRWLockExclusive(&authorityLock);
    *authority = fresh;
    return 1;
}

extern "C" __declspec(dllexport) uint64_t __cdecl LihuatNative_RejectedMutations(uint64_t authority) {
    if (!lihuat::Authorized(authority)) return 0;
    return rejected.load(std::memory_order_relaxed);
}
