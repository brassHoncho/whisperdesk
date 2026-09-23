#include "insertion_context.hpp"

#include <algorithm>
#include <array>
#include <optional>
#include <stdexcept>
#include <string_view>

namespace whisperdesk::insertion_context {
namespace {

constexpr std::size_t context_cap = 64U;
constexpr std::size_t process_cap = 128U;
constexpr std::size_t caption_cap = 512U;
constexpr std::size_t entry_cap = 64U;

bool valid_utf16(const std::u16string_view value) {
    for (std::size_t index = 0; index < value.size(); ++index) {
        const auto unit = static_cast<std::uint16_t>(value[index]);
        if (unit >= 0xd800U && unit <= 0xdbffU) {
            if (++index >= value.size()) return false;
            const auto low = static_cast<std::uint16_t>(value[index]);
            if (low < 0xdc00U || low > 0xdfffU) return false;
        } else if (unit >= 0xdc00U && unit <= 0xdfffU) {
            return false;
        }
    }
    return true;
}

bool python_whitespace(const char16_t value) {
    switch (value) {
    case u'\u0009': case u'\u000a': case u'\u000b': case u'\u000c': case u'\u000d':
    case u'\u001c': case u'\u001d': case u'\u001e': case u'\u001f': case u'\u0020':
    case u'\u0085': case u'\u00a0': case u'\u1680':
    case u'\u2000': case u'\u2001': case u'\u2002': case u'\u2003': case u'\u2004':
    case u'\u2005': case u'\u2006': case u'\u2007': case u'\u2008': case u'\u2009':
    case u'\u200a': case u'\u2028': case u'\u2029': case u'\u202f': case u'\u205f': case u'\u3000':
        return true;
    default:
        return false;
    }
}

bool trailing_closer(const char16_t value) {
    constexpr std::u16string_view closers = u")]}'\"»”’";
    return closers.find(value) != std::u16string_view::npos;
}

bool attach_to_following(const char16_t value) {
    constexpr std::u16string_view characters = u"([{«“‘";
    return characters.find(value) != std::u16string_view::npos;
}

bool attach_to_previous(const char16_t value) {
    constexpr std::u16string_view characters = u".,!?;:%)]}»”’";
    return characters.find(value) != std::u16string_view::npos;
}

void validate_side(const context_side& side) {
    if (side.text.size() > context_cap) throw std::invalid_argument("context exceeds 64 UTF-16 units");
    if (!valid_utf16(side.text)) throw std::invalid_argument("context contains malformed UTF-16");
    if (!side.complete && (!side.text.empty() || side.adjacent_unit_known || side.reaches_document_endpoint))
        throw std::invalid_argument("unavailable context cannot carry evidence");
    if (side.adjacent_unit_known && side.text.empty())
        throw std::invalid_argument("adjacency requires an adjacent unit");
    if (side.reaches_document_endpoint && !side.complete)
        throw std::invalid_argument("document endpoint requires complete context");
}

sentence_boundary derive_sentence(const context_side& left) {
    if (!left.complete) return sentence_boundary::unknown;
    if (left.text.empty())
        return left.reaches_document_endpoint ? sentence_boundary::start : sentence_boundary::unknown;
    if (!left.adjacent_unit_known) return sentence_boundary::unknown;
    if (left.text.back() == u'\r' || left.text.back() == u'\n') return sentence_boundary::start;

    auto end = left.text.size();
    const auto trim = [&] {
        while (end > 0U && python_whitespace(left.text[end - 1U])) --end;
    };
    trim();
    while (end > 0U && trailing_closer(left.text[end - 1U])) {
        --end;
        trim();
    }
    if (end == 0U)
        return left.reaches_document_endpoint ? sentence_boundary::start : sentence_boundary::unknown;
    const auto last = left.text[end - 1U];
    return last == u'.' || last == u'!' || last == u'?'
        ? sentence_boundary::start
        : sentence_boundary::continuation;
}

separator_boundary derive_leading(const context_side& left) {
    if (!left.complete) return separator_boundary::unknown;
    if (left.text.empty())
        return left.reaches_document_endpoint ? separator_boundary::suppress : separator_boundary::unknown;
    if (!left.adjacent_unit_known) return separator_boundary::unknown;
    const auto unit = left.text.back();
    return python_whitespace(unit) || attach_to_following(unit)
        ? separator_boundary::suppress
        : separator_boundary::permit;
}

separator_boundary derive_trailing(const context_side& right) {
    if (!right.complete) return separator_boundary::unknown;
    if (right.text.empty())
        return right.reaches_document_endpoint ? separator_boundary::suppress : separator_boundary::unknown;
    if (!right.adjacent_unit_known) return separator_boundary::unknown;
    const auto unit = right.text.front();
    return python_whitespace(unit) || attach_to_previous(unit)
        ? separator_boundary::suppress
        : separator_boundary::permit;
}

void validate_status(const evidence_status status) {
    switch (status) {
    case evidence_status::complete:
    case evidence_status::unavailable:
    case evidence_status::non_ascii:
    case evidence_status::over_cap:
    case evidence_status::malformed:
        return;
    default:
        throw std::invalid_argument("undefined evidence status");
    }
}

void validate_observed(const observed_text& observed, const std::size_t cap) {
    validate_status(observed.status);
    if (observed.status != evidence_status::complete) {
        if (!observed.value.empty()) throw std::invalid_argument("unavailable evidence must not carry text");
        return;
    }
    if (observed.value.size() > cap) throw std::invalid_argument("complete evidence exceeds cap");
    if (!valid_utf16(observed.value)) throw std::invalid_argument("complete evidence contains malformed UTF-16");
}

std::optional<std::u16string> normalized_process(const observed_text& observed) {
    validate_observed(observed, process_cap);
    if (observed.status != evidence_status::complete || observed.value.empty()) return std::nullopt;
    std::u16string normalized;
    normalized.reserve(observed.value.size());
    for (const auto unit : observed.value) {
        if (unit > 0x7fU) return std::nullopt;
        if (unit < u'!' || unit > u'~' || unit == u'/' || unit == u'\\')
            throw std::invalid_argument("complete process evidence is not a basename");
        normalized.push_back(unit >= u'A' && unit <= u'Z' ? static_cast<char16_t>(unit + (u'a' - u'A')) : unit);
    }
    return normalized;
}

std::u16string ascii_fold(const std::u16string_view value) {
    std::u16string folded(value);
    for (auto& unit : folded) {
        if (unit >= u'A' && unit <= u'Z') unit = static_cast<char16_t>(unit + (u'a' - u'A'));
    }
    return folded;
}

template <std::size_t Size>
bool one_of(const std::u16string_view value, const std::array<std::u16string_view, Size>& values) {
    return std::find(values.begin(), values.end(), value) != values.end();
}

template <std::size_t Size>
bool contains_any(const std::u16string_view value, const std::array<std::u16string_view, Size>& markers) {
    return std::any_of(markers.begin(), markers.end(), [&](const auto marker) {
        return value.find(marker) != std::u16string_view::npos;
    });
}

constexpr std::array<std::u16string_view, 10> terminal_processes = {
    std::u16string_view{u"cmd.exe"}, u"powershell.exe", u"pwsh.exe", u"windowsterminal.exe", u"wt.exe",
    u"mintty.exe", u"putty.exe", u"kitty.exe", u"conemu.exe", u"conemu64.exe"};
constexpr std::array<std::u16string_view, 11> ide_processes = {
    std::u16string_view{u"code.exe"}, u"devenv.exe", u"pycharm64.exe", u"idea64.exe", u"webstorm64.exe",
    u"rider64.exe", u"goland64.exe", u"clion64.exe", u"sublime_text.exe", u"notepad++.exe", u"atom.exe"};
constexpr std::array<std::u16string_view, 2> ai_processes = {std::u16string_view{u"cursor.exe"}, u"windsurf.exe"};
constexpr std::array<std::u16string_view, 3> email_processes = {std::u16string_view{u"outlook.exe"}, u"olk.exe", u"thunderbird.exe"};
constexpr std::array<std::u16string_view, 5> chat_processes = {std::u16string_view{u"slack.exe"}, u"discord.exe", u"teams.exe", u"ms-teams.exe", u"telegram.exe"};
constexpr std::array<std::u16string_view, 7> document_processes = {
    std::u16string_view{u"winword.exe"}, u"notepad.exe", u"wordpad.exe", u"write.exe", u"libreoffice.exe", u"soffice.bin", u"obsidian.exe"};
constexpr std::array<std::u16string_view, 7> ai_title_markers = {
    std::u16string_view{u"chatgpt"}, u"claude", u"gemini", u"microsoft copilot", u"github copilot", u"perplexity", u"poe.com"};
constexpr std::array<std::u16string_view, 4> email_title_markers = {std::u16string_view{u"gmail"}, u"outlook mail", u"proton mail", u"yahoo mail"};
constexpr std::array<std::u16string_view, 4> chat_title_markers = {std::u16string_view{u"slack"}, u"discord", u"microsoft teams", u"google chat"};

policy_selection unknown_selection(const std::uint16_t slot) {
    return {cleanup_category::unknown, cleanup_mode::dictation, exact_text_reason::classification_unknown, slot};
}

} // namespace

context_facts derive_context_facts(const context_input& input) {
    validate_side(input.left);
    validate_side(input.right);
    return {derive_sentence(input.left), derive_leading(input.left), derive_trailing(input.right)};
}

void validate_policy_snapshot(const policy_snapshot& snapshot) {
    if (snapshot.rules_revision != 1U) throw std::invalid_argument("rules revision must be 1");
    if (snapshot.entries.size() > entry_cap) throw std::invalid_argument("too many selector entries");
    std::u16string_view previous;
    for (std::size_t index = 0; index < snapshot.entries.size(); ++index) {
        const auto& entry = snapshot.entries[index];
        if (entry.slot != index + 1U) throw std::invalid_argument("selector slots must be sequential");
        if (entry.flags < 1U || entry.flags > (disabled_flag | has_user_instruction_flag))
            throw std::invalid_argument("selector flags are invalid");
        if (entry.process_basename.empty() || entry.process_basename.size() > process_cap || !valid_utf16(entry.process_basename))
            throw std::invalid_argument("selector length or UTF-16 is invalid");
        for (const auto unit : entry.process_basename) {
            if (unit < u'!' || unit > u'~' || unit == u'/' || unit == u'\\' || (unit >= u'A' && unit <= u'Z'))
                throw std::invalid_argument("selector is not normalized lowercase ASCII");
        }
        if (index > 0U && previous >= entry.process_basename)
            throw std::invalid_argument("selectors must be unique and ordinally sorted");
        previous = entry.process_basename;
    }
}

policy_selection derive_policy(const policy_snapshot& snapshot, const classification_input& input) {
    validate_policy_snapshot(snapshot);
    if (!snapshot.enabled)
        return {cleanup_category::unknown, cleanup_mode::dictation, exact_text_reason::global_disabled, 0U};

    const auto process = normalized_process(input.process_basename);
    if (!process) return unknown_selection(0U);

    std::uint16_t matched_slot = 0U;
    const policy_entry* matched_entry = nullptr;
    for (const auto& entry : snapshot.entries) {
        if (entry.process_basename == *process) {
            matched_slot = entry.slot;
            matched_entry = &entry;
            break;
        }
    }
    if (matched_entry != nullptr && (matched_entry->flags & disabled_flag) != 0U)
        return {cleanup_category::unknown, cleanup_mode::dictation, exact_text_reason::app_disabled, matched_slot};

    if (one_of(*process, terminal_processes))
        return {cleanup_category::terminal, cleanup_mode::dictation, exact_text_reason::terminal, matched_slot};
    if (one_of(*process, ide_processes))
        return {cleanup_category::ide, cleanup_mode::dictation, exact_text_reason::ide, matched_slot};
    if (one_of(*process, ai_processes))
        return {cleanup_category::ai_assistant, cleanup_mode::prompt_writing, exact_text_reason::mixed_editor, matched_slot};

    validate_observed(input.caption, caption_cap);
    if (input.caption.status != evidence_status::complete) return unknown_selection(matched_slot);
    const auto title = ascii_fold(input.caption.value);
    if (contains_any(title, ai_title_markers))
        return {cleanup_category::ai_assistant, cleanup_mode::prompt_writing, exact_text_reason::none, matched_slot};
    if (one_of(*process, email_processes) || contains_any(title, email_title_markers))
        return {cleanup_category::email, cleanup_mode::dictation, exact_text_reason::none, matched_slot};
    if (one_of(*process, chat_processes) || contains_any(title, chat_title_markers))
        return {cleanup_category::chat, cleanup_mode::dictation, exact_text_reason::none, matched_slot};
    if (one_of(*process, document_processes))
        return {cleanup_category::document, cleanup_mode::dictation, exact_text_reason::none, matched_slot};
    return {cleanup_category::generic, cleanup_mode::dictation, exact_text_reason::none, matched_slot};
}

preparation_result derive_preparation(
    const context_input& context,
    const policy_snapshot& snapshot,
    const classification_input& classification) {
    const auto policy = derive_policy(snapshot, classification);
    if (policy.exact_text != exact_text_reason::none) {
        return {{sentence_boundary::unknown, separator_boundary::unknown, separator_boundary::unknown}, policy};
    }
    return {derive_context_facts(context), policy};
}

} // namespace whisperdesk::insertion_context
