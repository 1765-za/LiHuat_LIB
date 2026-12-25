#pragma once
#include <cstdint>

namespace lihuat {
bool Authorized(uint64_t authority);
bool CallerAllowedForBootstrap(const void* returnAddress);
bool IsCallerSiblingLihuatLib(const void* returnAddress);
}
