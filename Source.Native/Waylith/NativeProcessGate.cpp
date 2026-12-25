#include "NativeProcessGate.h"
#include "NativeAuthority.h"
#include "NativeMemoryOwnership.h"
#include "NativeWriteScope.h"
#include <winternl.h>
#include <atomic>
#include <cstring>
#include <cwchar>

namespace {
constexpr size_t BlockedProcessRingCapacity = 32;
constexpr size_t MaxEnvScanBytes = 256u * 1024u;
constexpr size_t MaxBaselineDangerEntries = 32;

struct BlockedProcessSlot {
    uint64_t sequence = 0;
    uint32_t flags = 0;
    uint32_t pathChars = 0;
    wchar_t path[260]{};
};

struct BlockedProcessRecord {
    uint64_t sequence;
    uint32_t flags;
    uint32_t pathChars;
    wchar_t path[260];
};
static_assert(sizeof(BlockedProcessRecord) == 536, "BlockedProcessRecord ABI mismatch");

struct BaselineDangerEnvEntry {
    wchar_t text[520]{};
    size_t keyLen = 0;
    size_t totalLen = 0;
};

struct ProcessTrustedRoots {
    wchar_t winDir[260]{};
    size_t winLen = 0;
    wchar_t progFiles[260]{};
    size_t progLen = 0;
    wchar_t progFiles86[260]{};
    size_t prog86Len = 0;
    wchar_t steamDir[260]{};
    size_t steamLen = 0;
    wchar_t gameDir[260]{};
    size_t gameLen = 0;
    wchar_t gameExe[520]{};
    size_t gameExeLen = 0;
    wchar_t tempDir[260]{};
    size_t tempLen = 0;
    wchar_t localTempDir[260]{};
    size_t localTempLen = 0;
    BaselineDangerEnvEntry baselineDanger[MaxBaselineDangerEntries]{};
    size_t baselineDangerCount = 0;
};

std::atomic<uint32_t> processGateMode{0};
std::atomic<uint64_t> blockedProcessCount{0};
SRWLOCK blockedProcessLock = SRWLOCK_INIT;
uint64_t blockedProcessNextSeq = 0;
BlockedProcessSlot blockedProcessRing[BlockedProcessRingCapacity];

ProcessTrustedRoots procRoots;
INIT_ONCE procRootsOnce = INIT_ONCE_STATIC_INIT;

DWORD restartAuthTlsSlot = TLS_OUT_OF_INDEXES;
INIT_ONCE restartAuthTlsOnce = INIT_ONCE_STATIC_INIT;
thread_local bool inProcessGate = false;

BOOL CALLBACK InitRestartAuthTls(PINIT_ONCE, PVOID, PVOID*) {
    restartAuthTlsSlot = TlsAlloc();
    return restartAuthTlsSlot != TLS_OUT_OF_INDEXES;
}

uintptr_t ReadRestartAuthDepth() noexcept {
    if (restartAuthTlsSlot == TLS_OUT_OF_INDEXES) return 0;
    DWORD err = GetLastError();
    uintptr_t depth = reinterpret_cast<uintptr_t>(TlsGetValue(restartAuthTlsSlot));
    SetLastError(err);
    return depth;
}

bool WriteRestartAuthDepth(uintptr_t depth) noexcept {
    InitOnceExecuteOnce(&restartAuthTlsOnce, InitRestartAuthTls, nullptr, nullptr);
    if (restartAuthTlsSlot == TLS_OUT_OF_INDEXES) return false;
    DWORD err = GetLastError();
    bool ok = TlsSetValue(restartAuthTlsSlot, reinterpret_cast<LPVOID>(depth)) != FALSE;
    SetLastError(err);
    return ok;
}

wchar_t FoldLower(wchar_t c) noexcept {
    if (c == L'/') return L'\\';
    return (c >= L'A' && c <= L'Z') ? static_cast<wchar_t>(c - L'A' + L'a') : c;
}

void AppendSlash(wchar_t* buf, size_t cap, size_t& len) {
    if (len > 0 && len + 1 < cap && buf[len - 1] != L'\\' && buf[len - 1] != L'/') {
        buf[len++] = L'\\';
        buf[len] = L'\0';
    }
}

const wchar_t* StripNtPrefix(const wchar_t* text, size_t& len) noexcept {
    if (len >= 4 && text[0] == L'\\' && (text[1] == L'?' || text[1] == L'\\') && text[2] == L'?' && text[3] == L'\\') {
        text += 4;
        len -= 4;
    }
    return text;
}

bool EqualsNormalized(const wchar_t* a, size_t aLen, const wchar_t* b, size_t bLen) noexcept {
    if (!a || !b) return false;
    a = StripNtPrefix(a, aLen);
    b = StripNtPrefix(b, bLen);
    if (aLen != bLen || aLen == 0) return false;
    for (size_t i = 0; i < aLen; ++i) {
        if (FoldLower(a[i]) != FoldLower(b[i])) return false;
    }
    return true;
}

bool StartsWithNormalized(const wchar_t* text, size_t len, const wchar_t* prefix, size_t prefixLen) noexcept {
    if (!text || !prefix || prefixLen == 0) return false;
    text = StripNtPrefix(text, len);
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

bool EqualsAsciiLower(const wchar_t* text, size_t len, const wchar_t* expected) noexcept {
    if (!text || !expected) return false;
    size_t eLen = std::wcslen(expected);
    if (len != eLen) return false;
    for (size_t i = 0; i < len; ++i) {
        if (FoldLower(text[i]) != expected[i]) return false;
    }
    return true;
}

bool StartsWithAsciiLower(const wchar_t* text, size_t len, const wchar_t* prefix) noexcept {
    if (!text || !prefix) return false;
    size_t pLen = std::wcslen(prefix);
    if (len < pLen) return false;
    for (size_t i = 0; i < pLen; ++i) {
        if (FoldLower(text[i]) != prefix[i]) return false;
    }
    return true;
}

bool IsDangerousEnvEntry(const wchar_t* entry, size_t len) noexcept;

void CaptureStartupBaselineEnvSafe() noexcept {
    __try {
        auto* peb = reinterpret_cast<const uint8_t*>(__readgsqword(0x60));
        if (!peb) return;
        const auto* curParams = *reinterpret_cast<const uint8_t* const*>(peb + 0x20);
        if (!curParams) return;
        const auto* env = *reinterpret_cast<const wchar_t* const*>(curParams + 0x80);
        size_t envBytes = *reinterpret_cast<const size_t*>(curParams + 0x3F0);
        if (!env) return;
        size_t maxChars = envBytes / sizeof(wchar_t);
        if (maxChars == 0 || maxChars > MaxEnvScanBytes / sizeof(wchar_t))
            maxChars = MaxEnvScanBytes / sizeof(wchar_t);
        size_t pos = 0;
        while (pos < maxChars && procRoots.baselineDangerCount < MaxBaselineDangerEntries) {
            if (env[pos] == L'\0') break;
            size_t start = pos;
            while (pos < maxChars && env[pos] != L'\0') ++pos;
            size_t entryLen = pos - start;
            if (entryLen > 0 && entryLen < 519 && IsDangerousEnvEntry(env + start, entryLen)) {
                size_t eqPos = 0;
                while (eqPos < entryLen && env[start + eqPos] != L'=') ++eqPos;
                if (eqPos > 0 && eqPos < entryLen) {
                    BaselineDangerEnvEntry& dst = procRoots.baselineDanger[procRoots.baselineDangerCount++];
                    std::wmemcpy(dst.text, env + start, entryLen);
                    dst.text[entryLen] = L'\0';
                    dst.keyLen = eqPos;
                    dst.totalLen = entryLen;
                }
            }
            if (pos < maxChars) ++pos;
        }
    } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
    }
}

bool MatchesStartupBaselineEntry(const wchar_t* entry, size_t len) noexcept {
    if (!entry || len == 0 || procRoots.baselineDangerCount == 0) return false;
    size_t eqPos = 0;
    while (eqPos < len && entry[eqPos] != L'=') ++eqPos;
    if (eqPos == 0 || eqPos >= len) return false;
    for (size_t i = 0; i < procRoots.baselineDangerCount; ++i) {
        const BaselineDangerEnvEntry& base = procRoots.baselineDanger[i];
        if (base.keyLen != eqPos || base.totalLen != len) continue;
        bool keyMatch = true;
        for (size_t k = 0; k < eqPos; ++k) {
            if (FoldLower(entry[k]) != FoldLower(base.text[k])) { keyMatch = false; break; }
        }
        if (!keyMatch) continue;
        if (std::wmemcmp(entry + eqPos + 1, base.text + eqPos + 1, len - eqPos - 1) == 0)
            return true;
    }
    return false;
}

BOOL CALLBACK InitProcRoots(PINIT_ONCE, PVOID, PVOID*) {
    UINT wn = GetSystemWindowsDirectoryW(procRoots.winDir, 258);
    if (wn > 0 && wn < 258) { procRoots.winLen = wn; AppendSlash(procRoots.winDir, 260, procRoots.winLen); }
    DWORD pn = GetEnvironmentVariableW(L"ProgramFiles", procRoots.progFiles, 258);
    if (pn > 0 && pn < 258) { procRoots.progLen = pn; AppendSlash(procRoots.progFiles, 260, procRoots.progLen); }
    DWORD pn86 = GetEnvironmentVariableW(L"ProgramFiles(x86)", procRoots.progFiles86, 258);
    if (pn86 > 0 && pn86 < 258) { procRoots.prog86Len = pn86; AppendSlash(procRoots.progFiles86, 260, procRoots.prog86Len); }
    static const wchar_t* const steamProbes[] = {
        L"steamclient64.dll", L"tier0_s64.dll", L"vstdlib_s64.dll",
        L"gameoverlayrenderer64.dll", L"SteamOverlayVulkanLayer64.dll"
    };
    for (const wchar_t* probe : steamProbes) {
        HMODULE hm = GetModuleHandleW(probe);
        if (!hm) continue;
        DWORD sn = GetModuleFileNameW(hm, procRoots.steamDir, 258);
        if (sn > 0 && sn < 258) {
            if (wchar_t* slash = std::wcsrchr(procRoots.steamDir, L'\\')) {
                procRoots.steamLen = static_cast<size_t>(slash - procRoots.steamDir + 1);
                procRoots.steamDir[procRoots.steamLen] = L'\0';
                break;
            }
        }
    }
    DWORD gn = GetModuleFileNameW(nullptr, procRoots.gameExe, 518);
    if (gn > 0 && gn < 518) {
        procRoots.gameExe[gn] = L'\0';
        procRoots.gameExeLen = gn;
        if (wchar_t* slash = std::wcsrchr(procRoots.gameExe, L'\\')) {
            size_t dirLen = static_cast<size_t>(slash - procRoots.gameExe + 1);
            if (dirLen < 259) {
                std::wmemcpy(procRoots.gameDir, procRoots.gameExe, dirLen);
                procRoots.gameDir[dirLen] = L'\0';
                procRoots.gameLen = dirLen;
            }
        }
    }
    DWORD tn = GetTempPathW(258, procRoots.tempDir);
    if (tn > 0 && tn < 258) { procRoots.tempLen = tn; AppendSlash(procRoots.tempDir, 260, procRoots.tempLen); }
    wchar_t localApp[240]{};
    DWORD lan = GetEnvironmentVariableW(L"LOCALAPPDATA", localApp, 238);
    if (lan > 0 && lan < 238) {
        size_t lLen = lan;
        AppendSlash(localApp, 240, lLen);
        if (lLen + 5 < 258) {
            std::wmemcpy(procRoots.localTempDir, localApp, lLen);
            std::wmemcpy(procRoots.localTempDir + lLen, L"Temp\\", 6);
            procRoots.localTempLen = lLen + 5;
        }
    }
    CaptureStartupBaselineEnvSafe();
    return TRUE;
}

void RecordBlockedProcess(const wchar_t* path, size_t len, uint32_t flags) noexcept {
    AcquireSRWLockExclusive(&blockedProcessLock);
    uint64_t seq = ++blockedProcessNextSeq;
    BlockedProcessSlot& slot = blockedProcessRing[static_cast<size_t>((seq - 1) % BlockedProcessRingCapacity)];
    slot.sequence = seq;
    slot.flags = flags;
    size_t copyChars = len < 259 ? len : 259;
    slot.pathChars = static_cast<uint32_t>(copyChars);
    if (copyChars > 0 && path) std::wmemcpy(slot.path, path, copyChars);
    slot.path[copyChars] = L'\0';
    // Publish count strictly after the ring slot is completely populated.
    blockedProcessCount.store(seq, std::memory_order_release);
    ReleaseSRWLockExclusive(&blockedProcessLock);
}

bool IsZeroOrFalseValue(const wchar_t* val, size_t len) noexcept {
    if (len == 0) return true;
    if (len == 1 && val[0] == L'0') return true;
    return EqualsAsciiLower(val, len, L"false") || EqualsAsciiLower(val, len, L"off") || EqualsAsciiLower(val, len, L"no");
}

bool IsDangerousEnvEntry(const wchar_t* entry, size_t len) noexcept {
    const wchar_t* eq = nullptr;
    for (size_t i = 0; i < len; ++i) {
        if (entry[i] == L'=') { eq = entry + i; break; }
    }
    if (!eq || eq == entry) return false;
    size_t kLen = static_cast<size_t>(eq - entry);
    const wchar_t* val = eq + 1;
    size_t vLen = len - kLen - 1;

    // 1. Profiling enable flags: dangerous when set to any enabled value (non-zero/non-false).
    if (EqualsAsciiLower(entry, kLen, L"coreclr_enable_profiling")
        || EqualsAsciiLower(entry, kLen, L"cor_enable_profiling")
        || EqualsAsciiLower(entry, kLen, L"complus_enableprofiling")) {
        return !IsZeroOrFalseValue(val, vLen);
    }
    // 2. Profiler CLSID / DLL paths / startup hooks / additional deps / preload: dangerous when non-empty.
    if (EqualsAsciiLower(entry, kLen, L"coreclr_profiler")
        || StartsWithAsciiLower(entry, kLen, L"coreclr_profiler_path")
        || EqualsAsciiLower(entry, kLen, L"cor_profiler")
        || StartsWithAsciiLower(entry, kLen, L"cor_profiler_path")
        || EqualsAsciiLower(entry, kLen, L"complus_profiler")
        || StartsWithAsciiLower(entry, kLen, L"complus_profilerpath")
        || EqualsAsciiLower(entry, kLen, L"complus_startuphooks")
        || EqualsAsciiLower(entry, kLen, L"dotnet_startup_hooks")
        || EqualsAsciiLower(entry, kLen, L"dotnet_additional_deps")
        || EqualsAsciiLower(entry, kLen, L"ld_preload")) {
        return vLen > 0;
    }
    // 3. Disabling CoreCLR diagnostics IPC breaks dynamic profiler attachment on relaunch.
    if (EqualsAsciiLower(entry, kLen, L"dotnet_enablediagnostics")
        || EqualsAsciiLower(entry, kLen, L"dotnet_enablediagnostics_ipc")
        || EqualsAsciiLower(entry, kLen, L"complus_enablediagnostics")) {
        return vLen > 0 && IsZeroOrFalseValue(val, vLen);
    }
    return false;
}

bool ScanEnvironmentBlockSafe(const wchar_t* env, size_t maxBytes, bool& outPoisoned) noexcept {
    outPoisoned = false;
    if (!env) return true;
    __try {
        size_t maxChars = maxBytes / sizeof(wchar_t);
        if (maxChars == 0) maxChars = MaxEnvScanBytes / sizeof(wchar_t);
        if (maxChars > MaxEnvScanBytes / sizeof(wchar_t)) maxChars = MaxEnvScanBytes / sizeof(wchar_t);
        size_t pos = 0;
        while (pos < maxChars) {
            if (env[pos] == L'\0') break;
            size_t start = pos;
            while (pos < maxChars && env[pos] != L'\0') ++pos;
            size_t entryLen = pos - start;
            if (entryLen > 0 && IsDangerousEnvEntry(env + start, entryLen)
                && !MatchesStartupBaselineEntry(env + start, entryLen)) {
                outPoisoned = true;
                return true;
            }
            if (pos < maxChars) ++pos; // skip terminating NUL of this entry
        }
        return true;
    } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
        return false;
    }
}

bool ExtractProcessParametersSafe(PVOID processParameters, wchar_t* outImage, size_t imageCap, size_t& outImageLen,
    bool& outEnvPoisoned) noexcept {
    outImageLen = 0;
    outEnvPoisoned = false;
    if (!processParameters) return false;
    __try {
        const auto* base = static_cast<const uint8_t*>(processParameters);
        uint32_t maxLen = *reinterpret_cast<const uint32_t*>(base + 0x00);
        uint32_t flags = *reinterpret_cast<const uint32_t*>(base + 0x08);
        bool normalized = (flags & 0x01u) != 0;

        auto resolvePtr = [&](uintptr_t raw) -> const void* {
            if (!raw) return nullptr;
            if (!normalized && raw < maxLen) return base + raw;
            return reinterpret_cast<const void*>(raw);
        };

        // x64 RTL_USER_PROCESS_PARAMETERS: ImagePathName at 0x60, Environment at 0x80, EnvironmentSize at 0x3F0.
        const auto* imgUs = reinterpret_cast<const UNICODE_STRING*>(base + 0x60);
        if (imgUs->Length > 0 && imgUs->Buffer != nullptr) {
            const auto* buf = static_cast<const wchar_t*>(resolvePtr(reinterpret_cast<uintptr_t>(imgUs->Buffer)));
            size_t chars = imgUs->Length / sizeof(wchar_t);
            if (buf && chars > 0) {
                size_t copy = chars < (imageCap - 1) ? chars : (imageCap - 1);
                std::wmemcpy(outImage, buf, copy);
                outImage[copy] = L'\0';
                outImageLen = copy;
            }
        }

        uintptr_t rawEnv = *reinterpret_cast<const uintptr_t*>(base + 0x80);
        const auto* envPtr = static_cast<const wchar_t*>(resolvePtr(rawEnv));
        size_t envSize = 0;
        if (maxLen >= 0x3F8) {
            envSize = *reinterpret_cast<const size_t*>(base + 0x3F0);
        }
        if (!envPtr) {
            // Inherited from current process PEB environment when child params specify NULL.
            auto* peb = reinterpret_cast<const uint8_t*>(__readgsqword(0x60));
            if (peb) {
                const auto* curParams = *reinterpret_cast<const uint8_t* const*>(peb + 0x20);
                if (curParams) {
                    envPtr = *reinterpret_cast<const wchar_t* const*>(curParams + 0x80);
                    envSize = *reinterpret_cast<const size_t*>(curParams + 0x3F0);
                }
            }
        }
        bool poisoned = false;
        if (!ScanEnvironmentBlockSafe(envPtr, envSize, poisoned)) return false;
        outEnvPoisoned = poisoned;
        return true;
    } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
        return false;
    }
}

bool IsScriptOrLolbinExecutable(const wchar_t* imagePath, size_t len) noexcept {
    if (!imagePath || len == 0) return false;
    const wchar_t* base = imagePath;
    for (size_t i = len; i > 0; --i) {
        if (imagePath[i - 1] == L'\\' || imagePath[i - 1] == L'/') {
            base = imagePath + i;
            break;
        }
    }
    size_t bLen = static_cast<size_t>((imagePath + len) - base);
    static const wchar_t* const blockedHosts[] = {
        L"cmd.exe", L"powershell.exe", L"pwsh.exe", L"wscript.exe", L"cscript.exe",
        L"mshta.exe", L"rundll32.exe", L"regsvr32.exe", L"certutil.exe",
        L"wmic.exe", L"bitsadmin.exe", L"msiexec.exe", L"schtasks.exe", L"sc.exe"
    };
    for (const wchar_t* name : blockedHosts) {
        if (EqualsAsciiLower(base, bLen, name)) return true;
    }
    return false;
}

bool IsTrustedExternalHostPath(const wchar_t* fullPath, size_t len) noexcept {
    if (StartsWithNormalized(fullPath, len, procRoots.winDir, procRoots.winLen)) return true;
    if (StartsWithNormalized(fullPath, len, procRoots.progFiles, procRoots.progLen)) return true;
    if (StartsWithNormalized(fullPath, len, procRoots.progFiles86, procRoots.prog86Len)) return true;
    if (procRoots.steamLen > 0 && StartsWithNormalized(fullPath, len, procRoots.steamDir, procRoots.steamLen)) {
        size_t strippedLen = len;
        const wchar_t* stripped = StripNtPrefix(fullPath, strippedLen);
        const wchar_t* rel = stripped + procRoots.steamLen;
        size_t relLen = strippedLen - procRoots.steamLen;
        if (!StartsWithNormalized(rel, relLen, L"steamapps\\", 10)
            && !ContainsNormalized(rel, relLen, L"\\steamapps\\", 11)
            && !StartsWithNormalized(rel, relLen, L"mods\\", 5)
            && !ContainsNormalized(rel, relLen, L"\\mods\\", 6))
            return true;
    }
    return false;
}

bool IsModOrTempExecutablePath(const wchar_t* fullPath, size_t len) noexcept {
    if (ContainsNormalized(fullPath, len, L"\\mods\\", 6)) return true;
    if (ContainsNormalized(fullPath, len, L"\\workshop\\content\\294100\\", 25)) return true;
    if (ContainsNormalized(fullPath, len, L"\\rimworld by ludeon studios\\", 28)) return true;
    if (procRoots.tempLen > 0 && StartsWithNormalized(fullPath, len, procRoots.tempDir, procRoots.tempLen)) return true;
    if (procRoots.localTempLen > 0 && StartsWithNormalized(fullPath, len, procRoots.localTempDir, procRoots.localTempLen)) return true;
    return false;
}
}

bool lihuat::RestartProcessAuthorized() noexcept {
    return ReadRestartAuthDepth() > 0;
}

bool lihuat::AllowNativeProcessCreate(PVOID processParameters) {
    uint32_t mode = processGateMode.load(std::memory_order_acquire);
    if (mode == 0 || NativeWriteAuthorized() || inProcessGate) return true;

    struct Guard {
        Guard() noexcept { inProcessGate = true; }
        ~Guard() { inProcessGate = false; }
    } guard;

    InitOnceExecuteOnce(&procRootsOnce, InitProcRoots, nullptr, nullptr);

    wchar_t imagePath[520]{};
    size_t imageLen = 0;
    bool envPoisoned = false;
    if (!ExtractProcessParametersSafe(processParameters, imagePath, 520, imageLen, envPoisoned)) {
        RecordBlockedProcess(L"<unreadable>", 12, ProcessBlock_UnreadableParams);
        return false;
    }

    uint32_t denyFlags = 0;
    if (envPoisoned) denyFlags |= ProcessBlock_ClrEnvInjection;

    bool isSelfExe = imageLen > 0 && procRoots.gameExeLen > 0
        && EqualsNormalized(imagePath, imageLen, procRoots.gameExe, procRoots.gameExeLen);
    bool authorizedRestart = RestartProcessAuthorized();

    if (authorizedRestart && isSelfExe) {
        if (denyFlags != 0) {
            RecordBlockedProcess(imagePath, imageLen, denyFlags);
            return false;
        }
        return true;
    }

    if (isSelfExe) {
        denyFlags |= ProcessBlock_UnauthorizedSelfRestart;
    } else if ((mode & 2u) != 0) {
        denyFlags |= ProcessBlock_NuclearDenyAll;
    } else {
        if (IsScriptOrLolbinExecutable(imagePath, imageLen))
            denyFlags |= ProcessBlock_ScriptOrLolbinHost;
        if (imageLen == 0 || IsModOrTempExecutablePath(imagePath, imageLen)
            || !IsTrustedExternalHostPath(imagePath, imageLen))
            denyFlags |= ProcessBlock_UntrustedOrModExecutable;
    }

    if (denyFlags != 0) {
        RecordBlockedProcess(imagePath, imageLen, denyFlags);
        return false;
    }
    return true;
}

#define API extern "C" __declspec(dllexport)

API int __cdecl LihuatNative_ConfigureProcessGate(uint64_t authority, uint32_t mode) {
    if (!lihuat::Authorized(authority) || mode > 3u) return 0;
    InitOnceExecuteOnce(&procRootsOnce, InitProcRoots, nullptr, nullptr);
    InitOnceExecuteOnce(&restartAuthTlsOnce, InitRestartAuthTls, nullptr, nullptr);
    processGateMode.store(mode, std::memory_order_release);
    return 1;
}

API int __cdecl LihuatNative_SetRestartAuthorization(uint64_t authority, int enter) {
    if (!lihuat::Authorized(authority)) return -10;
    uintptr_t depth = ReadRestartAuthDepth();
    if (enter != 0) {
        return WriteRestartAuthDepth(depth + 1) ? 1 : 0;
    }
    return WriteRestartAuthDepth(depth > 0 ? depth - 1 : 0) ? 1 : 0;
}

API uint64_t __cdecl LihuatNative_BlockedProcessCount(uint64_t authority) {
    if (!lihuat::Authorized(authority)) return 0;
    return blockedProcessCount.load(std::memory_order_acquire);
}

API int __cdecl LihuatNative_ReadBlockedProcessLaunches(uint64_t authority, BlockedProcessRecord* records,
    uint32_t capacity, uint32_t* outCount) {
    if (!lihuat::Authorized(authority)) return -10;
    if (outCount && !lihuat::NativeOutputAllowed(outCount, sizeof(uint32_t))) return -12;
    if (capacity > 0 && (!records || capacity > (SIZE_MAX / sizeof(BlockedProcessRecord))
        || !lihuat::NativeOutputAllowed(records, static_cast<size_t>(capacity) * sizeof(BlockedProcessRecord)))) return -12;
    if (outCount) *outCount = 0;
    BlockedProcessRecord snapshot[BlockedProcessRingCapacity]{};
    uint32_t copied = 0;
    AcquireSRWLockShared(&blockedProcessLock);
    for (size_t i = 0; i < BlockedProcessRingCapacity; ++i) {
        const BlockedProcessSlot& slot = blockedProcessRing[i];
        if (slot.sequence == 0) continue;
        BlockedProcessRecord& dst = snapshot[copied++];
        dst.sequence = slot.sequence;
        dst.flags = slot.flags;
        dst.pathChars = slot.pathChars < 260 ? slot.pathChars : 259;
        std::wmemcpy(dst.path, slot.path, dst.pathChars);
        dst.path[dst.pathChars] = L'\0';
    }
    ReleaseSRWLockShared(&blockedProcessLock);

    uint32_t written = copied < capacity ? copied : capacity;
    for (uint32_t i = 0; i < written; ++i) {
        records[i] = snapshot[i];
    }
    if (outCount) *outCount = written;
    return 1;
}
