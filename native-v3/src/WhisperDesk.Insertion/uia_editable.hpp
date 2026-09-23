#pragma once
#include "classic_edit.hpp"

namespace whisperdesk::insertion {

// Modern fields are identified by their focused UIA element, not a child HWND.
// The provider may belong to a different process from the foreground window.
class uia_editable_probe_source final : public probe_source {
public:
    explicit uia_editable_probe_source(std::span<const std::uint16_t> invocation_keys)
        : invocation_keys_(invocation_keys.begin(), invocation_keys.end()) {}
    ~uia_editable_probe_source() override;
    probe_snapshot inspect(probe_stage stage, operation_authority& authority,
        std::optional<expected_target_identity> expected = std::nullopt) override;
    std::optional<context_probe_result> read_context(const probe_snapshot& original,
        const insertion_context::policy_snapshot& policy, probe_stage stage,
        operation_authority& authority) override;
    observation_probe_result observe(const probe_snapshot& prepared,
        std::u16string_view expected, operation_authority& authority) override;
    void release_operation() noexcept override;
private:
    bool validate_target(operation_authority& authority, bool require_original_caret);
    std::vector<std::uint16_t> invocation_keys_;
    probe_snapshot capture_{};
    bool captured_{};
    void* automation_{};
    void* element_{};
    void* top_process_{};
    void* provider_process_{};
    void* anchor_{};
};

// Select exactly once, before capture. A refused or attempted mutation never
// falls through to another adapter.
class automatic_editable_probe_source final : public probe_source {
public:
    explicit automatic_editable_probe_source(std::span<const std::uint16_t> keys)
        : classic_(keys, std::nullopt, dispatch_mode::target_addressed), modern_(keys) {}
    probe_snapshot inspect(probe_stage stage, operation_authority& authority,
        std::optional<expected_target_identity> expected = std::nullopt) override;
    std::optional<context_probe_result> read_context(const probe_snapshot& original,
        const insertion_context::policy_snapshot& policy, probe_stage stage,
        operation_authority& authority) override;
    observation_probe_result observe(const probe_snapshot& prepared,
        std::u16string_view expected, operation_authority& authority) override;
    void release_operation() noexcept override;
private:
    windows_probe_source classic_;
    uia_editable_probe_source modern_;
    probe_source* selected_{};
};
}
