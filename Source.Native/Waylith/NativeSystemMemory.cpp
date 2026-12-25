#include "NativeMethodGates.h"
#include "NativeMemoryRules.h"
#include "NativeMemoryOwnership.h"
#include "NativeLoadGate.h"
#include "NativeProcessGate.h"
#include "NativeWriteScope.h"
#include <windows.h>
#include <cwchar>

namespace {
constexpr LONG Denied = static_cast<LONG>(0xc0000022u);
struct ErrorState {
    DWORD previous = GetLastError();
    ~ErrorState() { SetLastError(previous); }
};
template<class T> T Original(lihuat::NativeGate gate) {
    return reinterpret_cast<T>(lihuat::NativeGateContinuation(gate));
}
bool OutputOptional(const void* address, size_t bytes) {
    return !address || lihuat::NativeWriteAllowed(address, bytes);
}
bool OutputRequired(const void* address, size_t bytes) {
    return address != nullptr && lihuat::NativeWriteAllowed(address, bytes);
}

// Single-fetch range capture onto thread-private stack variables, eliminating TOCTOU double-fetch
// where a concurrent thread mutates *address / *length between validation and the kernel syscall.
// Fail-closed whenever caller pointers are missing, unreadable, or overlap protected memory.
bool CaptureRange(HANDLE process, void** address, size_t* length,
    void*& localAddress, size_t& localLength, bool release = false, bool allowNullBase = false) {
    if (!OutputRequired(address, sizeof(void*)) || !OutputRequired(length, sizeof(size_t))) return false;
    const void* value = nullptr;
    size_t bytes = 0;
    if (!lihuat::NativeMemoryInput(address, length, value, bytes)) return false;
    localAddress = const_cast<void*>(value);
    localLength = bytes;
    if (allowNullBase && localAddress == nullptr) return true;
    return release && !localLength
        ? lihuat::NativeAllocationReleaseAllowed(process, localAddress)
        : lihuat::NativeProcessWriteAllowed(process, localAddress, localLength ? localLength : 1, true);
}

void WriteBackRange(void** address, size_t* length, void* localAddress, size_t localLength) {
    __try {
        if (address) *address = localAddress;
        if (length) *length = localLength;
    } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) { }
}

bool SafeReadDebugContext(const CONTEXT* ctx, DWORD& flags, DWORD64& dr0, DWORD64& dr1, DWORD64& dr2, DWORD64& dr3, DWORD64& dr7) {
    __try {
        if (!ctx) return false;
        flags = ctx->ContextFlags;
        dr0 = ctx->Dr0; dr1 = ctx->Dr1; dr2 = ctx->Dr2; dr3 = ctx->Dr3; dr7 = ctx->Dr7;
        return true;
    } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) { return false; }
}

wchar_t FoldLower(wchar_t c) noexcept {
    if (c == L'/') return L'\\';
    return (c >= L'A' && c <= L'Z') ? static_cast<wchar_t>(c - L'A' + L'a') : c;
}

void StripPathPrefix(const wchar_t*& text, size_t& len) noexcept {
    if (text && len >= 4 && text[0] == L'\\' && text[1] == L'\\' && text[2] == L'?' && text[3] == L'\\') {
        text += 4;
        len -= 4;
    }
}

bool StartsWithNormalized(const wchar_t* text, size_t len, const wchar_t* prefix, size_t prefixLen) noexcept {
    if (!text || !prefix || prefixLen == 0) return false;
    StripPathPrefix(text, len);
    StripPathPrefix(prefix, prefixLen);
    if (len < prefixLen) return false;
    for (size_t i = 0; i < prefixLen; ++i) {
        if (FoldLower(text[i]) != FoldLower(prefix[i])) return false;
    }
    return true;
}

bool ContainsNormalized(const wchar_t* text, size_t len, const wchar_t* needle, size_t needleLen) noexcept {
    if (!text || !needle || needleLen == 0 || len < needleLen) return false;
    for (size_t i = 0; i <= len - needleLen; ++i) {
        size_t j = 0;
        for (; j < needleLen; ++j) {
            if (FoldLower(text[i + j]) != needle[j]) break;
        }
        if (j == needleLen) return true;
    }
    return false;
}

bool IsRelativeModPath(const wchar_t* rel, size_t relLen) noexcept {
    if (!rel || relLen == 0) return false;
    if (StartsWithNormalized(rel, relLen, L"mods\\", 5)) return true;
    if (ContainsNormalized(rel, relLen, L"\\mods\\", 6)) return true;
    if (ContainsNormalized(rel, relLen, L"\\workshop\\content\\294100\\", 25)) return true;
    return false;
}

struct TrustedRoots {
    wchar_t winDir[260]{};
    size_t winLen = 0;
    wchar_t gameDir[260]{};
    size_t gameLen = 0;
    wchar_t progFiles[260]{};
    size_t progLen = 0;
    wchar_t progFiles86[260]{};
    size_t prog86Len = 0;
};
TrustedRoots trustedRoots;
INIT_ONCE trustedRootsInit = INIT_ONCE_STATIC_INIT;

void EnsureTrailingSlash(wchar_t* buf, size_t cap, size_t& len) {
    if (len > 0 && len + 1 < cap && buf[len - 1] != L'\\' && buf[len - 1] != L'/') {
        buf[len++] = L'\\';
        buf[len] = L'\0';
    }
}

BOOL CALLBACK InitTrustedRoots(PINIT_ONCE, PVOID, PVOID*) {
    UINT wn = GetSystemWindowsDirectoryW(trustedRoots.winDir, 258);
    if (wn > 0 && wn < 258) { trustedRoots.winLen = wn; EnsureTrailingSlash(trustedRoots.winDir, 260, trustedRoots.winLen); }
    DWORD gn = GetModuleFileNameW(nullptr, trustedRoots.gameDir, 258);
    if (gn > 0 && gn < 258) {
        wchar_t* slash = std::wcsrchr(trustedRoots.gameDir, L'\\');
        if (slash) {
            trustedRoots.gameLen = static_cast<size_t>(slash - trustedRoots.gameDir + 1);
            trustedRoots.gameDir[trustedRoots.gameLen] = L'\0';
        }
    }
    DWORD pn = GetEnvironmentVariableW(L"ProgramFiles", trustedRoots.progFiles, 258);
    if (pn > 0 && pn < 258) { trustedRoots.progLen = pn; EnsureTrailingSlash(trustedRoots.progFiles, 260, trustedRoots.progLen); }
    DWORD pn86 = GetEnvironmentVariableW(L"ProgramFiles(x86)", trustedRoots.progFiles86, 258);
    if (pn86 > 0 && pn86 < 258) { trustedRoots.prog86Len = pn86; EnsureTrailingSlash(trustedRoots.progFiles86, 260, trustedRoots.prog86Len); }
    return TRUE;
}

bool MatchesTrustedRootNonMod(const wchar_t* strippedPath, size_t strippedLen, const wchar_t* root, size_t rootLen) noexcept {
    StripPathPrefix(root, rootLen);
    if (!StartsWithNormalized(strippedPath, strippedLen, root, rootLen)) return false;
    return !IsRelativeModPath(strippedPath + rootLen, strippedLen - rootLen);
}

bool VectoredHandlerAllowed(ULONG first, void* handler) {
    if (!first || !handler) return true;
    HMODULE mod = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        reinterpret_cast<LPCWSTR>(handler), &mod) || !mod) {
        // Reject first-chance VEHs pointing into unbacked RWX / JIT / shellcode memory.
        return false;
    }
    if (mod == lihuat::NativeImageModule()) return true;
    wchar_t path[512]{};
    DWORD rawLen = GetModuleFileNameW(mod, path, 511);
    if (rawLen == 0 || rawLen >= 511) return false;
    path[rawLen] = L'\0';
    const wchar_t* stripped = path;
    size_t len = rawLen;
    StripPathPrefix(stripped, len);
    InitOnceExecuteOnce(&trustedRootsInit, InitTrustedRoots, nullptr, nullptr);
    if (StartsWithNormalized(stripped, len, trustedRoots.winDir, trustedRoots.winLen)) return true;
    // Check gameDir / ProgramFiles using ONLY the relative suffix after the root so a sandbox parent
    // directory containing "\mods\" (e.g. D:\rim\mods\...\Run\Game\coreclr.dll) never falsely rejects
    // host modules, while Mod/Workshop DLLs under gameDir\Mods\ or Program Files\Steam\...\workshop\ are blocked.
    if (MatchesTrustedRootNonMod(stripped, len, trustedRoots.gameDir, trustedRoots.gameLen)) return true;
    if (MatchesTrustedRootNonMod(stripped, len, trustedRoots.progFiles, trustedRoots.progLen)) return true;
    if (MatchesTrustedRootNonMod(stripped, len, trustedRoots.progFiles86, trustedRoots.prog86Len)) return true;
    return false;
}

LONG NTAPI Protect(HANDLE process, void** address, size_t* length, ULONG protection, ULONG* old) {
    ErrorState error;
    using Call = LONG(NTAPI*)(HANDLE, void**, size_t*, ULONG, ULONG*);
    constexpr auto gate = lihuat::NativeGate::Protect;
    if (lihuat::NativeWriteAuthorized())
        return Original<Call>(gate)(process, address, length, protection, old);
    void* localAddress = nullptr;
    size_t localLength = 0;
    if (!lihuat::AdmitNativeCall(gate,
        OutputRequired(old, sizeof(ULONG)) && CaptureRange(process, address, length, localAddress, localLength)))
        return Denied;
    LONG status = Original<Call>(gate)(process, &localAddress, &localLength, protection, old);
    WriteBackRange(address, length, localAddress, localLength);
    return status;
}
LONG NTAPI Write(HANDLE process, void* address, const void* buffer, size_t length, size_t* written) {
    ErrorState error;
    using Call = LONG(NTAPI*)(HANDLE, void*, const void*, size_t, size_t*);
    constexpr auto gate = lihuat::NativeGate::Write;
    if (!lihuat::NativeWriteAuthorized() && !lihuat::AdmitNativeCall(gate,
        OutputOptional(written, sizeof(size_t)) && lihuat::NativeProcessWriteAllowed(process, address, length))) return Denied;
    return Original<Call>(gate)(process, address, buffer, length, written);
}
LONG NTAPI Read(HANDLE process, const void* address, void* buffer, size_t length, size_t* read) {
    ErrorState error;
    using Call = LONG(NTAPI*)(HANDLE, const void*, void*, size_t, size_t*);
    constexpr auto gate = lihuat::NativeGate::Read;
    if (!lihuat::NativeWriteAuthorized() && !lihuat::AdmitNativeCall(gate,
        OutputOptional(read, sizeof(size_t)) && OutputOptional(buffer, length))) return Denied;
    return Original<Call>(gate)(process, address, buffer, length, read);
}
LONG NTAPI Free(HANDLE process, void** address, size_t* length, ULONG type) {
    ErrorState error;
    using Call = LONG(NTAPI*)(HANDLE, void**, size_t*, ULONG);
    constexpr auto gate = lihuat::NativeGate::Free;
    if (lihuat::NativeWriteAuthorized())
        return Original<Call>(gate)(process, address, length, type);
    void* localAddress = nullptr;
    size_t localLength = 0;
    if (!lihuat::AdmitNativeCall(gate,
        CaptureRange(process, address, length, localAddress, localLength, true, false)))
        return Denied;
    LONG status = Original<Call>(gate)(process, &localAddress, &localLength, type);
    WriteBackRange(address, length, localAddress, localLength);
    return status;
}
LONG NTAPI Unmap(HANDLE process, const void* address) {
    ErrorState error;
    using Call = LONG(NTAPI*)(HANDLE, const void*);
    constexpr auto gate = lihuat::NativeGate::Unmap;
    if (!lihuat::NativeWriteAuthorized() && !lihuat::AdmitNativeCall(gate,
        lihuat::NativeAllocationReleaseAllowed(process, address))) return Denied;
    return Original<Call>(gate)(process, address);
}
LONG NTAPI UnmapEx(HANDLE process, const void* address, ULONG flags) {
    ErrorState error;
    using Call = LONG(NTAPI*)(HANDLE, const void*, ULONG);
    constexpr auto gate = lihuat::NativeGate::UnmapEx;
    if (!lihuat::NativeWriteAuthorized() && !lihuat::AdmitNativeCall(gate,
        lihuat::NativeAllocationReleaseAllowed(process, address))) return Denied;
    return Original<Call>(gate)(process, address, flags);
}
LONG NTAPI Allocate(HANDLE process, void** address, ULONG_PTR zeroBits, size_t* length, ULONG type, ULONG protection) {
    ErrorState error;
    using Call = LONG(NTAPI*)(HANDLE, void**, ULONG_PTR, size_t*, ULONG, ULONG);
    constexpr auto gate = lihuat::NativeGate::Allocate;
    if (lihuat::NativeWriteAuthorized())
        return Original<Call>(gate)(process, address, zeroBits, length, type, protection);
    void* localAddress = nullptr;
    size_t localLength = 0;
    if (!lihuat::AdmitNativeCall(gate,
        CaptureRange(process, address, length, localAddress, localLength, false, true)))
        return Denied;
    LONG status = Original<Call>(gate)(process, &localAddress, zeroBits, &localLength, type, protection);
    WriteBackRange(address, length, localAddress, localLength);
    return status;
}
LONG NTAPI AllocateEx(HANDLE process, void** address, size_t* length, ULONG type, ULONG protection,
    void* parameters, ULONG count) {
    ErrorState error;
    using Call = LONG(NTAPI*)(HANDLE, void**, size_t*, ULONG, ULONG, void*, ULONG);
    constexpr auto gate = lihuat::NativeGate::AllocateEx;
    if (lihuat::NativeWriteAuthorized())
        return Original<Call>(gate)(process, address, length, type, protection, parameters, count);
    void* localAddress = nullptr;
    size_t localLength = 0;
    if (!lihuat::AdmitNativeCall(gate,
        CaptureRange(process, address, length, localAddress, localLength, false, true)))
        return Denied;
    LONG status = Original<Call>(gate)(process, &localAddress, &localLength, type, protection, parameters, count);
    WriteBackRange(address, length, localAddress, localLength);
    return status;
}
LONG NTAPI Map(HANDLE section, HANDLE process, void** address, ULONG_PTR zeroBits, size_t commit,
    LARGE_INTEGER* offset, size_t* length, ULONG inherit, ULONG type, ULONG protection) {
    ErrorState error;
    using Call = LONG(NTAPI*)(HANDLE, HANDLE, void**, ULONG_PTR, size_t, LARGE_INTEGER*, size_t*, ULONG, ULONG, ULONG);
    constexpr auto gate = lihuat::NativeGate::Map;
    if (lihuat::NativeWriteAuthorized())
        return Original<Call>(gate)(section, process, address, zeroBits, commit, offset, length, inherit, type, protection);
    void* localAddress = nullptr;
    size_t localLength = 0;
    if (!lihuat::AdmitNativeCall(gate,
        OutputOptional(offset, sizeof(LARGE_INTEGER))
        && CaptureRange(process, address, length, localAddress, localLength, false, true)))
        return Denied;
    LONG status = Original<Call>(gate)(section, process, &localAddress, zeroBits, commit, offset, &localLength, inherit, type, protection);
    WriteBackRange(address, length, localAddress, localLength);
    return status;
}
LONG NTAPI MapEx(HANDLE section, HANDLE process, void** address, LARGE_INTEGER* offset, size_t* length,
    ULONG type, ULONG protection, void* parameters, ULONG count) {
    ErrorState error;
    using Call = LONG(NTAPI*)(HANDLE, HANDLE, void**, LARGE_INTEGER*, size_t*, ULONG, ULONG, void*, ULONG);
    constexpr auto gate = lihuat::NativeGate::MapEx;
    if (lihuat::NativeWriteAuthorized())
        return Original<Call>(gate)(section, process, address, offset, length, type, protection, parameters, count);
    void* localAddress = nullptr;
    size_t localLength = 0;
    if (!lihuat::AdmitNativeCall(gate,
        OutputOptional(offset, sizeof(LARGE_INTEGER))
        && CaptureRange(process, address, length, localAddress, localLength, false, true)))
        return Denied;
    LONG status = Original<Call>(gate)(section, process, &localAddress, offset, &localLength, type, protection, parameters, count);
    WriteBackRange(address, length, localAddress, localLength);
    return status;
}
LONG NTAPI Query(HANDLE process, const void* address, ULONG kind, void* buffer, size_t length, size_t* returned) {
    ErrorState error;
    using Call = LONG(NTAPI*)(HANDLE, const void*, ULONG, void*, size_t, size_t*);
    constexpr auto gate = lihuat::NativeGate::Query;
    if (!lihuat::NativeWriteAuthorized() && !lihuat::AdmitNativeCall(gate,
        OutputOptional(returned, sizeof(size_t)) && OutputOptional(buffer, length))) return Denied;
    return Original<Call>(gate)(process, address, kind, buffer, length, returned);
}
LONG NTAPI LoadDll(PCWSTR dllPath, PULONG characteristics, lihuat::LoaderUnicodeString* dllName, PVOID* dllHandle) {
    ErrorState error;
    using Call = LONG(NTAPI*)(PCWSTR, PULONG, lihuat::LoaderUnicodeString*, PVOID*);
    constexpr auto gate = lihuat::NativeGate::LoadDll;
    if (!lihuat::NativeWriteAuthorized() && !lihuat::AdmitNativeCall(gate,
        lihuat::AllowNativeDllLoad(dllPath, dllName))) {
        return Denied;
    }
    return Original<Call>(gate)(dllPath, characteristics, dllName, dllHandle);
}
LONG NTAPI SetContextThread(HANDLE thread, PCONTEXT context) {
    ErrorState error;
    using Call = LONG(NTAPI*)(HANDLE, PCONTEXT);
    constexpr auto gate = lihuat::NativeGate::SetContextThread;
    if (!lihuat::NativeWriteAuthorized()) {
        DWORD flags = 0;
        DWORD64 dr0 = 0, dr1 = 0, dr2 = 0, dr3 = 0, dr7 = 0;
        bool allowed = false;
        if (SafeReadDebugContext(context, flags, dr0, dr1, dr2, dr3, dr7)) {
            constexpr DWORD debugFlagBit = 0x00000010u; // CONTEXT_DEBUG_REGISTERS low flag bit on AMD64
            bool setsDebugRegs = (flags & debugFlagBit) != 0;
            bool enablesHwbp = setsDebugRegs && ((dr7 & 0xFFu) != 0
                || (dr0 && lihuat::NativeWritesOverlap(reinterpret_cast<const void*>(dr0), 8))
                || (dr1 && lihuat::NativeWritesOverlap(reinterpret_cast<const void*>(dr1), 8))
                || (dr2 && lihuat::NativeWritesOverlap(reinterpret_cast<const void*>(dr2), 8))
                || (dr3 && lihuat::NativeWritesOverlap(reinterpret_cast<const void*>(dr3), 8)));
            allowed = !enablesHwbp;
        }
        if (!lihuat::AdmitNativeCall(gate, allowed)) return Denied;
    }
    return Original<Call>(gate)(thread, context);
}
void* NTAPI AddVectoredHandler(ULONG first, void* handler) {
    ErrorState error;
    using Call = void*(NTAPI*)(ULONG, void*);
    constexpr auto gate = lihuat::NativeGate::AddVectoredHandler;
    if (!lihuat::NativeWriteAuthorized() && !lihuat::AdmitNativeCall(gate, VectoredHandlerAllowed(first, handler)))
        return nullptr;
    return Original<Call>(gate)(first, handler);
}
LONG NTAPI CreateUserProcess(PHANDLE processHandle, PHANDLE threadHandle, ACCESS_MASK processAccess,
    ACCESS_MASK threadAccess, PVOID processAttributes, PVOID threadAttributes, ULONG processFlags,
    ULONG threadFlags, PVOID processParameters, PVOID createInfo, PVOID attributeList) {
    ErrorState error;
    using Call = LONG(NTAPI*)(PHANDLE, PHANDLE, ACCESS_MASK, ACCESS_MASK, PVOID, PVOID, ULONG, ULONG, PVOID, PVOID, PVOID);
    constexpr auto gate = lihuat::NativeGate::CreateUserProcess;
    if (!lihuat::NativeWriteAuthorized() && !lihuat::AdmitNativeCall(gate,
        lihuat::AllowNativeProcessCreate(processParameters))) {
        return Denied;
    }
    return Original<Call>(gate)(processHandle, threadHandle, processAccess, threadAccess,
        processAttributes, threadAttributes, processFlags, threadFlags, processParameters, createInfo, attributeList);
}
const lihuat::NativeGateBinding bindings[] = {
    {L"ntdll.dll", "NtProtectVirtualMemory", reinterpret_cast<void*>(&Protect)},
    {L"ntdll.dll", "NtWriteVirtualMemory", reinterpret_cast<void*>(&Write)},
    {L"ntdll.dll", "NtReadVirtualMemory", reinterpret_cast<void*>(&Read)},
    {L"ntdll.dll", "NtFreeVirtualMemory", reinterpret_cast<void*>(&Free)},
    {L"ntdll.dll", "NtUnmapViewOfSection", reinterpret_cast<void*>(&Unmap)},
    {L"ntdll.dll", "NtUnmapViewOfSectionEx", reinterpret_cast<void*>(&UnmapEx)},
    {L"ntdll.dll", "NtAllocateVirtualMemory", reinterpret_cast<void*>(&Allocate)},
    {L"ntdll.dll", "NtAllocateVirtualMemoryEx", reinterpret_cast<void*>(&AllocateEx)},
    {L"ntdll.dll", "NtMapViewOfSection", reinterpret_cast<void*>(&Map)},
    {L"ntdll.dll", "NtMapViewOfSectionEx", reinterpret_cast<void*>(&MapEx)},
    {L"ntdll.dll", "NtQueryVirtualMemory", reinterpret_cast<void*>(&Query)},
    {L"ntdll.dll", "LdrLoadDll", reinterpret_cast<void*>(&LoadDll)},
    {L"ntdll.dll", "NtSetContextThread", reinterpret_cast<void*>(&SetContextThread)},
    {L"ntdll.dll", "RtlAddVectoredExceptionHandler", reinterpret_cast<void*>(&AddVectoredHandler)},
    {L"ntdll.dll", "NtCreateUserProcess", reinterpret_cast<void*>(&CreateUserProcess)}
};
static_assert(sizeof(bindings) / sizeof(bindings[0]) == static_cast<size_t>(lihuat::NativeGate::WinProtect));
}

const lihuat::NativeGateBinding* lihuat::NativeSystemBindings() { return bindings; }
