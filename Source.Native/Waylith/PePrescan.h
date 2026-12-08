#pragma once
#include <cstdint>

namespace lihuat {

enum PePrescanStatus : uint32_t {
    PeStatusPending = 0,
    PeStatusReady = 1,
    PeStatusNotFound = 2,
    PeStatusNotManaged = 3,
    PeStatusMalformed = 4,
    PeStatusFileError = 5,
    PeStatusTooLarge = 6,
};

enum PeMethodFlags : uint32_t {
    PeMethodFlagNone = 0,
    PeMethodFlagHasCall = 1u << 0,
    PeMethodFlagHasIndirectCall = 1u << 1,
    PeMethodFlagHasDelegateLoad = 1u << 2,
    PeMethodFlagHasStore = 1u << 3,
    PeMethodFlagHasFieldAddress = 1u << 4,
    PeMethodFlagHasNewObj = 1u << 5,
    PeMethodFlagHasLdToken = 1u << 6,
    PeMethodFlagInvalidIl = 1u << 7,
    PeMethodFlagHasTypeOp = 1u << 8,
    PeMethodFlagEdgesTruncated = 1u << 9,
};

struct PePrescanStats {
    uint32_t enqueued;
    uint32_t completed;
    uint32_t ready;
    uint32_t failed;
    uint32_t activeWorkers;
    uint32_t reserved;
    uint64_t methodsScanned;
    uint64_t edgesExtracted;
    uint64_t ilBytesScanned;
    uint64_t elapsedMicroseconds;
};

struct PeModuleSummary {
    uint32_t moduleId;
    uint32_t status;
    uint32_t limited;
    uint32_t methodCount;
    uint32_t edgeCount;
    uint32_t indirectCalls;
    uint64_t fileSize;
    int64_t lastWriteUtcTicks;
    uint64_t totalIlBytes;
    uint64_t scanMicroseconds;
    uint8_t mvid[16];
    uint8_t sha256[32];
};

struct PeMethodRecord {
    uint32_t token;
    uint32_t ilOffset;
    uint32_t ilSize;
    uint32_t edgeStart;
    uint32_t edgeCount;
    uint32_t indirectCalls;
    uint32_t flags;
    uint32_t reserved;
    uint64_t ilHash64;
};

struct PeCallEdgeRecord {
    uint32_t targetToken;
    uint8_t callKind;
    uint8_t reserved0;
    uint16_t reserved1;
};

void ShutdownPePrescan();

}
