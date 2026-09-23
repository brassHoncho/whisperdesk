#pragma once

#include <cstdint>
#include <string>
#include <string_view>

enum class TemplateStatus : std::uint8_t {
    Invalid = 0,
    Rendered = 1,
    InvalidInput = 2,
    UnsupportedProfile = 3,
    TemplateRejected = 4,
    LimitExceeded = 5
};

struct TemplateResult final {
    TemplateStatus status = TemplateStatus::Invalid;
    std::string prompt_utf8;
};

TemplateResult RenderQwen35Edit(
    std::string_view embedded_template_utf8,
    std::string_view source_utf8,
    std::string_view instruction_utf8) noexcept;

