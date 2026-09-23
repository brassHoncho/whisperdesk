#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace whisperdesk::insertion_context {

enum class sentence_boundary : std::uint8_t { unknown = 0, start = 1, continuation = 2 };
enum class separator_boundary : std::uint8_t { unknown = 0, suppress = 1, permit = 2 };
enum class cleanup_category : std::uint8_t { unknown = 0, generic = 1, email = 2, chat = 3, document = 4, terminal = 5, ide = 6, ai_assistant = 7 };
enum class cleanup_mode : std::uint8_t { dictation = 0, prompt_writing = 1 };
enum class exact_text_reason : std::uint8_t { none = 0, global_disabled = 1, app_disabled = 2, terminal = 3, ide = 4, mixed_editor = 5, classification_unknown = 6 };
enum class evidence_status : std::uint8_t { complete = 0, unavailable = 1, non_ascii = 2, over_cap = 3, malformed = 4 };

inline constexpr std::uint8_t disabled_flag = 1U;
inline constexpr std::uint8_t has_user_instruction_flag = 2U;

struct context_side {
    std::u16string text;
    bool complete;
    bool adjacent_unit_known;
    bool reaches_document_endpoint;
};
struct context_input { context_side left; context_side right; };
struct context_facts { sentence_boundary sentence; separator_boundary leading; separator_boundary trailing; };

struct observed_text { evidence_status status; std::u16string value; };
struct classification_input { observed_text process_basename; observed_text caption; };
struct policy_entry { std::uint16_t slot; std::u16string process_basename; std::uint8_t flags; };
struct policy_snapshot { std::uint16_t rules_revision; bool enabled; std::vector<policy_entry> entries; };
struct policy_selection { cleanup_category category; cleanup_mode mode; exact_text_reason exact_text; std::uint16_t matched_slot; };
struct preparation_result { context_facts facts; policy_selection policy; };

context_facts derive_context_facts(const context_input& input);
void validate_policy_snapshot(const policy_snapshot& snapshot);
policy_selection derive_policy(const policy_snapshot& snapshot, const classification_input& input);
preparation_result derive_preparation(const context_input& context, const policy_snapshot& snapshot, const classification_input& classification);

} // namespace whisperdesk::insertion_context
