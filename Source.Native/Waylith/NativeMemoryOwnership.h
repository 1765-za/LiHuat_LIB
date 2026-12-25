#pragma once
#include <cstddef>
#include <windows.h>

namespace lihuat {
enum class NativeAllocation { Inlining, Relay };
constexpr size_t MaxRelayArenas = 64;
bool InitializeNativeImage();
HMODULE NativeImageModule();
void OwnNativeAllocation(NativeAllocation kind, const void* address, size_t length);
void OwnRelayArena(const void* address, size_t length);
bool NativeMemoryOverlaps(const void* address, size_t length);
bool NativeWritesOverlap(const void* address, size_t length);
bool NativeOutputAllowed(const void* address, size_t length);
}
