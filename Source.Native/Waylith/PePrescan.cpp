#include <windows.h>
#include <bcrypt.h>
#include "PePrescan.h"
#include "NativeAuthority.h"
#include "NativeMemoryOwnership.h"
#include "NativeWriteScope.h"
#include <algorithm>
#include <atomic>
#include <cstring>
#include <cwctype>
#include <deque>
#include <memory>
#include <string>
#include <unordered_map>
#include <vector>

namespace {

constexpr uint64_t MaxPeFileBytes = 256ULL * 1024ULL * 1024ULL;
constexpr uint64_t FileTimeToDotNetTicksOffset = 504911232000000000ULL;
constexpr uint32_t MaxMethodsPerModule = 131072u;
constexpr uint32_t MaxEdgesPerModule = 2097152u;

enum OpKind : uint8_t {
    OpInvalid = 0,
    OpNone = 1,
    OpI1 = 2,
    OpI2 = 3,
    OpI4 = 4,
    OpI8 = 5,
    OpBr1 = 6,
    OpBr4 = 7,
    OpSwitch = 8,
    OpMethod = 9,
};

struct OpTable {
    OpKind single[256]{};
    OpKind extended[256]{};
    constexpr OpTable() {
        for (int i = 0; i <= 0x0D; ++i) single[i] = OpNone;
        for (int i = 0x0E; i <= 0x13; ++i) single[i] = OpI1;
        for (int i = 0x14; i <= 0x1E; ++i) single[i] = OpNone;
        single[0x1F] = OpI1;
        single[0x20] = OpI4;
        single[0x21] = OpI8;
        single[0x22] = OpI4;
        single[0x23] = OpI8;
        single[0x25] = OpNone;
        single[0x26] = OpNone;
        single[0x27] = OpMethod; // jmp
        single[0x28] = OpMethod; // call
        single[0x29] = OpI4;     // calli (InlineSig)
        single[0x2A] = OpNone;
        for (int i = 0x2B; i <= 0x37; ++i) single[i] = OpBr1;
        for (int i = 0x38; i <= 0x44; ++i) single[i] = OpBr4;
        single[0x45] = OpSwitch;
        for (int i = 0x46; i <= 0x6E; ++i) single[i] = OpNone;
        single[0x6F] = OpMethod; // callvirt
        single[0x70] = OpI4;     // cpobj
        single[0x71] = OpI4;     // ldobj
        single[0x72] = OpI4;     // ldstr
        single[0x73] = OpMethod; // newobj
        single[0x74] = OpI4;     // castclass
        single[0x75] = OpI4;     // isinst
        single[0x76] = OpNone;   // conv.r.un
        single[0x79] = OpI4;     // unbox
        single[0x7A] = OpNone;   // throw
        for (int i = 0x7B; i <= 0x81; ++i) single[i] = OpI4; // ldfld..stobj
        for (int i = 0x82; i <= 0x8B; ++i) single[i] = OpNone;
        single[0x8C] = OpI4;     // box
        single[0x8D] = OpI4;     // newarr
        single[0x8E] = OpNone;   // ldlen
        single[0x8F] = OpI4;     // ldelema
        for (int i = 0x90; i <= 0xA2; ++i) single[i] = OpNone;
        single[0xA3] = OpI4;     // ldelem
        single[0xA4] = OpI4;     // stelem
        single[0xA5] = OpI4;     // unbox.any
        for (int i = 0xB3; i <= 0xC1; ++i) single[i] = OpNone;
        single[0xC2] = OpI4;     // refanyval
        single[0xC3] = OpNone;   // ckfinite
        single[0xC6] = OpI4;     // mkrefany
        single[0xD0] = OpI4;     // ldtoken
        for (int i = 0xD1; i <= 0xDC; ++i) single[i] = OpNone;
        single[0xDD] = OpBr4;    // leave
        single[0xDE] = OpBr1;    // leave.s
        single[0xDF] = OpNone;   // stind.i
        single[0xE0] = OpNone;   // conv.u

        extended[0x00] = OpNone; // arglist
        for (int i = 0x01; i <= 0x05; ++i) extended[i] = OpNone;
        extended[0x06] = OpMethod; // ldftn
        extended[0x07] = OpMethod; // ldvirtftn
        for (int i = 0x09; i <= 0x0E; ++i) extended[i] = OpI2; // ldarg..stloc
        extended[0x0F] = OpNone; // localloc
        extended[0x11] = OpNone; // endfilter
        extended[0x12] = OpI1;   // unaligned.
        extended[0x13] = OpNone; // volatile.
        extended[0x14] = OpNone; // tail.
        extended[0x15] = OpI4;   // initobj
        extended[0x16] = OpI4;   // constrained.
        extended[0x17] = OpNone; // cpblk
        extended[0x18] = OpNone; // initblk
        extended[0x1A] = OpNone; // rethrow
        extended[0x1C] = OpI4;   // sizeof
        extended[0x1D] = OpNone; // refanytype
        extended[0x1E] = OpNone; // readonly.
    }
};

constexpr OpTable kOpTable{};

struct Slice {
    const uint8_t* data = nullptr;
    size_t size = 0;

    bool Has(size_t offset, size_t count) const noexcept {
        return offset <= size && count <= size - offset;
    }
    bool U8(size_t offset, uint8_t& out) const noexcept {
        if (!Has(offset, 1)) return false;
        out = data[offset];
        return true;
    }
    bool U16(size_t offset, uint16_t& out) const noexcept {
        if (!Has(offset, 2)) return false;
        std::memcpy(&out, data + offset, 2);
        return true;
    }
    bool U32(size_t offset, uint32_t& out) const noexcept {
        if (!Has(offset, 4)) return false;
        std::memcpy(&out, data + offset, 4);
        return true;
    }
    bool I32(size_t offset, int32_t& out) const noexcept {
        if (!Has(offset, 4)) return false;
        std::memcpy(&out, data + offset, 4);
        return true;
    }
    bool U64(size_t offset, uint64_t& out) const noexcept {
        if (!Has(offset, 8)) return false;
        std::memcpy(&out, data + offset, 8);
        return true;
    }
};

struct SectionInfo {
    uint32_t virtualAddress;
    uint32_t rawSize;
    uint32_t rawPointer;
};

bool RvaToOffset(const std::vector<SectionInfo>& sections, uint32_t rva, size_t fileSize, size_t& outOffset) noexcept {
    for (const SectionInfo& s : sections) {
        if (rva >= s.virtualAddress && rva - s.virtualAddress < s.rawSize) {
            uint64_t offset = static_cast<uint64_t>(s.rawPointer) + (rva - s.virtualAddress);
            if (offset < fileSize) {
                outOffset = static_cast<size_t>(offset);
                return true;
            }
            return false;
        }
    }
    return false;
}

uint32_t IndexSize(uint32_t rows) noexcept { return rows < 65536u ? 2u : 4u; }

uint32_t CodedSize(const uint32_t rows[64], uint32_t bits, std::initializer_list<uint32_t> tables) noexcept {
    uint32_t limit = 1u << (16u - bits);
    for (uint32_t t : tables) {
        if (rows[t] >= limit) return 4u;
    }
    return 2u;
}

uint64_t Fnv1a64(const uint8_t* data, size_t length) noexcept {
    uint64_t hash = 14695981039346656037ULL;
    for (size_t i = 0; i < length; ++i) {
        hash = (hash ^ data[i]) * 1099511628211ULL;
    }
    return hash;
}

INIT_ONCE shaInitOnce = INIT_ONCE_STATIC_INIT;
BCRYPT_ALG_HANDLE shaAlg = nullptr;

BOOL CALLBACK InitSha256(PINIT_ONCE, PVOID, PVOID*) {
    return BCryptOpenAlgorithmProvider(&shaAlg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) >= 0 ? TRUE : FALSE;
}

bool ComputeSha256(const uint8_t* data, size_t size, uint8_t out[32]) noexcept {
    if (!InitOnceExecuteOnce(&shaInitOnce, InitSha256, nullptr, nullptr) || !shaAlg) return false;
    BCRYPT_HASH_HANDLE hash = nullptr;
    if (BCryptCreateHash(shaAlg, &hash, nullptr, 0, nullptr, 0, 0) < 0) return false;
    bool ok = true;
    size_t offset = 0;
    while (offset < size) {
        ULONG chunk = static_cast<ULONG>((std::min<size_t>)(size - offset, 64ULL * 1024ULL * 1024ULL));
        if (BCryptHashData(hash, const_cast<PUCHAR>(data + offset), chunk, 0) < 0) { ok = false; break; }
        offset += chunk;
    }
    if (ok && BCryptFinishHash(hash, out, 32, 0) < 0) ok = false;
    BCryptDestroyHash(hash);
    return ok;
}

struct WorkerScratch {
    std::vector<uint8_t> starts;
    std::vector<int64_t> branches;
    std::vector<lihuat::PeCallEdgeRecord> methodEdges;
    std::vector<SectionInfo> sections;
};

bool ScanIlBody(const uint8_t* body, uint32_t length, WorkerScratch& scratch,
    uint32_t& outIndirect, uint32_t& outFlags) {
    scratch.branches.clear();
    scratch.methodEdges.clear();
    outIndirect = 0;
    outFlags = lihuat::PeMethodFlagNone;
    if (!body) {
        outFlags = lihuat::PeMethodFlagInvalidIl;
        return false;
    }
    size_t maskBytes = (static_cast<size_t>(length) + 7u) >> 3u;
    if (scratch.starts.size() < maskBytes) scratch.starts.resize(maskBytes);
    if (maskBytes > 0) std::memset(scratch.starts.data(), 0, maskBytes);

    uint32_t pos = 0;
    while (pos < length) {
        uint32_t offset = pos;
        scratch.starts[offset >> 3u] |= static_cast<uint8_t>(1u << (offset & 7u));
        uint8_t b0 = body[pos++];
        OpKind kind = OpInvalid;
        bool isExt = false;
        uint8_t b1 = 0;
        if (b0 == 0xFE) {
            if (pos >= length) { outFlags = lihuat::PeMethodFlagInvalidIl; return false; }
            isExt = true;
            b1 = body[pos++];
            kind = kOpTable.extended[b1];
        } else {
            kind = kOpTable.single[b0];
        }
        if (kind == OpInvalid) { outFlags = lihuat::PeMethodFlagInvalidIl; return false; }

        // Feature flags for conservative pre-classification.
        if (!isExt) {
            if (b0 == 0x28 || b0 == 0x6F) outFlags |= lihuat::PeMethodFlagHasCall;
            else if (b0 == 0x29) { outFlags |= lihuat::PeMethodFlagHasIndirectCall; outIndirect++; }
            else if (b0 == 0x73) outFlags |= lihuat::PeMethodFlagHasNewObj;
            else if (b0 == 0x7C || b0 == 0x7F) outFlags |= lihuat::PeMethodFlagHasFieldAddress;
            else if (b0 == 0x7D || b0 == 0x80 || b0 == 0x81 || b0 == 0x70 || (b0 >= 0x51 && b0 <= 0x57) || b0 == 0xDF)
                outFlags |= lihuat::PeMethodFlagHasStore;
            else if (b0 == 0xD0) outFlags |= lihuat::PeMethodFlagHasLdToken;
            else if (b0 == 0x71 || b0 == 0x74 || b0 == 0x75 || b0 == 0x79 || b0 == 0x8C || b0 == 0x8D
                || b0 == 0x8F || b0 == 0xA3 || b0 == 0xA4 || b0 == 0xA5 || b0 == 0xC2 || b0 == 0xC6)
                outFlags |= lihuat::PeMethodFlagHasTypeOp;
        } else {
            if (b1 == 0x06 || b1 == 0x07) outFlags |= lihuat::PeMethodFlagHasDelegateLoad;
            else if (b1 == 0x15 || b1 == 0x17 || b1 == 0x18) outFlags |= lihuat::PeMethodFlagHasStore;
            else if (b1 == 0x16 || b1 == 0x1C) outFlags |= lihuat::PeMethodFlagHasTypeOp;
        }

        switch (kind) {
            case OpNone:
                break;
            case OpI1:
                if (length - pos < 1) { outFlags = lihuat::PeMethodFlagInvalidIl; return false; }
                pos += 1;
                break;
            case OpI2:
                if (length - pos < 2) { outFlags = lihuat::PeMethodFlagInvalidIl; return false; }
                pos += 2;
                break;
            case OpI4:
                if (length - pos < 4) { outFlags = lihuat::PeMethodFlagInvalidIl; return false; }
                pos += 4;
                break;
            case OpI8:
                if (length - pos < 8) { outFlags = lihuat::PeMethodFlagInvalidIl; return false; }
                pos += 8;
                break;
            case OpBr1: {
                if (length - pos < 1) { outFlags = lihuat::PeMethodFlagInvalidIl; return false; }
                int8_t delta = static_cast<int8_t>(body[pos++]);
                scratch.branches.push_back(static_cast<int64_t>(pos) + delta);
                break;
            }
            case OpBr4: {
                if (length - pos < 4) { outFlags = lihuat::PeMethodFlagInvalidIl; return false; }
                int32_t delta = 0;
                std::memcpy(&delta, body + pos, 4);
                pos += 4;
                scratch.branches.push_back(static_cast<int64_t>(pos) + delta);
                break;
            }
            case OpSwitch: {
                if (length - pos < 4) { outFlags = lihuat::PeMethodFlagInvalidIl; return false; }
                int32_t count = 0;
                std::memcpy(&count, body + pos, 4);
                pos += 4;
                if (count < 0 || static_cast<uint32_t>(count) > (length - pos) / 4u) {
                    outFlags = lihuat::PeMethodFlagInvalidIl;
                    return false;
                }
                int64_t end = static_cast<int64_t>(pos) + static_cast<int64_t>(count) * 4;
                for (int32_t i = 0; i < count; ++i) {
                    int32_t delta = 0;
                    std::memcpy(&delta, body + pos, 4);
                    pos += 4;
                    scratch.branches.push_back(end + delta);
                }
                break;
            }
            case OpMethod: {
                if (length - pos < 4) { outFlags = lihuat::PeMethodFlagInvalidIl; return false; }
                uint32_t token = 0;
                std::memcpy(&token, body + pos, 4);
                pos += 4;
                uint8_t callKind = 0;
                if (!isExt) {
                    if (b0 == 0x28) callKind = 1;      // Direct
                    else if (b0 == 0x6F) callKind = 2; // Virtual
                } else {
                    if (b1 == 0x06 || b1 == 0x07) callKind = 4; // Delegate
                }
                if (callKind != 0) {
                    bool merged = false;
                    for (auto& existing : scratch.methodEdges) {
                        if (existing.targetToken == token) {
                            existing.callKind |= callKind;
                            merged = true;
                            break;
                        }
                    }
                    if (!merged) {
                        scratch.methodEdges.push_back({token, callKind, 0, 0});
                    }
                }
                break;
            }
            default:
                outFlags = lihuat::PeMethodFlagInvalidIl;
                return false;
        }
    }

    for (int64_t dest : scratch.branches) {
        if (dest < 0 || static_cast<uint64_t>(dest) >= length
            || (scratch.starts[static_cast<size_t>(dest) >> 3u] & (1u << (static_cast<size_t>(dest) & 7u))) == 0) {
            scratch.methodEdges.clear();
            outIndirect = 0;
            outFlags = lihuat::PeMethodFlagInvalidIl;
            return false;
        }
    }
    return true;
}

enum class SlotState : uint32_t {
    Queued = 0,
    Scanning = 1,
    Done = 2,
};

struct ModuleSlot {
    uint32_t id = 0;
    std::wstring originalPath;
    std::wstring normalizedKey;
    std::atomic<uint32_t> state{static_cast<uint32_t>(SlotState::Queued)};
    lihuat::PeModuleSummary summary{};
    std::vector<lihuat::PeMethodRecord> methods;
    std::vector<lihuat::PeCallEdgeRecord> edges;
    std::unordered_map<uint32_t, uint32_t> tokenToIndex;
    HANDLE fileHandle = INVALID_HANDLE_VALUE;
    HANDLE mappingHandle = nullptr;
    const uint8_t* mappedView = nullptr;
    size_t mappedSize = 0;

    void Unmap() noexcept {
        lihuat::NativeWriteScope scope;
        if (mappedView) { UnmapViewOfFile(mappedView); mappedView = nullptr; }
        if (mappingHandle) { CloseHandle(mappingHandle); mappingHandle = nullptr; }
        if (fileHandle != INVALID_HANDLE_VALUE) { CloseHandle(fileHandle); fileHandle = INVALID_HANDLE_VALUE; }
        mappedSize = 0;
    }

    ~ModuleSlot() { Unmap(); }
};

uint64_t QpcNow() noexcept {
    LARGE_INTEGER v{};
    QueryPerformanceCounter(&v);
    return static_cast<uint64_t>(v.QuadPart);
}

uint64_t QpcFreq() noexcept {
    static const uint64_t freq = []() {
        LARGE_INTEGER f{};
        QueryPerformanceFrequency(&f);
        return f.QuadPart > 0 ? static_cast<uint64_t>(f.QuadPart) : 1ULL;
    }();
    return freq;
}

uint64_t ElapsedUs(uint64_t start, uint64_t end) noexcept {
    if (end <= start) return 0;
    return ((end - start) * 1000000ULL) / QpcFreq();
}

std::wstring NormalizePathKey(const wchar_t* path) {
    if (!path || !*path) return {};
    wchar_t full[MAX_PATH * 4]{};
    DWORD len = GetFullPathNameW(path, static_cast<DWORD>(std::size(full)), full, nullptr);
    std::wstring result = (len > 0 && len < std::size(full)) ? std::wstring(full, len) : std::wstring(path);
    for (wchar_t& ch : result) {
        if (ch == L'/') ch = L'\\';
        else ch = static_cast<wchar_t>(std::towlower(ch));
    }
    return result;
}

void ParseSlotFromDisk(ModuleSlot& slot, WorkerScratch& scratch) {
    uint64_t t0 = QpcNow();
    slot.summary = {};
    slot.summary.moduleId = slot.id;
    slot.summary.status = lihuat::PeStatusFileError;
    slot.methods.clear();
    slot.edges.clear();
    slot.tokenToIndex.clear();

    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) {
        slot.summary.status = lihuat::PeStatusFileError;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }

    HANDLE file = CreateFileW(slot.originalPath.c_str(), GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
    if (file == INVALID_HANDLE_VALUE) {
        DWORD err = GetLastError();
        slot.summary.status = (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND)
            ? lihuat::PeStatusNotFound : lihuat::PeStatusFileError;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }

    struct FileGuard {
        HANDLE file = INVALID_HANDLE_VALUE;
        HANDLE mapping = nullptr;
        const uint8_t* view = nullptr;
        ~FileGuard() {
            if (view) UnmapViewOfFile(view);
            if (mapping) CloseHandle(mapping);
            if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
        }
    } guard{file, nullptr, nullptr};

    BY_HANDLE_FILE_INFORMATION info{};
    if (!GetFileInformationByHandle(file, &info)) {
        slot.summary.status = lihuat::PeStatusFileError;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }
    uint64_t fileSize = (static_cast<uint64_t>(info.nFileSizeHigh) << 32u) | info.nFileSizeLow;
    uint64_t ft = (static_cast<uint64_t>(info.ftLastWriteTime.dwHighDateTime) << 32u) | info.ftLastWriteTime.dwLowDateTime;
    slot.summary.fileSize = fileSize;
    slot.summary.lastWriteUtcTicks = static_cast<int64_t>(ft + FileTimeToDotNetTicksOffset);

    if (fileSize == 0) {
        slot.summary.status = lihuat::PeStatusMalformed;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }
    if (fileSize > MaxPeFileBytes) {
        slot.summary.status = lihuat::PeStatusTooLarge;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }

    guard.mapping = CreateFileMappingW(file, nullptr, PAGE_READONLY, 0, 0, nullptr);
    if (!guard.mapping) {
        slot.summary.status = lihuat::PeStatusFileError;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }
    guard.view = static_cast<const uint8_t*>(MapViewOfFile(guard.mapping, FILE_MAP_READ, 0, 0, 0));
    if (!guard.view) {
        slot.summary.status = lihuat::PeStatusFileError;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }

    Slice pe{guard.view, static_cast<size_t>(fileSize)};
    if (!ComputeSha256(pe.data, pe.size, slot.summary.sha256)) {
        slot.summary.status = lihuat::PeStatusFileError;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }

    uint16_t mz = 0;
    uint32_t peOff = 0, peSig = 0;
    if (!pe.U16(0, mz) || mz != 0x5A4Du || !pe.U32(0x3C, peOff) || !pe.U32(peOff, peSig) || peSig != 0x00004550u) {
        slot.summary.status = lihuat::PeStatusMalformed;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }

    uint16_t sectionCount = 0, optSize = 0, magic = 0;
    if (!pe.U16(peOff + 6u, sectionCount) || !pe.U16(peOff + 20u, optSize)) {
        slot.summary.status = lihuat::PeStatusMalformed;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }
    size_t optionalOff = static_cast<size_t>(peOff) + 24u;
    size_t sectionsOff = optionalOff + optSize;
    if (!pe.U16(optionalOff, magic) || (magic != 0x10Bu && magic != 0x20Bu)) {
        slot.summary.status = lihuat::PeStatusMalformed;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }
    size_t dataDirOff = optionalOff + (magic == 0x20Bu ? 112u : 96u);
    uint32_t numDataDirs = 0, cliRva = 0, cliSize = 0;
    if (!pe.U32(dataDirOff - 4u, numDataDirs) || numDataDirs <= 14u
        || !pe.U32(dataDirOff + 14u * 8u, cliRva) || !pe.U32(dataDirOff + 14u * 8u + 4u, cliSize)) {
        slot.summary.status = lihuat::PeStatusNotManaged;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }
    if (cliRva == 0 || cliSize < 72u) {
        slot.summary.status = lihuat::PeStatusNotManaged;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }

    scratch.sections.clear();
    scratch.sections.reserve(sectionCount);
    for (uint16_t i = 0; i < sectionCount; ++i) {
        size_t s = sectionsOff + static_cast<size_t>(i) * 40u;
        uint32_t va = 0, rawSz = 0, rawPtr = 0;
        if (!pe.U32(s + 12u, va) || !pe.U32(s + 16u, rawSz) || !pe.U32(s + 20u, rawPtr)) {
            slot.summary.status = lihuat::PeStatusMalformed;
            slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
            return;
        }
        scratch.sections.push_back({va, rawSz, rawPtr});
    }

    size_t cliOff = 0, metaOff = 0;
    uint32_t metaRva = 0, metaSig = 0, verLen = 0;
    if (!RvaToOffset(scratch.sections, cliRva, pe.size, cliOff)
        || !pe.U32(cliOff + 8u, metaRva)
        || !RvaToOffset(scratch.sections, metaRva, pe.size, metaOff)
        || !pe.U32(metaOff, metaSig) || metaSig != 0x424A5342u
        || !pe.U32(metaOff + 12u, verLen)) {
        slot.summary.status = lihuat::PeStatusMalformed;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }
    if (verLen > 1024u) {
        slot.summary.status = lihuat::PeStatusMalformed;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }
    size_t cursor = (metaOff + 16u + verLen + 3u) & ~size_t{3u};
    uint16_t streamCount = 0;
    if (!pe.U16(cursor + 2u, streamCount)) {
        slot.summary.status = lihuat::PeStatusMalformed;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }
    cursor += 4u;

    size_t tablesOff = 0, guidOff = 0, guidSize = 0;
    bool hasTables = false, hasGuid = false;
    for (uint16_t i = 0; i < streamCount; ++i) {
        uint32_t sOff = 0, sSize = 0;
        if (!pe.U32(cursor, sOff) || !pe.U32(cursor + 4u, sSize)) {
            slot.summary.status = lihuat::PeStatusMalformed;
            slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
            return;
        }
        cursor += 8u;
        size_t nameStart = cursor;
        uint8_t ch = 0;
        while (true) {
            if (!pe.U8(cursor, ch)) {
                slot.summary.status = lihuat::PeStatusMalformed;
                slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
                return;
            }
            ++cursor;
            if (ch == 0) break;
            if (cursor - nameStart > 64u) {
                slot.summary.status = lihuat::PeStatusMalformed;
                slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
                return;
            }
        }
        size_t nameLen = cursor - nameStart - 1u;
        cursor = (cursor + 3u) & ~size_t{3u};
        size_t streamAbs = metaOff + sOff;
        if (!pe.Has(streamAbs, sSize)) {
            slot.summary.status = lihuat::PeStatusMalformed;
            slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
            return;
        }
        if (nameLen == 2 && (std::memcmp(pe.data + nameStart, "#~", 2) == 0
            || std::memcmp(pe.data + nameStart, "#-", 2) == 0)) {
            tablesOff = streamAbs;
            hasTables = true;
        } else if (nameLen == 5 && std::memcmp(pe.data + nameStart, "#GUID", 5) == 0) {
            guidOff = streamAbs;
            guidSize = sSize;
            hasGuid = true;
        }
    }
    if (!hasTables || !hasGuid) {
        slot.summary.status = lihuat::PeStatusMalformed;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }

    uint8_t heaps = 0;
    uint64_t valid = 0;
    if (!pe.U8(tablesOff + 6u, heaps) || !pe.U64(tablesOff + 8u, valid)) {
        slot.summary.status = lihuat::PeStatusMalformed;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }
    uint32_t strings = (heaps & 1u) ? 4u : 2u;
    uint32_t guids = (heaps & 2u) ? 4u : 2u;
    uint32_t blobs = (heaps & 4u) ? 4u : 2u;
    uint32_t rows[64]{};
    cursor = tablesOff + 24u;
    for (int i = 0; i < 64; ++i) {
        if ((valid & (1ULL << i)) != 0) {
            if (!pe.U32(cursor, rows[i])) {
                slot.summary.status = lihuat::PeStatusMalformed;
                slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
                return;
            }
            cursor += 4u;
        }
    }
    if (rows[0] != 1u) {
        slot.summary.status = lihuat::PeStatusMalformed;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }

    uint32_t mvidIndex = 0;
    if (guids == 2u) {
        uint16_t idx16 = 0;
        if (!pe.U16(cursor + 2u + strings, idx16)) {
            slot.summary.status = lihuat::PeStatusMalformed;
            slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
            return;
        }
        mvidIndex = idx16;
    } else {
        if (!pe.U32(cursor + 2u + strings, mvidIndex)) {
            slot.summary.status = lihuat::PeStatusMalformed;
            slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
            return;
        }
    }
    if (mvidIndex < 1u || static_cast<uint64_t>(mvidIndex - 1u) * 16ULL + 16ULL > guidSize) {
        slot.summary.status = lihuat::PeStatusMalformed;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }
    std::memcpy(slot.summary.mvid, pe.data + guidOff + static_cast<size_t>(mvidIndex - 1u) * 16u, 16u);

    uint32_t tableSizes[6] = {
        2u + strings + 3u * guids,
        CodedSize(rows, 2u, {0u, 26u, 35u, 1u}) + 2u * strings,
        4u + 2u * strings + CodedSize(rows, 2u, {2u, 1u, 27u}) + IndexSize(rows[4]) + IndexSize(rows[6]),
        IndexSize(rows[4]),
        2u + strings + blobs,
        IndexSize(rows[6]),
    };
    for (int i = 0; i < 6; ++i) {
        uint64_t step = static_cast<uint64_t>(rows[i]) * tableSizes[i];
        if (!pe.Has(cursor, static_cast<size_t>(step)) || step > pe.size) {
            slot.summary.status = lihuat::PeStatusMalformed;
            slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
            return;
        }
        cursor += static_cast<size_t>(step);
    }

    uint32_t methodCount = rows[6];
    uint32_t methodRowSize = 8u + strings + blobs + IndexSize(rows[8]);
    uint64_t methodTableBytes = static_cast<uint64_t>(methodCount) * methodRowSize;
    if (!pe.Has(cursor, static_cast<size_t>(methodTableBytes)) || methodTableBytes > pe.size) {
        slot.summary.status = lihuat::PeStatusMalformed;
        slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());
        return;
    }

    uint32_t cappedMethods = (std::min<uint32_t>)(methodCount, MaxMethodsPerModule);
    bool limited = methodCount > MaxMethodsPerModule;
    slot.methods.reserve(cappedMethods);
    slot.edges.reserve(static_cast<size_t>(cappedMethods) * 3u);
    slot.tokenToIndex.reserve(cappedMethods);

    uint64_t totalIlBytes = 0;
    uint32_t totalIndirect = 0;

    for (uint32_t row = 1; row <= cappedMethods; ++row) {
        size_t rowOff = cursor + static_cast<size_t>(row - 1u) * methodRowSize;
        uint32_t rva = 0;
        uint16_t implFlags = 0, flags = 0;
        if (!pe.U32(rowOff, rva) || !pe.U16(rowOff + 4u, implFlags) || !pe.U16(rowOff + 6u, flags)) {
            limited = true;
            break;
        }
        // Match LifeIlReader.HasMetadataBody: IL code type, non-internalcall, non-abstract, non-pinvoke, non-zero RVA.
        if (rva == 0 || (flags & 0x0400u) != 0 || (flags & 0x2000u) != 0 || (implFlags & 0x1003u) != 0) {
            continue;
        }
        size_t bodyOff = 0;
        if (!RvaToOffset(scratch.sections, rva, pe.size, bodyOff)) {
            limited = true;
            continue;
        }
        uint8_t hdr0 = 0;
        if (!pe.U8(bodyOff, hdr0)) {
            limited = true;
            continue;
        }
        size_t ilStart = 0;
        uint32_t ilSize = 0;
        if ((hdr0 & 3u) == 2u) {
            ilSize = hdr0 >> 2u;
            ilStart = bodyOff + 1u;
        } else if ((hdr0 & 3u) == 3u) {
            uint16_t fatFlags = 0;
            if (!pe.U16(bodyOff, fatFlags) || !pe.U32(bodyOff + 4u, ilSize)) {
                limited = true;
                continue;
            }
            uint32_t headerBytes = (static_cast<uint32_t>(fatFlags) >> 12u) * 4u;
            if (headerBytes < 12u) {
                limited = true;
                continue;
            }
            ilStart = bodyOff + headerBytes;
        } else {
            limited = true;
            continue;
        }
        if (!pe.Has(ilStart, ilSize) || ilStart > UINT32_MAX) {
            limited = true;
            continue;
        }

        const uint8_t* ilPtr = pe.data + ilStart;
        uint32_t methodIndirect = 0, methodFlags = 0;
        bool validIl = ScanIlBody(ilPtr, ilSize, scratch, methodIndirect, methodFlags);
        if (!validIl) limited = true;

        uint32_t edgeStart = static_cast<uint32_t>(slot.edges.size());
        uint32_t edgeCount = 0;
        if (validIl && !scratch.methodEdges.empty()) {
            if (slot.edges.size() + scratch.methodEdges.size() <= MaxEdgesPerModule) {
                edgeCount = static_cast<uint32_t>(scratch.methodEdges.size());
                slot.edges.insert(slot.edges.end(), scratch.methodEdges.begin(), scratch.methodEdges.end());
            } else {
                methodFlags |= lihuat::PeMethodFlagEdgesTruncated;
                limited = true;
            }
        }

        uint32_t token = 0x06000000u | row;
        uint32_t idx = static_cast<uint32_t>(slot.methods.size());
        lihuat::PeMethodRecord rec{};
        rec.token = token;
        rec.ilOffset = static_cast<uint32_t>(ilStart);
        rec.ilSize = ilSize;
        rec.edgeStart = edgeStart;
        rec.edgeCount = edgeCount;
        rec.indirectCalls = methodIndirect;
        rec.flags = methodFlags;
        rec.ilHash64 = Fnv1a64(ilPtr, ilSize);
        slot.methods.push_back(rec);
        slot.tokenToIndex.emplace(token, idx);

        totalIlBytes += ilSize;
        totalIndirect += methodIndirect;
    }

    slot.summary.status = lihuat::PeStatusReady;
    slot.summary.limited = limited ? 1u : 0u;
    slot.summary.methodCount = static_cast<uint32_t>(slot.methods.size());
    slot.summary.edgeCount = static_cast<uint32_t>(slot.edges.size());
    slot.summary.indirectCalls = totalIndirect;
    slot.summary.totalIlBytes = totalIlBytes;
    slot.summary.scanMicroseconds = ElapsedUs(t0, QpcNow());

    // Keep the read-only view mapped until PePrescan_Release() so IL body slices copy directly without per-method CreateFileW syscalls.
    slot.fileHandle = guard.file;
    slot.mappingHandle = guard.mapping;
    slot.mappedView = guard.view;
    slot.mappedSize = pe.size;
    guard.file = INVALID_HANDLE_VALUE;
    guard.mapping = nullptr;
    guard.view = nullptr;
}

struct ExclusiveLock {
    SRWLOCK& lock;
    explicit ExclusiveLock(SRWLOCK& l) : lock(l) { AcquireSRWLockExclusive(&lock); }
    ~ExclusiveLock() { ReleaseSRWLockExclusive(&lock); }
    ExclusiveLock(const ExclusiveLock&) = delete;
    ExclusiveLock& operator=(const ExclusiveLock&) = delete;
};

struct SharedLock {
    SRWLOCK& lock;
    explicit SharedLock(SRWLOCK& l) : lock(l) { AcquireSRWLockShared(&lock); }
    ~SharedLock() { ReleaseSRWLockShared(&lock); }
    SharedLock(const SharedLock&) = delete;
    SharedLock& operator=(const SharedLock&) = delete;
};

struct PrescanEngine {
    SRWLOCK lock = SRWLOCK_INIT;
    CONDITION_VARIABLE workAvailable = CONDITION_VARIABLE_INIT;
    CONDITION_VARIABLE itemCompleted = CONDITION_VARIABLE_INIT;
    std::vector<std::shared_ptr<ModuleSlot>> slots;
    std::unordered_map<std::wstring, uint32_t> pathToId;
    std::deque<uint32_t> queue;
    std::vector<HANDLE> workers;
    bool stopping = false;
    bool started = false;
    uint64_t startQpc = 0;
    uint64_t lastFinishQpc = 0;
    std::atomic<uint32_t> activeWorkers{0};
    std::atomic<uint32_t> completed{0};
    std::atomic<uint32_t> ready{0};
    std::atomic<uint32_t> failed{0};
    std::atomic<uint64_t> methodsScanned{0};
    std::atomic<uint64_t> edgesExtracted{0};
    std::atomic<uint64_t> ilBytesScanned{0};
    std::atomic<uint64_t> totalScanUs{0};

    void RecordResult(const ModuleSlot& slot) {
        completed.fetch_add(1, std::memory_order_relaxed);
        totalScanUs.fetch_add(slot.summary.scanMicroseconds, std::memory_order_relaxed);
        if (slot.summary.status == lihuat::PeStatusReady) {
            ready.fetch_add(1, std::memory_order_relaxed);
            methodsScanned.fetch_add(slot.summary.methodCount, std::memory_order_relaxed);
            edgesExtracted.fetch_add(slot.summary.edgeCount, std::memory_order_relaxed);
            ilBytesScanned.fetch_add(slot.summary.totalIlBytes, std::memory_order_relaxed);
        } else {
            failed.fetch_add(1, std::memory_order_relaxed);
        }
    }

    void ExecuteSlot(ModuleSlot* slot, WorkerScratch& scratch) {
        uint32_t expected = static_cast<uint32_t>(SlotState::Queued);
        if (!slot->state.compare_exchange_strong(expected, static_cast<uint32_t>(SlotState::Scanning), std::memory_order_acq_rel)) {
            return;
        }
        try {
            ParseSlotFromDisk(*slot, scratch);
        } catch (...) {
            slot->summary.status = lihuat::PeStatusMalformed;
            slot->methods.clear();
            slot->edges.clear();
            slot->tokenToIndex.clear();
        }
        RecordResult(*slot);
        {
            ExclusiveLock guard(lock);
            slot->state.store(static_cast<uint32_t>(SlotState::Done), std::memory_order_release);
            lastFinishQpc = QpcNow();
        }
        WakeAllConditionVariable(&itemCompleted);
    }

    static DWORD WINAPI WorkerMain(void* state) {
        auto* self = static_cast<PrescanEngine*>(state);
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
        WorkerScratch scratch;
        self->activeWorkers.fetch_add(1, std::memory_order_relaxed);
        while (true) {
            std::shared_ptr<ModuleSlot> next;
            {
                ExclusiveLock guard(self->lock);
                while (self->queue.empty() && !self->stopping) {
                    SleepConditionVariableSRW(&self->workAvailable, &self->lock, INFINITE, 0);
                }
                if (!self->queue.empty()) {
                    uint32_t id = self->queue.front();
                    self->queue.pop_front();
                    if (id >= 1 && id <= self->slots.size()) next = self->slots[id - 1];
                } else if (self->stopping) {
                    break;
                }
            }
            if (next) self->ExecuteSlot(next.get(), scratch);
        }
        self->activeWorkers.fetch_sub(1, std::memory_order_relaxed);
        return 0;
    }

    void Start(uint32_t workerCount) {
        ExclusiveLock guard(lock);
        if (started) return;
        uint32_t count = workerCount == 0 ? 2u : (std::min<uint32_t>)(workerCount, 4u);
        workers.reserve(count);
        stopping = false;
        started = true;
        if (startQpc == 0) startQpc = QpcNow();
        for (uint32_t i = 0; i < count; ++i) {
            HANDLE h = CreateThread(nullptr, 0, WorkerMain, this, 0, nullptr);
            if (h) workers.push_back(h);
        }
    }

    uint32_t Enqueue(const wchar_t* path) {
        std::wstring key = NormalizePathKey(path);
        if (key.empty()) return 0;
        uint32_t id = 0;
        {
            ExclusiveLock guard(lock);
            if (startQpc == 0) startQpc = QpcNow();
            auto found = pathToId.find(key);
            if (found != pathToId.end()) return found->second;
            id = static_cast<uint32_t>(slots.size() + 1);
            auto slot = std::make_shared<ModuleSlot>();
            slot->id = id;
            slot->originalPath = path;
            slot->normalizedKey = key;
            slots.push_back(std::move(slot));
            try {
                pathToId.emplace(key, id);
            } catch (...) {
                slots.pop_back();
                throw;
            }
            try {
                queue.push_back(id);
            } catch (...) {
                pathToId.erase(key);
                slots.pop_back();
                throw;
            }
        }
        WakeConditionVariable(&workAvailable);
        return id;
    }

    void StopAndJoin() {
        std::vector<HANDLE> handles;
        {
            ExclusiveLock guard(lock);
            stopping = true;
            handles.swap(workers);
            started = false;
        }
        WakeAllConditionVariable(&workAvailable);
        for (HANDLE h : handles) {
            WaitForSingleObject(h, INFINITE);
            CloseHandle(h);
        }
    }

    void ReleaseAll() {
        StopAndJoin();
        ExclusiveLock guard(lock);
        queue.clear();
        pathToId.clear();
        slots.clear();
        startQpc = 0;
        lastFinishQpc = 0;
        completed.store(0, std::memory_order_relaxed);
        ready.store(0, std::memory_order_relaxed);
        failed.store(0, std::memory_order_relaxed);
        methodsScanned.store(0, std::memory_order_relaxed);
        edgesExtracted.store(0, std::memory_order_relaxed);
        ilBytesScanned.store(0, std::memory_order_relaxed);
        totalScanUs.store(0, std::memory_order_relaxed);
    }

    bool QuerySummaryReadOnly(const wchar_t* path, lihuat::PeModuleSummary& out, uint32_t waitMs) {
        std::wstring key = NormalizePathKey(path);
        if (key.empty()) return false;
        std::shared_ptr<ModuleSlot> slot;
        {
            SharedLock guard(lock);
            auto found = pathToId.find(key);
            if (found == pathToId.end()) return false;
            slot = slots[found->second - 1];
        }
        return WaitAndReadSummary(slot, out, waitMs);
    }

    bool ScanNowSummary(const wchar_t* path, lihuat::PeModuleSummary& out, uint32_t waitMs) {
        std::wstring key = NormalizePathKey(path);
        if (key.empty()) return false;
        std::shared_ptr<ModuleSlot> slot;
        {
            ExclusiveLock guard(lock);
            auto found = pathToId.find(key);
            if (found == pathToId.end()) {
                uint32_t id = static_cast<uint32_t>(slots.size() + 1);
                auto created = std::make_shared<ModuleSlot>();
                created->id = id;
                created->originalPath = path;
                created->normalizedKey = key;
                slot = created;
                slots.push_back(std::move(created));
                try {
                    pathToId.emplace(key, id);
                } catch (...) {
                    slots.pop_back();
                    throw;
                }
                if (startQpc == 0) startQpc = QpcNow();
            } else {
                slot = slots[found->second - 1];
            }
        }

        uint32_t st = slot->state.load(std::memory_order_acquire);
        if (st == static_cast<uint32_t>(SlotState::Queued)) {
            // Steal inline on caller thread to avoid waiting behind other modules in the queue.
            WorkerScratch scratch;
            ExecuteSlot(slot.get(), scratch);
        }
        return WaitAndReadSummary(slot, out, waitMs);
    }

    bool WaitAndReadSummary(const std::shared_ptr<ModuleSlot>& slot, lihuat::PeModuleSummary& out, uint32_t waitMs) {
        uint32_t st = slot->state.load(std::memory_order_acquire);
        if (st != static_cast<uint32_t>(SlotState::Done) && waitMs > 0) {
            uint64_t deadline = GetTickCount64() + waitMs;
            SharedLock guard(lock);
            while (slot->state.load(std::memory_order_acquire) != static_cast<uint32_t>(SlotState::Done)) {
                uint64_t now = GetTickCount64();
                if (now >= deadline) break;
                DWORD rem = static_cast<DWORD>((std::min<uint64_t>)(deadline - now, 50ULL));
                SleepConditionVariableSRW(&itemCompleted, &lock, rem, CONDITION_VARIABLE_LOCKMODE_SHARED);
            }
            st = slot->state.load(std::memory_order_acquire);
        }
        if (st != static_cast<uint32_t>(SlotState::Done)) {
            out = {};
            out.moduleId = slot->id;
            out.status = lihuat::PeStatusPending;
            return true;
        }
        out = slot->summary;
        return true;
    }

    std::shared_ptr<ModuleSlot> GetReadySlot(uint32_t moduleId) {
        std::shared_ptr<ModuleSlot> slot;
        {
            SharedLock guard(lock);
            slot = (moduleId >= 1 && moduleId <= slots.size()) ? slots[moduleId - 1] : nullptr;
        }
        if (!slot || slot->state.load(std::memory_order_acquire) != static_cast<uint32_t>(SlotState::Done)
            || slot->summary.status != lihuat::PeStatusReady) {
            return nullptr;
        }
        return slot;
    }
};

PrescanEngine engine;

} // namespace

void lihuat::ShutdownPePrescan() {
    engine.ReleaseAll();
}

#define API extern "C" __declspec(dllexport)

API int __cdecl LihuatNative_PePrescan_Start(uint64_t authority, uint32_t workerCount) {
    if (!lihuat::Authorized(authority)) return -10;
    try {
        engine.Start(workerCount);
        return 1;
    } catch (...) {
        return 0;
    }
}

API uint32_t __cdecl LihuatNative_PePrescan_Enqueue(uint64_t authority, const wchar_t* path) {
    if (!lihuat::Authorized(authority) || !path || !*path) return 0;
    try {
        return engine.Enqueue(path);
    } catch (...) {
        return 0;
    }
}

API int __cdecl LihuatNative_PePrescan_Stop(uint64_t authority) {
    if (!lihuat::Authorized(authority)) return -10;
    engine.StopAndJoin();
    return 1;
}

API int __cdecl LihuatNative_PePrescan_Release(uint64_t authority) {
    if (!lihuat::Authorized(authority)) return -10;
    engine.ReleaseAll();
    return 1;
}

API int __cdecl LihuatNative_PePrescan_Stats(lihuat::PePrescanStats* outStats, uint32_t size) {
    if (size != sizeof(lihuat::PePrescanStats) || !lihuat::NativeOutputAllowed(outStats, size)) return 0;
    uint32_t enq = 0;
    {
        SharedLock guard(engine.lock);
        enq = static_cast<uint32_t>(engine.slots.size());
    }
    lihuat::PePrescanStats stats{};
    stats.enqueued = enq;
    stats.completed = engine.completed.load(std::memory_order_relaxed);
    stats.ready = engine.ready.load(std::memory_order_relaxed);
    stats.failed = engine.failed.load(std::memory_order_relaxed);
    stats.activeWorkers = engine.activeWorkers.load(std::memory_order_relaxed);
    stats.methodsScanned = engine.methodsScanned.load(std::memory_order_relaxed);
    stats.edgesExtracted = engine.edgesExtracted.load(std::memory_order_relaxed);
    stats.ilBytesScanned = engine.ilBytesScanned.load(std::memory_order_relaxed);
    stats.elapsedMicroseconds = engine.totalScanUs.load(std::memory_order_relaxed);
    *outStats = stats;
    return 1;
}

API int __cdecl LihuatNative_PePrescan_GetModule(const wchar_t* path, lihuat::PeModuleSummary* outSummary,
    uint32_t size, uint32_t waitMs) {
    if (!path || !*path || size != sizeof(lihuat::PeModuleSummary)
        || !lihuat::NativeOutputAllowed(outSummary, size)) return 0;
    try {
        lihuat::PeModuleSummary summary{};
        if (!engine.QuerySummaryReadOnly(path, summary, waitMs)) return 0;
        *outSummary = summary;
        return 1;
    } catch (...) {
        return 0;
    }
}

API int __cdecl LihuatNative_PePrescan_ScanNow(uint64_t authority, const wchar_t* path,
    lihuat::PeModuleSummary* outSummary, uint32_t size, uint32_t waitMs) {
    if (!lihuat::Authorized(authority)) return -10;
    if (!path || !*path || size != sizeof(lihuat::PeModuleSummary)
        || !lihuat::NativeOutputAllowed(outSummary, size)) return 0;
    try {
        lihuat::PeModuleSummary summary{};
        if (!engine.ScanNowSummary(path, summary, waitMs)) return 0;
        *outSummary = summary;
        return 1;
    } catch (...) {
        return 0;
    }
}

API int __cdecl LihuatNative_PePrescan_ReadMethods(uint32_t moduleId, lihuat::PeMethodRecord* outMethods,
    uint32_t capacity, uint32_t* outCount) {
    if (!outCount || !lihuat::NativeOutputAllowed(outCount, sizeof(*outCount))) return 0;
    auto slot = engine.GetReadySlot(moduleId);
    if (!slot) { *outCount = 0; return 0; }
    uint32_t total = static_cast<uint32_t>(slot->methods.size());
    *outCount = total;
    if (total == 0) return 1;
    if (!outMethods || capacity < total) return -1;
    size_t bytes = static_cast<size_t>(total) * sizeof(lihuat::PeMethodRecord);
    if (!lihuat::NativeOutputAllowed(outMethods, bytes)) return 0;
    std::memcpy(outMethods, slot->methods.data(), bytes);
    return 1;
}

API int __cdecl LihuatNative_PePrescan_ReadEdges(uint32_t moduleId, lihuat::PeCallEdgeRecord* outEdges,
    uint32_t capacity, uint32_t* outCount) {
    if (!outCount || !lihuat::NativeOutputAllowed(outCount, sizeof(*outCount))) return 0;
    auto slot = engine.GetReadySlot(moduleId);
    if (!slot) { *outCount = 0; return 0; }
    uint32_t total = static_cast<uint32_t>(slot->edges.size());
    *outCount = total;
    if (total == 0) return 1;
    if (!outEdges || capacity < total) return -1;
    size_t bytes = static_cast<size_t>(total) * sizeof(lihuat::PeCallEdgeRecord);
    if (!lihuat::NativeOutputAllowed(outEdges, bytes)) return 0;
    std::memcpy(outEdges, slot->edges.data(), bytes);
    return 1;
}

API int __cdecl LihuatNative_PePrescan_ReadIlBody(uint32_t moduleId, uint32_t methodToken,
    uint8_t* outBuffer, uint32_t capacity, uint32_t* outLength) {
    if (!outLength || !lihuat::NativeOutputAllowed(outLength, sizeof(*outLength))) return 0;
    auto slot = engine.GetReadySlot(moduleId);
    if (!slot) { *outLength = 0; return 0; }
    auto found = slot->tokenToIndex.find(methodToken);
    if (found == slot->tokenToIndex.end()) { *outLength = 0; return 0; }
    const lihuat::PeMethodRecord& rec = slot->methods[found->second];
    *outLength = rec.ilSize;
    if (rec.ilSize == 0) return 1;
    if (!outBuffer || capacity < rec.ilSize) return -1;
    if (!lihuat::NativeOutputAllowed(outBuffer, rec.ilSize)) return 0;

    if (slot->mappedView && rec.ilOffset <= slot->mappedSize && rec.ilSize <= slot->mappedSize - rec.ilOffset) {
        std::memcpy(outBuffer, slot->mappedView + rec.ilOffset, rec.ilSize);
        return 1;
    }

    lihuat::NativeWriteScope nativeWrite;
    if (!nativeWrite) return 0;
    HANDLE file = CreateFileW(slot->originalPath.c_str(), GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return 0;
    LARGE_INTEGER pos{};
    pos.QuadPart = rec.ilOffset;
    DWORD read = 0;
    BOOL ok = SetFilePointerEx(file, pos, nullptr, FILE_BEGIN)
        && ReadFile(file, outBuffer, rec.ilSize, &read, nullptr)
        && read == rec.ilSize;
    CloseHandle(file);
    return ok ? 1 : 0;
}
