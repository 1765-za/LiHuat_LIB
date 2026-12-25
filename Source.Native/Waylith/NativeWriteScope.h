#pragma once
#include <cstdint>

namespace lihuat {
class NativeWriteScope final {
    uintptr_t previous = 0;
    bool entered = false;
public:
    NativeWriteScope() noexcept;
    ~NativeWriteScope();
    NativeWriteScope(const NativeWriteScope&) = delete;
    NativeWriteScope& operator=(const NativeWriteScope&) = delete;
    explicit operator bool() const noexcept { return entered; }
};

// Leaf lock serializing transient VirtualProtect flip-write-restore windows across
// ClrJitSlot, ClrProfilerRequests, EntryMemory, and NativePatchWriter so concurrent
// writers never observe each other's temporary PAGE_READWRITE or restore stale protections.
class PageProtectGuard final {
public:
    PageProtectGuard() noexcept;
    ~PageProtectGuard() noexcept;
    PageProtectGuard(const PageProtectGuard&) = delete;
    PageProtectGuard& operator=(const PageProtectGuard&) = delete;
};

bool InitializeNativeWriteScope();
bool NativeWriteAuthorized() noexcept;
}
