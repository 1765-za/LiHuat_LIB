#pragma once
#include <windows.h>
#include <atomic>
#include <memory>
#include "EntryWriteIndex.h"

namespace lihuat {
class NativeWriteSnapshot {
    struct Snapshot {
        struct Range { uintptr_t begin, end; };
        static constexpr size_t AdditionLimit = 8;
        EntryWriteIndex ranges;
        Range additions[AdditionLimit]{};
        std::atomic<size_t> added{0};

        Snapshot(const EntryWriteIndex& source, bool persistent) : ranges(source) {
            if (persistent) source.IncludeStorageIn(ranges);
            ranges.Include(this, sizeof(*this));
        }

        bool TryAppend(uintptr_t begin, uintptr_t end) {
            size_t count = added.load(std::memory_order_relaxed);
            if (count == AdditionLimit) return false;
            additions[count] = {begin, end};
            added.store(count + 1, std::memory_order_release);
            return true;
        }

        bool Overlaps(const void* address, size_t length) const {
            if (ranges.OwnsStorage(address, length) || ranges.Overlaps(address, length)) return true;
            uintptr_t begin = reinterpret_cast<uintptr_t>(address);
            if (!begin || !length || length > UINTPTR_MAX - begin) return false;
            uintptr_t end = begin + length;
            size_t count = added.load(std::memory_order_acquire);
            for (size_t i = 0; i < count; ++i)
                if (additions[i].begin < end && additions[i].end > begin) return true;
            return false;
        }
    };
    std::atomic<uintptr_t> published{0};
    mutable std::atomic<uint32_t> readers[2]{};

    void Leave(uintptr_t slot) const {
        if (readers[slot].fetch_sub(1, std::memory_order_seq_cst) == 1)
            WakeByAddressAll(const_cast<std::atomic<uint32_t>*>(&readers[slot]));
    }
public:
    // Registries publish sealed indexes and serialize their writers. Readers cannot wait on an allocator-owning writer.
    void Publish(const EntryWriteIndex& source, bool persistent = true) {
        auto next = std::make_unique<Snapshot>(source, persistent);
        uintptr_t slot = (published.load(std::memory_order_seq_cst) & 1) ^ 1;
        uintptr_t previous = published.exchange(reinterpret_cast<uintptr_t>(next.release()) | slot, std::memory_order_seq_cst);
        auto retired = reinterpret_cast<Snapshot*>(previous & ~uintptr_t{1});
        if (!retired) return;
        auto& pending = readers[previous & 1];
        uint32_t count;
        while ((count = pending.load(std::memory_order_seq_cst)) != 0)
            WaitOnAddress(&pending, &count, sizeof(count), INFINITE);
        delete retired;
    }

    // An appended range becomes visible before the compiler returns. Readers only see initialized slots.
    void PublishAddition(EntryWriteIndex& source, const void* address, size_t length) {
        uintptr_t begin = reinterpret_cast<uintptr_t>(address);
        if (!begin || !length || length > UINTPTR_MAX - begin) return;
        bool hadStorage = source.HasStorage();
        auto previous = source.Include(address, length);
        auto snapshot = reinterpret_cast<Snapshot*>(published.load(std::memory_order_seq_cst) & ~uintptr_t{1});
        if (!hadStorage || previous.capacity() || !snapshot || !snapshot->TryAppend(begin, begin + length)) Publish(source);
    }

    bool Overlaps(const void* address, size_t length) const {
        for (;;) {
            uintptr_t version = published.load(std::memory_order_seq_cst);
            uintptr_t slot = version & 1;
            readers[slot].fetch_add(1, std::memory_order_seq_cst);
            if (version != published.load(std::memory_order_seq_cst)) { Leave(slot); continue; }
            auto snapshot = reinterpret_cast<const Snapshot*>(version & ~uintptr_t{1});
            bool found = snapshot && snapshot->Overlaps(address, length);
            Leave(slot);
            return found;
        }
    }
};
}
