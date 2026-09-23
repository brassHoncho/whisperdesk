#pragma once
#include "insertion_context.hpp"
#include "unicode_input.hpp"
#include "preview_binding.hpp"
#include "expected_target.hpp"
#include <cstdint>
#include <span>
#include <string>
#include <string_view>
#include <functional>
#include <optional>

namespace whisperdesk::insertion {

class operation_authority;

enum class refusal_reason : std::uint16_t {
    adapter_unavailable=0, unsupported_adapter=1, protected_target=2, elevated_target=3,
    stale_target=4, non_original_focus=5, held_keys=6, unsupported_composition=7,
    non_editable_target=8, non_collapsed_selection=9, unknown_safety=10,
    observation_unavailable=11, worker_lost=12
};
enum class probe_stage { capture, context, prepare, dispatch, observe };

struct probe_snapshot {
    bool same_process_identity{true};
    bool same_focus_chain{true};
    bool accessible_active_desktop{true};
    bool acceptable_integrity{true};
    bool exact_classic_edit_profile{true};
    bool unicode_enabled_single_line{true};
    bool modern_editable_profile{};
    bool protection_known_absent{true};
    bool selection_collapsed{true};
    bool bounded_guard_complete{true};
    bool us_layout_reference_match{true};
    bool composition_known_absent{true};
    bool invocation_keys_released{true};
    std::uint32_t process_id{1};
    std::uint64_t process_creation_time{1};
    std::uint32_t gui_thread_id{1};
    std::uintptr_t top_window{1};
    std::uintptr_t focused_window{1};
    std::uint32_t provider_process_id{};
    std::uint64_t provider_creation_time{};
    std::vector<std::int32_t> element_runtime_id{};
    std::uint32_t caret{0};
    std::u16string left_guard{};
    std::u16string right_guard{};
    friend bool operator==(const probe_snapshot&, const probe_snapshot&) = default;
};

struct bounded_guard_evidence {
    bool selection_mode_single{};
    bool left_clone_present{};
    bool right_clone_present{};
    bool left_truncated{};
    bool right_truncated{};
    std::u16string left{};
    std::u16string right{};
};
bool well_formed_guard_text(std::u16string_view text) noexcept;
bool complete_bounded_guard_evidence(const bounded_guard_evidence& evidence) noexcept;
struct target_identity_snapshot {
    std::uint32_t process_id{};std::uint64_t process_creation_time{};std::uint32_t gui_thread_id{};std::uintptr_t top_window{};std::uintptr_t focused_window{};std::uint32_t caret{};bool retained_element_same{};
    friend bool operator==(const target_identity_snapshot&,const target_identity_snapshot&)=default;
};
using identity_query=std::function<bool(target_identity_snapshot&)>;
using guard_query=std::function<bool(std::u16string&,std::u16string&)>;
bool collect_strict_guard(operation_authority& authority,const identity_query& initial,const guard_query& guards,const identity_query& final,std::u16string& left,std::u16string& right);

struct exact_span_evidence {
    bool selection_collapsed{};
    bool exact_utf16_extent{};
    bool span_text_complete{};
    bool left_guard_complete{};
    bool right_guard_complete{};
    int original_anchor_comparison{1};
    int origin_to_caret_comparison{};
    int span_start_comparison{1};
    int span_end_comparison{1};
    int left_end_comparison{1};
    int right_start_comparison{1};
    int left_movement_units{};
    int right_movement_units{};
    std::uint32_t span_read_limit{};
    std::uint32_t left_guard_read_limit{};
    std::uint32_t right_guard_read_limit{};
    std::u16string span{};
    std::u16string left_guard{};
    std::u16string right_guard{};
};
using observation_read_query=std::function<bool(exact_span_evidence&)>;
bool collect_strict_observation(operation_authority& authority,const identity_query& initial,const observation_read_query& read,const identity_query& final,exact_span_evidence& evidence);
struct observation_probe_result { bool collected{}; exact_span_evidence evidence{}; };

enum class context_read_step : std::uint8_t {
    initial, process_image, caption_length_before, caption_text, caption_length_after,
    guard_origin, guard_left_move, guard_left_text, guard_right_move, guard_right_text,
    cursor_origin, cursor_left_move, cursor_left_compare, cursor_left_text,
    cursor_right_move, cursor_right_compare, cursor_right_text, final
};
enum class context_composition_state : std::uint8_t { unavailable,inactive,active };
struct context_safety_queries {
    std::function<bool()> initial_target_protection;
    std::function<bool()> provider_origin;
    std::function<bool()> remaining_non_provider_safety;
    std::function<context_composition_state()> provider_composition;
    std::function<bool()> final_target_protection;
};
bool validate_context_read_safety(operation_authority& authority,const context_safety_queries& queries);
struct context_window_evidence {
    insertion_context::context_side side{};
    int moved_units{};
    int document_endpoint_comparison{1};
    int origin_endpoint_comparison{1};
};
struct context_probe_evidence {
    insertion_context::observed_text process_basename{insertion_context::evidence_status::unavailable,{}};
    insertion_context::observed_text caption{insertion_context::evidence_status::unavailable,{}};
    bool cursor_collected{};
    context_window_evidence left{},right{};
};
struct context_probe_result { insertion_context::preparation_result preparation{}; context_probe_evidence evidence{}; };
struct context_collector_queries {
    std::function<bool(context_read_step)> safety;
    std::function<bool()> guard_origin;
    std::function<bool()> guard_left_move;
    std::function<std::optional<std::u16string>()> guard_left_text;
    std::function<bool()> guard_right_move;
    std::function<std::optional<std::u16string>()> guard_right_text;
    std::function<insertion_context::observed_text()> process_image;
    std::function<std::optional<std::uint32_t>()> caption_length;
    std::function<std::optional<std::u16string>(std::uint32_t)> caption_text;
    std::function<bool()> cursor_origin;
    std::function<bool()> cursor_left_move;
    std::function<std::optional<context_window_evidence>()> cursor_left_compare;
    std::function<std::optional<insertion_context::context_side>()> cursor_left_text;
    std::function<bool()> cursor_right_move;
    std::function<std::optional<context_window_evidence>()> cursor_right_compare;
    std::function<std::optional<insertion_context::context_side>()> cursor_right_text;
};
std::optional<context_probe_result> collect_bounded_context(
    const probe_snapshot& original, const insertion_context::policy_snapshot& snapshot, operation_authority& authority,
    const context_collector_queries& queries);

class probe_source {
public:
    virtual ~probe_source()=default;
    virtual probe_snapshot inspect(probe_stage stage,operation_authority& authority,
        std::optional<expected_target_identity> expected = std::nullopt)=0;
    virtual std::optional<context_probe_result> read_context(
        const probe_snapshot& original, const insertion_context::policy_snapshot& snapshot,
        probe_stage stage, operation_authority& authority)=0;
    virtual observation_probe_result observe(const probe_snapshot& prepared,std::u16string_view expected,operation_authority& authority)=0;
    virtual void release_operation() noexcept=0;
};
enum class dispatch_mode { unicode_batch, target_addressed, automatic_editable };
class input_sink {
public:
    virtual ~input_sink()=default;
    virtual std::uint32_t submit(std::span<const unicode_input_event> events)=0;
    // True means the mutation API was invoked, including an indeterminate timeout.
    virtual bool replace_selection(const probe_snapshot&,std::u16string_view,operation_authority&) { return false; }
};

struct capture_decision { bool accepted{}; refusal_reason reason{refusal_reason::unknown_safety}; probe_snapshot snapshot{}; };
struct context_decision { bool accepted{}; refusal_reason reason{refusal_reason::unknown_safety}; probe_snapshot snapshot{}; insertion_context::preparation_result preparation{}; };
struct prepare_decision { bool accepted{}; refusal_reason reason{refusal_reason::unknown_safety}; probe_snapshot snapshot{}; };
enum class dispatch_decision_kind { refused,submitted,targeted_attempted };
struct dispatch_decision { dispatch_decision_kind kind{dispatch_decision_kind::refused}; std::uint32_t accepted_events{}; refusal_reason reason{refusal_reason::unknown_safety}; };
enum class observation_decision_kind { unconfirmed,confirmed };
struct observation_decision { observation_decision_kind kind{observation_decision_kind::unconfirmed}; refusal_reason reason{refusal_reason::observation_unavailable}; };

class classic_edit_candidate final {
public:
    classic_edit_candidate(probe_source& probes,input_sink& sink,dispatch_mode mode=dispatch_mode::unicode_batch) : mode_(mode),probes_(probes),sink_(sink) {}
    capture_decision capture(operation_authority& authority, std::optional<expected_target_identity> expected = std::nullopt);
    context_decision context(const probe_snapshot& captured,const insertion_context::policy_snapshot& snapshot,operation_authority& authority);
    prepare_decision prepare(const probe_snapshot& captured,std::u16string_view text,operation_authority& authority);
    dispatch_decision dispatch(const probe_snapshot& prepared,std::u16string_view text,operation_authority& authority);
    observation_decision observe(const probe_snapshot& prepared,operation_authority& authority);
    void release_operation() noexcept;
private:
    dispatch_mode mode_;
    bool targeted_attempted_{};
    static refusal_reason validate(const probe_snapshot& original,const probe_snapshot& fresh,probe_stage stage);
    probe_source& probes_; input_sink& sink_; bool context_ready_{},prepared_{},consumed_{},observation_consumed_{}; std::uint32_t accepted_events_{}; probe_snapshot context_snapshot_{},prepared_snapshot_{}; insertion_context::policy_snapshot policy_snapshot_{}; context_probe_result context_result_{}; std::u16string prepared_text_{};
};

class windows_probe_source final : public probe_source {
public:
    explicit windows_probe_source(std::span<const std::uint16_t> invocation_keys,
        std::optional<preview_target_binding> preview = std::nullopt,dispatch_mode mode=dispatch_mode::unicode_batch);
    ~windows_probe_source() override;
    probe_snapshot inspect(probe_stage stage,operation_authority& authority,
        std::optional<expected_target_identity> expected = std::nullopt) override;
    std::optional<context_probe_result> read_context(
        const probe_snapshot& original, const insertion_context::policy_snapshot& snapshot,
        probe_stage stage, operation_authority& authority) override;
    observation_probe_result observe(const probe_snapshot& prepared,std::u16string_view expected,operation_authority& authority) override;
    void release_operation() noexcept override;
private:
    bool matches_bound_preview(std::uint32_t pid, std::uint64_t creation,
        std::uintptr_t top, std::uintptr_t edit) const noexcept;
    std::optional<preview_target_binding> preview_;
    dispatch_mode mode_;
    void* preview_process_{};
    std::vector<std::uint16_t> invocation_keys_;
    probe_snapshot capture_{};
    bool captured_{};
    void* automation_{};
    void* captured_element_{};
    void* target_process_{};
    void* context_range_{};
    void* prepared_range_{};
};
class windows_input_sink final : public input_sink {
public:
    std::uint32_t submit(std::span<const unicode_input_event> events) override;
    bool replace_selection(const probe_snapshot& target,std::u16string_view text,operation_authority& authority) override;
};

}
