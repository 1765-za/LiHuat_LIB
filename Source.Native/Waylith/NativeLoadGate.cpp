#include "NativeLoadGate.h"
#include "ClrSuspension.h"
#include "EntryMemory.h"
#include "NativeAuthority.h"
#include "NativeMemoryOwnership.h"
#include "NativeWriteScope.h"
#include "../ThirdParty/MinHook/src/hde/hde64.h"
#include <algorithm>
#include <atomic>
#include <cstring>
#include <cwchar>
#include <string>
#include <vector>

namespace {
constexpr size_t MaxScanFileBytes = 32u * 1024u * 1024u;
constexpr size_t BlockedRingCapacity = 32;

struct BlockedLoadSlot {
    std::atomic<uint64_t> sequence{0};
    uint32_t flags = 0;
    uint32_t pathChars = 0;
    wchar_t path[260]{};
};

struct BlockedLoadRecord {
    uint64_t sequence;
    uint32_t flags;
    uint32_t pathChars;
    wchar_t path[260];
};
static_assert(sizeof(BlockedLoadRecord) == 536, "BlockedLoadRecord ABI mismatch");

struct TrustedRoots {
    wchar_t winDir[260]{};
    size_t winLen = 0;
    wchar_t progFiles[260]{};
    size_t progLen = 0;
    wchar_t progFiles86[260]{};
    size_t prog86Len = 0;
    wchar_t progData[260]{};
    size_t progDataLen = 0;
    wchar_t steamDir[260]{};
    size_t steamLen = 0;
    wchar_t gameDir[260]{};
    size_t gameLen = 0;
    wchar_t selfVersionDir[512]{};
    size_t selfVersionLen = 0;
    wchar_t tempDir[260]{};
    size_t tempLen = 0;
    wchar_t localTempDir[260]{};
    size_t localTempLen = 0;
};

std::atomic<uint32_t> loadGateMode{0};
std::atomic<uint64_t> blockedCount{0};
std::atomic<uint64_t> blockedNextSeq{0};
BlockedLoadSlot blockedRing[BlockedRingCapacity];

SRWLOCK allowedRootsLock = SRWLOCK_INIT;
std::vector<std::wstring> allowedModRoots;

SRWLOCK blockedRootsLock = SRWLOCK_INIT;
std::vector<std::wstring> blockedModRoots;

TrustedRoots trustedRoots;
INIT_ONCE trustedRootsOnce = INIT_ONCE_STATIC_INIT;

thread_local bool inLoadGate = false;

wchar_t FoldLower(wchar_t c) noexcept {
    if (c == L'/') return L'\\';
    return (c >= L'A' && c <= L'Z') ? static_cast<wchar_t>(c - L'A' + L'a') : c;
}

void AppendTrailingSlash(wchar_t* buf, size_t cap, size_t& len) {
    if (len > 0 && len + 1 < cap && buf[len - 1] != L'\\' && buf[len - 1] != L'/') {
        buf[len++] = L'\\';
        buf[len] = L'\0';
    }
}

bool EqualsAsciiIgnoreCase(const wchar_t* text, size_t len, const wchar_t* expected, size_t expectedLen) noexcept {
    if (!text || len != expectedLen) return false;
    for (size_t i = 0; i < len; ++i) {
        if (FoldLower(text[i]) != expected[i]) return false;
    }
    return true;
}

const wchar_t* StripDevicePrefix(const wchar_t* text, size_t& len) noexcept {
    if (len >= 4 && text[0] == L'\\' && text[1] == L'\\' && text[2] == L'?' && text[3] == L'\\') {
        text += 4;
        len -= 4;
    }
    return text;
}

bool StartsWithNormalized(const wchar_t* text, size_t len, const wchar_t* prefix, size_t prefixLen) noexcept {
    if (!text || !prefix || prefixLen == 0) return false;
    text = StripDevicePrefix(text, len);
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

BOOL CALLBACK InitTrustedRoots(PINIT_ONCE, PVOID, PVOID*) {
    UINT wn = GetSystemWindowsDirectoryW(trustedRoots.winDir, 258);
    if (wn > 0 && wn < 258) {
        trustedRoots.winLen = wn;
        AppendTrailingSlash(trustedRoots.winDir, 260, trustedRoots.winLen);
    }
    DWORD pn = GetEnvironmentVariableW(L"ProgramFiles", trustedRoots.progFiles, 258);
    if (pn > 0 && pn < 258) {
        trustedRoots.progLen = pn;
        AppendTrailingSlash(trustedRoots.progFiles, 260, trustedRoots.progLen);
    }
    DWORD pn86 = GetEnvironmentVariableW(L"ProgramFiles(x86)", trustedRoots.progFiles86, 258);
    if (pn86 > 0 && pn86 < 258) {
        trustedRoots.prog86Len = pn86;
        AppendTrailingSlash(trustedRoots.progFiles86, 260, trustedRoots.prog86Len);
    }
    DWORD pd = GetEnvironmentVariableW(L"ProgramData", trustedRoots.progData, 258);
    if (pd > 0 && pd < 258) {
        trustedRoots.progDataLen = pd;
        AppendTrailingSlash(trustedRoots.progData, 260, trustedRoots.progDataLen);
    }
    static const wchar_t* const steamProbes[] = {
        L"steamclient64.dll", L"tier0_s64.dll", L"vstdlib_s64.dll",
        L"gameoverlayrenderer64.dll", L"SteamOverlayVulkanLayer64.dll"
    };
    for (const wchar_t* probe : steamProbes) {
        HMODULE hm = GetModuleHandleW(probe);
        if (!hm) continue;
        DWORD sn = GetModuleFileNameW(hm, trustedRoots.steamDir, 258);
        if (sn > 0 && sn < 258) {
            if (wchar_t* slash = std::wcsrchr(trustedRoots.steamDir, L'\\')) {
                trustedRoots.steamLen = static_cast<size_t>(slash - trustedRoots.steamDir + 1);
                trustedRoots.steamDir[trustedRoots.steamLen] = L'\0';
                break;
            }
        }
    }
    DWORD tn = GetTempPathW(258, trustedRoots.tempDir);
    if (tn > 0 && tn < 258) {
        trustedRoots.tempLen = tn;
        AppendTrailingSlash(trustedRoots.tempDir, 260, trustedRoots.tempLen);
    }
    wchar_t localApp[240]{};
    DWORD lan = GetEnvironmentVariableW(L"LOCALAPPDATA", localApp, 238);
    if (lan > 0 && lan < 238) {
        size_t lLen = lan;
        AppendTrailingSlash(localApp, 240, lLen);
        if (lLen + 5 < 258) {
            std::wmemcpy(trustedRoots.localTempDir, localApp, lLen);
            std::wmemcpy(trustedRoots.localTempDir + lLen, L"Temp\\", 6);
            trustedRoots.localTempLen = lLen + 5;
        }
    }
    DWORD gn = GetModuleFileNameW(nullptr, trustedRoots.gameDir, 258);
    if (gn > 0 && gn < 258) {
        if (wchar_t* slash = std::wcsrchr(trustedRoots.gameDir, L'\\')) {
            trustedRoots.gameLen = static_cast<size_t>(slash - trustedRoots.gameDir + 1);
            trustedRoots.gameDir[trustedRoots.gameLen] = L'\0';
        }
    }
    HMODULE self = nullptr;
    if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        reinterpret_cast<LPCWSTR>(&InitTrustedRoots), &self) && self) {
        DWORD sn = GetModuleFileNameW(self, trustedRoots.selfVersionDir, 510);
        if (sn > 0 && sn < 510) {
            trustedRoots.selfVersionDir[sn] = L'\0';
            if (wchar_t* slash = std::wcsrchr(trustedRoots.selfVersionDir, L'\\')) {
                *slash = L'\0';
                if (wchar_t* parent = std::wcsrchr(trustedRoots.selfVersionDir, L'\\')) {
                    if (EqualsAsciiIgnoreCase(parent + 1, std::wcslen(parent + 1), L"native", 6)) {
                        *(parent + 1) = L'\0';
                    } else {
                        *slash = L'\\';
                        *(slash + 1) = L'\0';
                    }
                }
                trustedRoots.selfVersionLen = std::wcslen(trustedRoots.selfVersionDir);
            }
        }
    }
    return TRUE;
}

bool IsTrustedSystemOrHostPath(const wchar_t* fullPath, size_t len) noexcept {
    InitOnceExecuteOnce(&trustedRootsOnce, InitTrustedRoots, nullptr, nullptr);
    if (StartsWithNormalized(fullPath, len, trustedRoots.winDir, trustedRoots.winLen)) return true;
    if (StartsWithNormalized(fullPath, len, trustedRoots.progFiles, trustedRoots.progLen)) return true;
    if (StartsWithNormalized(fullPath, len, trustedRoots.progFiles86, trustedRoots.prog86Len)) return true;
    if (StartsWithNormalized(fullPath, len, trustedRoots.progData, trustedRoots.progDataLen)) return true;
    if (StartsWithNormalized(fullPath, len, trustedRoots.selfVersionDir, trustedRoots.selfVersionLen)) return true;
    if (StartsWithNormalized(fullPath, len, trustedRoots.gameDir, trustedRoots.gameLen)) {
        size_t strippedLen = len;
        const wchar_t* stripped = StripDevicePrefix(fullPath, strippedLen);
        const wchar_t* rel = stripped + trustedRoots.gameLen;
        size_t relLen = strippedLen - trustedRoots.gameLen;
        if (!StartsWithNormalized(rel, relLen, L"mods\\", 5) && !ContainsNormalized(rel, relLen, L"\\mods\\", 6))
            return true;
    }
    if (trustedRoots.steamLen > 0 && StartsWithNormalized(fullPath, len, trustedRoots.steamDir, trustedRoots.steamLen)) {
        size_t strippedLen = len;
        const wchar_t* stripped = StripDevicePrefix(fullPath, strippedLen);
        const wchar_t* rel = stripped + trustedRoots.steamLen;
        size_t relLen = strippedLen - trustedRoots.steamLen;
        if (!StartsWithNormalized(rel, relLen, L"steamapps\\", 10)
            && !ContainsNormalized(rel, relLen, L"\\steamapps\\", 11)
            && !StartsWithNormalized(rel, relLen, L"mods\\", 5)
            && !ContainsNormalized(rel, relLen, L"\\mods\\", 6))
            return true;
    }
    return false;
}

bool IsAllowedModRootPath(const wchar_t* fullPath, size_t len) {
    AcquireSRWLockShared(&allowedRootsLock);
    bool allowed = false;
    for (const std::wstring& root : allowedModRoots) {
        if (StartsWithNormalized(fullPath, len, root.c_str(), root.size())) {
            allowed = true;
            break;
        }
    }
    ReleaseSRWLockShared(&allowedRootsLock);
    return allowed;
}

bool IsBlockedModRootPath(const wchar_t* fullPath, size_t len) {
    AcquireSRWLockShared(&blockedRootsLock);
    bool blocked = false;
    for (const std::wstring& root : blockedModRoots) {
        if (StartsWithNormalized(fullPath, len, root.c_str(), root.size())) {
            blocked = true;
            break;
        }
    }
    ReleaseSRWLockShared(&blockedRootsLock);
    return blocked;
}

bool IsNuclearNativeTargetPath(const wchar_t* fullPath, size_t len) {
    if (IsTrustedSystemOrHostPath(fullPath, len)) return false;
    if (IsAllowedModRootPath(fullPath, len)) return false;
    if (IsBlockedModRootPath(fullPath, len)) return true;
    if (StartsWithNormalized(fullPath, len, trustedRoots.gameDir, trustedRoots.gameLen)) {
        size_t strippedLen = len;
        const wchar_t* stripped = StripDevicePrefix(fullPath, strippedLen);
        const wchar_t* rel = stripped + trustedRoots.gameLen;
        size_t relLen = strippedLen - trustedRoots.gameLen;
        if (StartsWithNormalized(rel, relLen, L"mods\\", 5) || ContainsNormalized(rel, relLen, L"\\mods\\", 6))
            return true;
    }
    if (ContainsNormalized(fullPath, len, L"\\workshop\\content\\294100\\", 25)) return true;
    if (ContainsNormalized(fullPath, len, L"\\mods\\", 6)) return true;
    if (ContainsNormalized(fullPath, len, L"\\rimworld by ludeon studios\\", 28)) return true;
    if (trustedRoots.tempLen > 0 && StartsWithNormalized(fullPath, len, trustedRoots.tempDir, trustedRoots.tempLen))
        return true;
    if (trustedRoots.localTempLen > 0 && StartsWithNormalized(fullPath, len, trustedRoots.localTempDir, trustedRoots.localTempLen))
        return true;
    return false;
}

void RecordBlockedLoad(const wchar_t* fullPath, size_t len, uint32_t flags) noexcept {
    blockedCount.fetch_add(1, std::memory_order_relaxed);
    uint64_t seq = blockedNextSeq.fetch_add(1, std::memory_order_relaxed) + 1;
    BlockedLoadSlot& slot = blockedRing[static_cast<size_t>((seq - 1) % BlockedRingCapacity)];
    slot.sequence.store(0, std::memory_order_release);
    slot.flags = flags;
    size_t copyChars = len < 259 ? len : 259;
    slot.pathChars = static_cast<uint32_t>(copyChars);
    if (copyChars > 0) std::wmemcpy(slot.path, fullPath, copyChars);
    slot.path[copyChars] = L'\0';
    slot.sequence.store(seq, std::memory_order_release);
}

bool SafeReadUnicodeString(const lihuat::LoaderUnicodeString* src, wchar_t* dst, size_t cap, size_t& outLen) noexcept {
    __try {
        if (!src || !src->Buffer || src->Length == 0) return false;
        size_t chars = src->Length / sizeof(wchar_t);
        if (chars == 0 || chars >= cap) return false;
        std::wmemcpy(dst, src->Buffer, chars);
        dst[chars] = L'\0';
        outLen = chars;
        return true;
    } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
        return false;
    }
}

bool SafeCopySearchPath(PCWSTR dllPath, wchar_t* dst, size_t cap) noexcept {
    uintptr_t raw = reinterpret_cast<uintptr_t>(dllPath);
    // On Windows 8+, LdrLoadDll's first parameter can encode LOAD_LIBRARY_SEARCH_* flags when low bit is set
    // or pointer < 0x10000. Only dereference when it is a genuine user-mode string pointer.
    if (raw < 0x10000 || (raw & 1u) != 0) return false;
    __try {
        size_t len = 0;
        while (len + 1 < cap && dllPath[len] != L'\0') {
            dst[len] = dllPath[len];
            ++len;
        }
        if (len == 0 || dllPath[len] != L'\0') return false;
        dst[len] = L'\0';
        return true;
    } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
        return false;
    }
}

bool HasPathSeparatorOrDrive(const wchar_t* name, size_t len) noexcept {
    for (size_t i = 0; i < len; ++i) {
        if (name[i] == L'\\' || name[i] == L'/' || name[i] == L':') return true;
    }
    return false;
}

bool RvaToOffset(uint32_t rva, const IMAGE_SECTION_HEADER* sections, uint16_t numSections, size_t fileSize, size_t& outOffset) noexcept {
    for (uint16_t i = 0; i < numSections; ++i) {
        const auto& sec = sections[i];
        uint32_t span = sec.Misc.VirtualSize > sec.SizeOfRawData ? sec.Misc.VirtualSize : sec.SizeOfRawData;
        if (rva >= sec.VirtualAddress && rva < sec.VirtualAddress + span) {
            size_t delta = static_cast<size_t>(rva - sec.VirtualAddress);
            if (delta >= sec.SizeOfRawData) return false;
            size_t off = static_cast<size_t>(sec.PointerToRawData) + delta;
            if (off >= fileSize) return false;
            outOffset = off;
            return true;
        }
    }
    return false;
}

bool ReadAsciiCString(const uint8_t* data, size_t fileSize, size_t offset, char* outBuf, size_t cap) noexcept {
    if (offset >= fileSize || cap == 0) return false;
    size_t i = 0;
    while (i + 1 < cap && offset + i < fileSize) {
        uint8_t ch = data[offset + i];
        if (ch == 0) {
            outBuf[i] = '\0';
            return i > 0;
        }
        if (ch < 0x20 || ch > 0x7E) return false;
        outBuf[i] = static_cast<char>(ch);
        ++i;
    }
    return false;
}

bool EqualsAscii(const char* a, const char* b) noexcept {
    return std::strcmp(a, b) == 0;
}

bool ContainsBytes(const uint8_t* haystack, size_t hayLen, const char* needle) noexcept {
    size_t nLen = std::strlen(needle);
    if (nLen == 0 || hayLen < nLen) return false;
    const auto* n = reinterpret_cast<const uint8_t*>(needle);
    const uint8_t first = n[0];
    size_t limit = hayLen - nLen;
    for (size_t i = 0; i <= limit; ++i) {
        if (haystack[i] == first && std::memcmp(haystack + i, n, nLen) == 0) return true;
    }
    return false;
}

void ClassifyApiName(const char* name, bool& hasVp, bool& hasFlush, bool& hasNtMem, bool& hasDebugVeh) noexcept {
    if (EqualsAscii(name, "VirtualProtect")) { hasVp = true; return; }
    if (EqualsAscii(name, "FlushInstructionCache")) { hasFlush = true; return; }
    static const char* const ntMemApis[] = {
        "NtProtectVirtualMemory", "ZwProtectVirtualMemory",
        "NtWriteVirtualMemory", "ZwWriteVirtualMemory",
        "NtAllocateVirtualMemory", "ZwAllocateVirtualMemory",
        "NtFreeVirtualMemory", "ZwFreeVirtualMemory",
        "NtUnmapViewOfSection", "ZwUnmapViewOfSection",
        "VirtualProtectEx", "WriteProcessMemory",
        "CreateRemoteThread", "CreateRemoteThreadEx"
    };
    for (const char* api : ntMemApis) {
        if (EqualsAscii(name, api)) { hasNtMem = true; return; }
    }
    static const char* const debugVehApis[] = {
        "NtSetContextThread", "ZwSetContextThread",
        "SetThreadContext",
        "RtlAddVectoredExceptionHandler", "AddVectoredExceptionHandler"
    };
    for (const char* api : debugVehApis) {
        if (EqualsAscii(name, api)) { hasDebugVeh = true; return; }
    }
}

bool HasSyscallPrologueBefore(const uint8_t* code, size_t pos) noexcept {
    size_t start = pos > 28 ? pos - 28 : 0;
    for (size_t i = start; i + 3 <= pos; ++i) {
        // Windows x64 syscall ABI requires mov r10, rcx (4C 8B D1 or 49 89 CA)
        if ((code[i] == 0x4C && code[i + 1] == 0x8B && code[i + 2] == 0xD1)
            || (code[i] == 0x49 && code[i + 1] == 0x89 && code[i + 2] == 0xCA))
            return true;
    }
    for (size_t i = start; i + 5 <= pos; ++i) {
        // mov eax, <16-bit SSN> (B8 lo hi 00 00) right before syscall/int 2e
        if (code[i] == 0xB8 && code[i + 3] == 0x00 && code[i + 4] == 0x00 && (code[i + 1] | code[i + 2]) != 0)
            return true;
    }
    return false;
}

bool StraddledByPriorInstruction(const uint8_t* code, size_t size, size_t pos) noexcept {
    // Check if an instruction starting 1..6 bytes earlier legitimately decodes across pos without error
    // AND lands on a clean instruction boundary after pos+2.
    size_t backMax = pos < 6 ? pos : 6;
    for (size_t back = 1; back <= backMax; ++back) {
        size_t s = pos - back;
        uint8_t window[16]{};
        size_t avail = size - s;
        std::memcpy(window, code + s, avail < 16 ? avail : 16);
        hde64s hs{};
        unsigned len = hde64_disasm(window, &hs);
        if (len > back + 1 && (hs.flags & F_ERROR) == 0 && s + len <= size) {
            // Confirm next instruction after s+len also decodes cleanly.
            if (s + len == size) return true;
            uint8_t nextWin[16]{};
            size_t nextAvail = size - (s + len);
            std::memcpy(nextWin, code + s + len, nextAvail < 16 ? nextAvail : 16);
            hde64s hs2{};
            unsigned len2 = hde64_disasm(nextWin, &hs2);
            if (len2 > 0 && (hs2.flags & F_ERROR) == 0) return true;
        }
    }
    return false;
}

bool ScanDataSectionForEmbeddedSyscallStub(const uint8_t* data, size_t size) noexcept {
    // Catch attackers storing direct-syscall shellcode arrays in .rdata/.data to copy into RWX at runtime:
    // require BOTH Windows x64 syscall ABI (mov r10, rcx: 4C 8B D1 or 49 89 CA) within 20 bytes before
    // 0F 05 / CD 2E AND an immediate ret (C3 / C2) after, ensuring virtually zero false positives.
    if (size < 6) return false;
    for (size_t pos = 3; pos + 3 <= size; ++pos) {
        bool isSyscall = (data[pos] == 0x0F && data[pos + 1] == 0x05);
        bool isInt2e = (data[pos] == 0xCD && data[pos + 1] == 0x2E);
        if (!isSyscall && !isInt2e) continue;
        uint8_t nextByte = data[pos + 2];
        if (nextByte != 0xC3 && nextByte != 0xC2) continue;
        size_t start = pos > 20 ? pos - 20 : 0;
        for (size_t i = start; i + 3 <= pos; ++i) {
            if ((data[i] == 0x4C && data[i + 1] == 0x8B && data[i + 2] == 0xD1)
                || (data[i] == 0x49 && data[i + 1] == 0x89 && data[i + 2] == 0xCA))
                return true;
        }
    }
    return false;
}

bool ScanExecutableSectionForSyscall(const uint8_t* code, size_t size) noexcept {
    // Pattern-anchored scan immune to linear-sweep desynchronization across jump/constant tables.
    if (size < 2) return false;
    for (size_t pos = 0; pos + 2 <= size; ++pos) {
        bool isSyscall = (code[pos] == 0x0F && (code[pos + 1] == 0x05 || code[pos + 1] == 0x34));
        bool isInt2e = (code[pos] == 0xCD && code[pos + 1] == 0x2E);
        if (!isSyscall && !isInt2e) continue;

        // Strongest signal: Windows x64 syscall ABI prologue (mov r10, rcx / mov eax, SSN) immediately precedes it.
        if (HasSyscallPrologueBefore(code, pos)) return true;

        // Fallback signal: standalone syscall/int 2e followed by ret/jmp/nop/int3/rex and not straddled by an earlier operand.
        uint8_t nextByte = (pos + 2 < size) ? code[pos + 2] : 0xC3;
        bool nextEpilogue = nextByte == 0xC3 || nextByte == 0xC2 || nextByte == 0xE9 || nextByte == 0xEB
            || nextByte == 0x90 || nextByte == 0xCC;
        if (nextEpilogue && !StraddledByPriorInstruction(code, size, pos)) return true;
    }
    return false;
}

uint32_t InspectPeDiskFeatures(const wchar_t* fullPath) {
    HANDLE file = CreateFileW(fullPath, GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return 0;

    LARGE_INTEGER fileSizeLi{};
    if (!GetFileSizeEx(file, &fileSizeLi) || fileSizeLi.QuadPart < 64
        || static_cast<uint64_t>(fileSizeLi.QuadPart) > MaxScanFileBytes) {
        CloseHandle(file);
        return 0;
    }
    const size_t fileSize = static_cast<size_t>(fileSizeLi.QuadPart);
    std::vector<uint8_t> data;
    try { data.resize(fileSize); }
    catch (...) { CloseHandle(file); return 0; }

    size_t totalRead = 0;
    while (totalRead < fileSize) {
        DWORD chunk = static_cast<DWORD>(fileSize - totalRead > 0x400000 ? 0x400000 : fileSize - totalRead);
        DWORD got = 0;
        if (!ReadFile(file, data.data() + totalRead, chunk, &got, nullptr) || got == 0) {
            CloseHandle(file);
            return 0;
        }
        totalRead += got;
    }
    CloseHandle(file);

    const uint8_t* raw = data.data();
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(raw);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < 0) return 0;
    size_t ntOff = static_cast<size_t>(dos->e_lfanew);
    if (ntOff + sizeof(DWORD) + sizeof(IMAGE_FILE_HEADER) + sizeof(WORD) > fileSize) return 0;
    if (*reinterpret_cast<const DWORD*>(raw + ntOff) != IMAGE_NT_SIGNATURE) return 0;

    const auto* fh = reinterpret_cast<const IMAGE_FILE_HEADER*>(raw + ntOff + sizeof(DWORD));
    size_t optOff = ntOff + sizeof(DWORD) + sizeof(IMAGE_FILE_HEADER);
    uint16_t magic = *reinterpret_cast<const uint16_t*>(raw + optOff);
    bool isPe64 = (magic == IMAGE_NT_OPTIONAL_HDR64_MAGIC);
    bool isPe32 = (magic == IMAGE_NT_OPTIONAL_HDR32_MAGIC);
    if (!isPe64 && !isPe32) return 0;

    size_t ddOffset = optOff + (isPe64 ? offsetof(IMAGE_OPTIONAL_HEADER64, DataDirectory) : offsetof(IMAGE_OPTIONAL_HEADER32, DataDirectory));
    uint32_t numDd = isPe64
        ? reinterpret_cast<const IMAGE_OPTIONAL_HEADER64*>(raw + optOff)->NumberOfRvaAndSizes
        : reinterpret_cast<const IMAGE_OPTIONAL_HEADER32*>(raw + optOff)->NumberOfRvaAndSizes;
    if (numDd > IMAGE_NUMBEROF_DIRECTORY_ENTRIES) numDd = IMAGE_NUMBEROF_DIRECTORY_ENTRIES;
    size_t secOff = optOff + fh->SizeOfOptionalHeader;
    if (secOff + static_cast<size_t>(fh->NumberOfSections) * sizeof(IMAGE_SECTION_HEADER) > fileSize) return 0;
    const auto* sections = reinterpret_cast<const IMAGE_SECTION_HEADER*>(raw + secOff);
    const auto* dd = reinterpret_cast<const IMAGE_DATA_DIRECTORY*>(raw + ddOffset);

    // Pure IL-only managed assemblies carry no native x64 code sections; skip native static PE gating.
    if (numDd > IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR && dd[IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR].VirtualAddress != 0) {
        size_t corOff = 0;
        if (RvaToOffset(dd[IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR].VirtualAddress, sections, fh->NumberOfSections, fileSize, corOff)
            && corOff + sizeof(IMAGE_COR20_HEADER) <= fileSize) {
            const auto* cor = reinterpret_cast<const IMAGE_COR20_HEADER*>(raw + corOff);
            if ((cor->Flags & COMIMAGE_FLAGS_ILONLY) != 0) return 0;
        }
    }

    uint32_t flags = 0;
    bool hasVp = false, hasFlush = false, hasNtMem = false, hasDebugVeh = false;

    // 1. Scan executable code sections for direct syscall / sysenter / int 2Eh instructions,
    //    and non-executable data sections for embedded direct-syscall shellcode stubs.
    for (uint16_t i = 0; i < fh->NumberOfSections; ++i) {
        const auto& sec = sections[i];
        if (sec.SizeOfRawData == 0 || static_cast<size_t>(sec.PointerToRawData) >= fileSize) continue;
        size_t secLen = sec.SizeOfRawData;
        if (static_cast<size_t>(sec.PointerToRawData) + secLen > fileSize)
            secLen = fileSize - sec.PointerToRawData;
        bool exec = (sec.Characteristics & (IMAGE_SCN_MEM_EXECUTE | IMAGE_SCN_CNT_CODE)) != 0;
        if (exec ? ScanExecutableSectionForSyscall(raw + sec.PointerToRawData, secLen)
                 : ScanDataSectionForEmbeddedSyscallStub(raw + sec.PointerToRawData, secLen)) {
            flags |= lihuat::NativeLoadBlock_DirectSyscall;
            break;
        }
    }

    // 2. Scan standard Import Directory.
    if (numDd > IMAGE_DIRECTORY_ENTRY_IMPORT && dd[IMAGE_DIRECTORY_ENTRY_IMPORT].VirtualAddress != 0) {
        size_t impOff = 0;
        if (RvaToOffset(dd[IMAGE_DIRECTORY_ENTRY_IMPORT].VirtualAddress, sections, fh->NumberOfSections, fileSize, impOff)) {
            for (size_t pos = impOff; pos + sizeof(IMAGE_IMPORT_DESCRIPTOR) <= fileSize; pos += sizeof(IMAGE_IMPORT_DESCRIPTOR)) {
                const auto* desc = reinterpret_cast<const IMAGE_IMPORT_DESCRIPTOR*>(raw + pos);
                if (!desc->OriginalFirstThunk && !desc->Name && !desc->FirstThunk) break;
                uint32_t thunkRva = desc->OriginalFirstThunk ? desc->OriginalFirstThunk : desc->FirstThunk;
                size_t thunkOff = 0;
                if (!RvaToOffset(thunkRva, sections, fh->NumberOfSections, fileSize, thunkOff)) continue;
                size_t step = isPe64 ? 8 : 4;
                for (size_t t = thunkOff; t + step <= fileSize; t += step) {
                    uint64_t val = isPe64
                        ? *reinterpret_cast<const uint64_t*>(raw + t)
                        : *reinterpret_cast<const uint32_t*>(raw + t);
                    if (val == 0) break;
                    if (isPe64 ? ((val & (1ULL << 63)) != 0) : ((val & (1ULL << 31)) != 0)) continue;
                    size_t ibnOff = 0;
                    if (!RvaToOffset(static_cast<uint32_t>(val & 0x7FFFFFFFu), sections, fh->NumberOfSections, fileSize, ibnOff)) continue;
                    char fnName[128]{};
                    if (ReadAsciiCString(raw, fileSize, ibnOff + 2, fnName, sizeof(fnName)))
                        ClassifyApiName(fnName, hasVp, hasFlush, hasNtMem, hasDebugVeh);
                }
            }
        }
    }

    // 3. Scan Delay-Load Import Directory.
    if (numDd > IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT && dd[IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT].VirtualAddress != 0) {
        size_t dOff = 0;
        if (RvaToOffset(dd[IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT].VirtualAddress, sections, fh->NumberOfSections, fileSize, dOff)) {
            for (size_t pos = dOff; pos + sizeof(IMAGE_DELAYLOAD_DESCRIPTOR) <= fileSize; pos += sizeof(IMAGE_DELAYLOAD_DESCRIPTOR)) {
                const auto* desc = reinterpret_cast<const IMAGE_DELAYLOAD_DESCRIPTOR*>(raw + pos);
                if (!desc->DllNameRVA && !desc->ImportNameTableRVA) break;
                size_t thunkOff = 0;
                if (!RvaToOffset(desc->ImportNameTableRVA, sections, fh->NumberOfSections, fileSize, thunkOff)) continue;
                size_t step = isPe64 ? 8 : 4;
                for (size_t t = thunkOff; t + step <= fileSize; t += step) {
                    uint64_t val = isPe64
                        ? *reinterpret_cast<const uint64_t*>(raw + t)
                        : *reinterpret_cast<const uint32_t*>(raw + t);
                    if (val == 0) break;
                    if (isPe64 ? ((val & (1ULL << 63)) != 0) : ((val & (1ULL << 31)) != 0)) continue;
                    size_t ibnOff = 0;
                    if (!RvaToOffset(static_cast<uint32_t>(val & 0x7FFFFFFFu), sections, fh->NumberOfSections, fileSize, ibnOff)) continue;
                    char fnName[128]{};
                    if (ReadAsciiCString(raw, fileSize, ibnOff + 2, fnName, sizeof(fnName)))
                        ClassifyApiName(fnName, hasVp, hasFlush, hasNtMem, hasDebugVeh);
                }
            }
        }
    }

    // 4. Scan raw ASCII strings for GetProcAddress-resolved NT tamper / VEH / HWBP / CoreCLR internals.
    static const char* const dynamicNtMemStrings[] = {
        "NtProtectVirtualMemory", "ZwProtectVirtualMemory",
        "NtWriteVirtualMemory", "ZwWriteVirtualMemory",
        "NtUnmapViewOfSection", "ZwUnmapViewOfSection",
        "VirtualProtectEx", "WriteProcessMemory", "CreateRemoteThread"
    };
    for (const char* s : dynamicNtMemStrings) {
        if (ContainsBytes(raw, fileSize, s)) { hasNtMem = true; break; }
    }
    static const char* const dynamicDebugVehStrings[] = {
        "NtSetContextThread", "ZwSetContextThread", "SetThreadContext",
        "RtlAddVectoredExceptionHandler", "AddVectoredExceptionHandler"
    };
    for (const char* s : dynamicDebugVehStrings) {
        if (ContainsBytes(raw, fileSize, s)) { hasDebugVeh = true; break; }
    }

    bool hasClrInternal = ContainsBytes(raw, fileSize, "coreclr.dll")
        || ContainsBytes(raw, fileSize, "clrjit.dll")
        || ContainsBytes(raw, fileSize, "ICorProfiler");
    if (hasClrInternal && (hasVp || hasFlush || ContainsBytes(raw, fileSize, "VirtualProtect") || ContainsBytes(raw, fileSize, "FlushInstructionCache")))
        flags |= lihuat::NativeLoadBlock_ClrInternalTamper;

    if (hasNtMem) flags |= lihuat::NativeLoadBlock_NtMemoryTamper;
    if (hasDebugVeh) flags |= lihuat::NativeLoadBlock_DebugOrVehHijack;
    if (hasVp && hasFlush) flags |= lihuat::NativeLoadBlock_CodePatchingNative;
    return flags;
}
}

bool lihuat::AllowNativeDllLoad(PCWSTR dllPath, const LoaderUnicodeString* dllName) {
    uint32_t mode = loadGateMode.load(std::memory_order_acquire);
    if (mode == 0 || NativeWriteAuthorized() || inLoadGate) return true;

    struct ReentrancyGuard {
        ReentrancyGuard() noexcept { inLoadGate = true; }
        ~ReentrancyGuard() { inLoadGate = false; }
    } guard;

    wchar_t rawName[520]{};
    size_t rawLen = 0;
    if (!SafeReadUnicodeString(dllName, rawName, 520, rawLen)) return true;

    wchar_t fullPath[520]{};
    size_t fullLen = 0;
    if (!HasPathSeparatorOrDrive(rawName, rawLen)) {
        // Fast path: already-loaded trusted system/host module (e.g. kernel32.dll, user32.dll, vulkan-1.dll).
        if (HMODULE existing = GetModuleHandleW(rawName)) {
            DWORD modLen = GetModuleFileNameW(existing, fullPath, 518);
            if (modLen > 0 && modLen < 518 && IsTrustedSystemOrHostPath(fullPath, modLen))
                return true;
        }
        wchar_t searchPathBuf[1024]{};
        PCWSTR searchPath = SafeCopySearchPath(dllPath, searchPathBuf, 1024) ? searchPathBuf : nullptr;
        DWORD found = SearchPathW(searchPath, rawName, L".dll", 518, fullPath, nullptr);
        if (found == 0 || found >= 518) {
            if (searchPath) found = SearchPathW(nullptr, rawName, L".dll", 518, fullPath, nullptr);
            if (found == 0 || found >= 518) return true; // Let OS loader resolve API sets / probing misses.
        }
        fullLen = found;
    } else {
        DWORD norm = GetFullPathNameW(rawName, 518, fullPath, nullptr);
        if (norm == 0 || norm >= 518) return true;
        fullLen = norm;
        DWORD attrs = GetFileAttributesW(fullPath);
        if (attrs == INVALID_FILE_ATTRIBUTES || (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0)
            return true; // Non-existent probe path; let CoreCLR continue probing.
    }

    if (IsTrustedSystemOrHostPath(fullPath, fullLen)) return true;

    // Nuclear Mode (bit 1): reject ANY native DLL outside trusted system/host/whitelisted-mod roots.
    if ((mode & 2u) != 0 && !IsAllowedModRootPath(fullPath, fullLen)) {
        RecordBlockedLoad(fullPath, fullLen, NativeLoadBlock_NuclearNonWhitelist);
        return false;
    }

    // Strict Native Mode (bit 0): static PE feature gate before DllMain executes.
    if ((mode & 1u) != 0) {
        uint32_t flags = InspectPeDiskFeatures(fullPath);
        if (flags != 0) {
            RecordBlockedLoad(fullPath, fullLen, flags);
            return false;
        }
    }

    return true;
}

#define API extern "C" __declspec(dllexport)

API int __cdecl LihuatNative_ConfigureNativeLoadGate(uint64_t authority, uint32_t mode) {
    if (!lihuat::Authorized(authority) || mode > 3u) return 0;
    InitOnceExecuteOnce(&trustedRootsOnce, InitTrustedRoots, nullptr, nullptr);
    loadGateMode.store(mode, std::memory_order_release);
    return 1;
}

API int __cdecl LihuatNative_SetAllowedNativeRoots(uint64_t authority, const wchar_t* multiSzPaths, uint32_t charCount) {
    if (!lihuat::Authorized(authority)) return 0;
    std::vector<std::wstring> next;
    try {
        if (multiSzPaths && charCount > 0) {
            size_t pos = 0;
            while (pos < charCount) {
                size_t start = pos;
                while (pos < charCount && multiSzPaths[pos] != L'\0') ++pos;
                size_t segLen = pos - start;
                if (segLen > 0) {
                    std::wstring entry(multiSzPaths + start, segLen);
                    for (wchar_t& ch : entry) ch = FoldLower(ch);
                    if (entry.back() != L'\\') entry.push_back(L'\\');
                    next.push_back(std::move(entry));
                }
                ++pos;
            }
        }
    } catch (...) { return 0; }
    AcquireSRWLockExclusive(&allowedRootsLock);
    allowedModRoots.swap(next);
    ReleaseSRWLockExclusive(&allowedRootsLock);
    return 1;
}

API int __cdecl LihuatNative_SetBlockedNativeRoots(uint64_t authority, const wchar_t* multiSzPaths, uint32_t charCount) {
    if (!lihuat::Authorized(authority)) return 0;
    std::vector<std::wstring> next;
    try {
        if (multiSzPaths && charCount > 0) {
            size_t pos = 0;
            while (pos < charCount) {
                size_t start = pos;
                while (pos < charCount && multiSzPaths[pos] != L'\0') ++pos;
                size_t segLen = pos - start;
                if (segLen > 0) {
                    std::wstring entry(multiSzPaths + start, segLen);
                    for (wchar_t& ch : entry) ch = FoldLower(ch);
                    if (entry.back() != L'\\') entry.push_back(L'\\');
                    next.push_back(std::move(entry));
                }
                ++pos;
            }
        }
    } catch (...) { return 0; }
    AcquireSRWLockExclusive(&blockedRootsLock);
    blockedModRoots.swap(next);
    ReleaseSRWLockExclusive(&blockedRootsLock);
    return 1;
}

API uint64_t __cdecl LihuatNative_BlockedNativeLoadCount(uint64_t authority) {
    if (!lihuat::Authorized(authority)) return 0;
    return blockedCount.load(std::memory_order_acquire);
}

API int __cdecl LihuatNative_ReadBlockedNativeLoads(uint64_t authority, BlockedLoadRecord* records, uint32_t capacity, uint32_t* outCount) {
    if (!lihuat::Authorized(authority)) return -10;
    if (outCount && !lihuat::NativeOutputAllowed(outCount, sizeof(uint32_t))) return -12;
    if (capacity > 0 && (!records || capacity > (SIZE_MAX / sizeof(BlockedLoadRecord))
        || !lihuat::NativeOutputAllowed(records, static_cast<size_t>(capacity) * sizeof(BlockedLoadRecord)))) return -12;
    if (outCount) *outCount = 0;
    uint32_t written = 0;
    for (size_t i = 0; i < BlockedRingCapacity && written < capacity; ++i) {
        const BlockedLoadSlot& slot = blockedRing[i];
        uint64_t seq1 = slot.sequence.load(std::memory_order_acquire);
        if (seq1 == 0) continue;
        BlockedLoadRecord temp{};
        temp.sequence = seq1;
        temp.flags = slot.flags;
        temp.pathChars = slot.pathChars < 260 ? slot.pathChars : 259;
        std::wmemcpy(temp.path, slot.path, temp.pathChars);
        temp.path[temp.pathChars] = L'\0';
        std::atomic_thread_fence(std::memory_order_acquire);
        if (slot.sequence.load(std::memory_order_acquire) != seq1) continue;
        records[written++] = temp;
    }
    if (outCount) *outCount = written;
    return 1;
}

namespace {
INIT_ONCE allReturnStubOnce = INIT_ONCE_STATIC_INIT;
uint8_t* allReturnStubPage = nullptr;

// x64 Windows ABI universal zero-return stub:
//   0F 57 C0 : xorps xmm0, xmm0  (zero float / double / __m128 return)
//   31 C0    : xor eax, eax      (zero void / bool / int / long / ptr / HRESULT return)
//   C3       : ret
constexpr uint8_t kAllReturnStub6[6] = { 0x0F, 0x57, 0xC0, 0x31, 0xC0, 0xC3 };
constexpr uint8_t kAllReturnStub3[3] = { 0x31, 0xC0, 0xC3 };
constexpr uint8_t kAllReturnStub1[1] = { 0xC3 };

BOOL CALLBACK InitAllReturnStub(PINIT_ONCE, PVOID, PVOID*) {
    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return FALSE;
    void* page = VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!page) return FALSE;
    std::memcpy(page, kAllReturnStub6, sizeof(kAllReturnStub6));
    DWORD oldProt = 0;
    if (!VirtualProtect(page, 4096, PAGE_EXECUTE_READ, &oldProt)) {
        VirtualFree(page, 0, MEM_RELEASE);
        return FALSE;
    }
    FlushInstructionCache(GetCurrentProcess(), page, sizeof(kAllReturnStub6));
    allReturnStubPage = static_cast<uint8_t*>(page);
    return TRUE;
}

uint8_t* GetNativeAllReturnStub() noexcept {
    InitOnceExecuteOnce(&allReturnStubOnce, InitAllReturnStub, nullptr, nullptr);
    return allReturnStubPage;
}

bool IsTrustedCodeAddress(const void* addr) noexcept {
    if (!addr) return true;
    HMODULE mod = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        reinterpret_cast<LPCWSTR>(addr), &mod) || !mod) {
        return false; // Dynamic JIT / stub heap page (not a system/host PE image)
    }
    wchar_t modPath[520]{};
    DWORD len = GetModuleFileNameW(mod, modPath, 518);
    if (len == 0 || len >= 518) return true; // Fail safe: do not touch unknown image
    return IsTrustedSystemOrHostPath(modPath, len);
}

struct ExportEntrySpan {
    uint32_t rva;
    uint32_t secEnd;
};

bool CollectExecutableExportsSafe(HMODULE mod, bool& outIsIlOnly, std::vector<ExportEntrySpan>& outExports) noexcept {
    outIsIlOnly = false;
    __try {
        auto* base = reinterpret_cast<const uint8_t*>(mod);
        const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
        if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < static_cast<LONG>(sizeof(IMAGE_DOS_HEADER)))
            return false;
        const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
        if (nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC)
            return false;
        const auto& opt = nt->OptionalHeader;
        if (opt.NumberOfRvaAndSizes > IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR) {
            const auto& clrDir = opt.DataDirectory[IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR];
            if (clrDir.VirtualAddress != 0 && clrDir.Size >= sizeof(IMAGE_COR20_HEADER)) {
                const auto* cor = reinterpret_cast<const IMAGE_COR20_HEADER*>(base + clrDir.VirtualAddress);
                if ((cor->Flags & COMIMAGE_FLAGS_ILONLY) != 0) {
                    outIsIlOnly = true;
                    return true;
                }
            }
        }
        if (opt.NumberOfRvaAndSizes <= IMAGE_DIRECTORY_ENTRY_EXPORT) return true;
        const auto& expDir = opt.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXPORT];
        if (expDir.VirtualAddress == 0 || expDir.Size < sizeof(IMAGE_EXPORT_DIRECTORY)) return true;
        const auto* exp = reinterpret_cast<const IMAGE_EXPORT_DIRECTORY*>(base + expDir.VirtualAddress);
        if (exp->NumberOfFunctions == 0 || exp->AddressOfFunctions == 0) return true;
        const auto* sections = IMAGE_FIRST_SECTION(nt);
        uint16_t secCount = nt->FileHeader.NumberOfSections;
        const auto* funcs = reinterpret_cast<const uint32_t*>(base + exp->AddressOfFunctions);
        uint32_t expStart = expDir.VirtualAddress;
        uint32_t expEnd = expDir.VirtualAddress + expDir.Size;
        for (uint32_t i = 0; i < exp->NumberOfFunctions; ++i) {
            uint32_t rva = funcs[i];
            if (rva == 0) continue;
            if (rva >= expStart && rva < expEnd) continue; // Forwarded export string
            for (uint16_t s = 0; s < secCount; ++s) {
                const auto& sec = sections[s];
                if ((sec.Characteristics & (IMAGE_SCN_MEM_EXECUTE | IMAGE_SCN_CNT_CODE)) == 0) continue;
                uint32_t secSize = sec.Misc.VirtualSize > sec.SizeOfRawData ? sec.Misc.VirtualSize : sec.SizeOfRawData;
                if (rva >= sec.VirtualAddress && rva < sec.VirtualAddress + secSize) {
                    outExports.push_back({ rva, sec.VirtualAddress + secSize });
                    break;
                }
            }
        }
        return true;
    } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
        return false;
    }
}

bool PatchExportEntrySafe(uint8_t* fn, const uint8_t* stub, size_t stubLen) noexcept {
    __try {
        if (std::memcmp(fn, stub, stubLen) == 0 || fn[0] == 0xC3) return false;
        if (stubLen >= 3 && std::memcmp(fn, kAllReturnStub3, 3) == 0) return false;
        DWORD oldProt = 0;
        if (!VirtualProtect(fn, stubLen, PAGE_EXECUTE_READWRITE, &oldProt)) return false;
        std::memcpy(fn, stub, stubLen);
        DWORD ignored = 0;
        VirtualProtect(fn, stubLen, oldProt, &ignored);
        FlushInstructionCache(GetCurrentProcess(), fn, stubLen);
        return true;
    } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
        return false;
    }
}
}

extern "C" int __cdecl LihuatNative_SuspensionReady();

API int __cdecl LihuatNative_NuclearAllReturnNativeModules(
    uint64_t authority, uint32_t* outModules, uint32_t* outExports, wchar_t* outNames, uint32_t namesCap) {
    if (!lihuat::Authorized(authority)) return -10;
    if ((loadGateMode.load(std::memory_order_acquire) & 2u) == 0) return 0;
    if (outModules && !lihuat::NativeOutputAllowed(outModules, sizeof(uint32_t))) return -12;
    if (outExports && !lihuat::NativeOutputAllowed(outExports, sizeof(uint32_t))) return -12;
    if (outNames && namesCap > 0
        && (namesCap > (SIZE_MAX / sizeof(wchar_t))
            || !lihuat::NativeOutputAllowed(outNames, static_cast<size_t>(namesCap) * sizeof(wchar_t)))) return -12;
    if (outModules) *outModules = 0;
    if (outExports) *outExports = 0;
    if (outNames && namesCap > 0) outNames[0] = L'\0';

    InitOnceExecuteOnce(&trustedRootsOnce, InitTrustedRoots, nullptr, nullptr);

    using EnumModulesExFn = BOOL(WINAPI*)(HANDLE, HMODULE*, DWORD, LPDWORD, DWORD);
    auto enumModulesEx = reinterpret_cast<EnumModulesExFn>(
        GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "K32EnumProcessModulesEx"));
    if (!enumModulesEx) return 0;

    std::vector<HMODULE> modules(512);
    DWORD needed = 0;
    if (!enumModulesEx(GetCurrentProcess(), modules.data(), static_cast<DWORD>(modules.size() * sizeof(HMODULE)), &needed, 0x02 /*LIST_MODULES_64BIT*/))
        return 0;
    if (needed > modules.size() * sizeof(HMODULE)) {
        modules.resize(needed / sizeof(HMODULE) + 64);
        if (!enumModulesEx(GetCurrentProcess(), modules.data(), static_cast<DWORD>(modules.size() * sizeof(HMODULE)), &needed, 0x02))
            return 0;
    }
    size_t modCount = needed / sizeof(HMODULE);

    struct TargetModule {
        HMODULE mod;
        std::wstring fileName;
        std::vector<ExportEntrySpan> exports;
    };
    std::vector<TargetModule> targets;
    for (size_t i = 0; i < modCount; ++i) {
        HMODULE mod = modules[i];
        if (!mod) continue;
        wchar_t modPath[520]{};
        DWORD len = GetModuleFileNameW(mod, modPath, 518);
        if (len == 0 || len >= 518) continue;
        // Strictly scope already-loaded machine-code Allreturn to non-whitelisted mod/dropped native DLLs,
        // never touching OS/Steam/Vulkan/driver/third-party host overlays.
        if (!IsNuclearNativeTargetPath(modPath, len)) continue;

        bool isIlOnly = false;
        std::vector<ExportEntrySpan> exports;
        if (!CollectExecutableExportsSafe(mod, isIlOnly, exports) || isIlOnly || exports.empty()) continue;

        std::sort(exports.begin(), exports.end(), [](const ExportEntrySpan& a, const ExportEntrySpan& b) {
            return a.rva < b.rva;
        });
        exports.erase(std::unique(exports.begin(), exports.end(), [](const ExportEntrySpan& a, const ExportEntrySpan& b) {
            return a.rva == b.rva;
        }), exports.end());
        const wchar_t* baseName = std::wcsrchr(modPath, L'\\');
        std::wstring name = baseName ? (baseName + 1) : modPath;
        targets.push_back({ mod, std::move(name), std::move(exports) });
    }

    if (targets.empty()) return 1;

    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return 0;
    bool useStw = LihuatNative_SuspensionReady() != 0;
    if (useStw && !lihuat::BeginCodeWrite()) return 0;

    uint32_t patchedMods = 0;
    uint32_t patchedExps = 0;
    std::wstring joinedNames;
    {
        lihuat::PageProtectGuard pageLock;
        for (const TargetModule& tm : targets) {
            auto* base = reinterpret_cast<uint8_t*>(tm.mod);
            uint32_t modHits = 0;
            for (size_t e = 0; e < tm.exports.size(); ++e) {
                uint32_t rva = tm.exports[e].rva;
                uint32_t bound = tm.exports[e].secEnd;
                if (e + 1 < tm.exports.size() && tm.exports[e + 1].rva < bound)
                    bound = tm.exports[e + 1].rva;
                uint32_t avail = bound > rva ? (bound - rva) : 0;
                uint8_t* fn = base + rva;
                if (avail == 0 || lihuat::NativeWritesOverlap(fn, avail < 6 ? avail : 6)) continue;
                const uint8_t* stub = avail >= 6 ? kAllReturnStub6 : (avail >= 3 ? kAllReturnStub3 : kAllReturnStub1);
                size_t stubLen = avail >= 6 ? sizeof(kAllReturnStub6) : (avail >= 3 ? sizeof(kAllReturnStub3) : sizeof(kAllReturnStub1));
                if (PatchExportEntrySafe(fn, stub, stubLen)) {
                    ++modHits;
                    ++patchedExps;
                }
            }
            if (modHits > 0) {
                ++patchedMods;
                if (!joinedNames.empty()) joinedNames.push_back(L',');
                joinedNames.append(tm.fileName);
            }
        }
    }

    if (useStw) lihuat::EndCodeWrite();
    if (outModules) *outModules = patchedMods;
    if (outExports) *outExports = patchedExps;
    if (outNames && namesCap > 0 && !joinedNames.empty()) {
        size_t copyLen = joinedNames.size() < static_cast<size_t>(namesCap - 1)
            ? joinedNames.size() : static_cast<size_t>(namesCap - 1);
        std::wmemcpy(outNames, joinedNames.c_str(), copyLen);
        outNames[copyLen] = L'\0';
    }
    return 1;
}

API int __cdecl LihuatNative_NuclearAllReturnPrecodeBatch(uint64_t authority, void* const* precodes, uint32_t count, uint32_t* outPatched) {
    if (!lihuat::Authorized(authority)) return -10;
    if ((loadGateMode.load(std::memory_order_acquire) & 2u) == 0) return 0;
    if (outPatched && !lihuat::NativeOutputAllowed(outPatched, sizeof(uint32_t))) return -12;
    if (outPatched) *outPatched = 0;
    if (count == 0) return 1;
    if (!precodes) return -12;

    uint8_t* stub = GetNativeAllReturnStub();
    if (!stub) return 0;

    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return 0;
    bool useStw = LihuatNative_SuspensionReady() != 0;
    if (useStw && !lihuat::BeginCodeWrite()) return 0;

    uint32_t patched = 0;
    for (uint32_t i = 0; i < count; ++i) {
        void* precode = precodes[i];
        if (!precode || lihuat::NativeWritesOverlap(precode, 8)) continue;
        void** slot = nullptr;
        uint8_t* body = nullptr;
        bool pending = false;
        bool ok = lihuat::CodeEntry(precode, slot, body, nullptr, &pending);
        if (slot != nullptr && !lihuat::NativeWritesOverlap(slot, sizeof(void*))) {
            void* cur = nullptr;
            if (lihuat::TryCopy(slot, &cur, sizeof(cur))) {
                if (cur == stub) continue;
                if (lihuat::WriteSlotAtomic(slot, cur, stub)) {
                    ++patched;
                    continue;
                }
            }
        }
        // CoreCLR .NET 10 P/Invoke & NDirect methods commonly start with a direct StubPrecode:
        //   4C 8B 15 <disp32> (mov r10, [rip+...])
        //   FF 25    <disp32> (jmp [rip+...])
        auto* entry = static_cast<uint8_t*>(precode);
        uint8_t head[16]{};
        if (lihuat::Readable(entry, 16, true) && lihuat::TryCopy(entry, head, 16)
            && head[0] == 0x4C && head[1] == 0x8B && head[2] == 0x15
            && head[7] == 0xFF && head[8] == 0x25) {
            int32_t disp = 0;
            std::memcpy(&disp, head + 9, sizeof(disp));
            auto** stubSlot = reinterpret_cast<void**>(entry + 13 + disp);
            if ((reinterpret_cast<uintptr_t>(stubSlot) & 7u) == 0
                && lihuat::Readable(stubSlot, sizeof(void*))
                && !lihuat::NativeWritesOverlap(stubSlot, sizeof(void*))) {
                void* cur = nullptr;
                if (lihuat::TryCopy(stubSlot, &cur, sizeof(cur))) {
                    if (cur == stub) continue;
                    if (lihuat::WriteSlotAtomic(stubSlot, cur, stub)) {
                        ++patched;
                        continue;
                    }
                }
            }
        }
        uint8_t* directTarget = (ok && body != nullptr) ? body : entry;
        if (directTarget != nullptr
            && lihuat::Readable(directTarget, 8, true)
            && !lihuat::NativeWritesOverlap(directTarget, 8)
            && !IsTrustedCodeAddress(directTarget)) {
            lihuat::PageProtectGuard pageLock;
            if (PatchExportEntrySafe(directTarget, kAllReturnStub6, sizeof(kAllReturnStub6))) {
                ++patched;
            }
        }
    }

    if (useStw) lihuat::EndCodeWrite();
    if (outPatched) *outPatched = patched;
    return 1;
}
