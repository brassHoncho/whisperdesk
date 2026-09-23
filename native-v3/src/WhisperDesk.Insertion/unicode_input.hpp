#pragma once
#include <cstdint>
#include <span>
#include <string_view>
#include <vector>
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>

namespace whisperdesk::insertion {

struct unicode_input_event { std::uint16_t code_unit{}; bool key_up{}; };
std::vector<unicode_input_event> make_unicode_input_events(std::u16string_view text);
std::vector<INPUT> make_windows_inputs(std::span<const unicode_input_event> events);
std::uint32_t submit_unicode_events(std::span<const unicode_input_event> events);

}
