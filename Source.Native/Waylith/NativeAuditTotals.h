#pragma once
#include <cstdint>

namespace lihuat {
struct NativeAuditTotals {
    uint32_t reported;
    uint32_t repaired;
    uint32_t failed;
    uint32_t precode;
    uint32_t vtable;
    uint32_t site;
    uint32_t relay;
    uint32_t control;

    void Record(uint32_t kind, bool succeeded) noexcept {
        if (!succeeded) {
            ++failed;
            return;
        }
        ++repaired;
        switch (kind) {
            case 1: ++precode; break;
            case 2: ++vtable; break;
            case 3: ++site; break;
            case 4: ++relay; break;
            case 5: ++control; break;
        }
    }
};
static_assert(sizeof(NativeAuditTotals) == 32, "NativeAuditTotals ABI mismatch");
}
