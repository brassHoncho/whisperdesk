#pragma once
#include <cstdint>

namespace whisperdesk::insertion {
struct expected_target_identity {
    std::uint64_t top_window{}, focused_window{};
    std::uint32_t process_id{};
    std::uint64_t process_creation_time{};
    std::uint32_t gui_thread_id{};
    bool valid() const noexcept {
        return top_window && focused_window && process_id && process_creation_time && gui_thread_id;
    }
};
}
