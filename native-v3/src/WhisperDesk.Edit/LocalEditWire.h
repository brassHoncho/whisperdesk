#pragma once

#if defined(WD_EDIT_NATIVE_TESTS) && defined(WD_EDIT_SYNTHETIC_HELPER)
#error WD_EDIT_NATIVE_TESTS and WD_EDIT_SYNTHETIC_HELPER are mutually exclusive
#endif

#include <array>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <memory>
#include <string>
#include <string_view>
#include <vector>

namespace wdedit {

inline constexpr std::size_t kHeaderBytes = 48;
inline constexpr std::uint32_t kMaximumBodyBytes = 32768;

enum class FailureCode : std::uint16_t {
    InvalidRequest = 1, InputTooLarge = 2, UnsupportedControlContent = 3,
    ModelUnavailable = 4, ModelIdentityMismatch = 5, UnsupportedModelOrTemplate = 6,
    ContextLimit = 7, OutputLimit = 8, EmptyCandidate = 9,
    GenerationFailed = 10, RuntimeUnavailable = 11
};

struct Identity final {
    std::array<std::uint8_t, 16> session{};
    std::array<std::uint8_t, 16> attempt{};
};

struct BeginRequest final {
    std::string source_utf8;
    std::string instruction_utf8;
    std::string model_path_utf8;
    std::uint64_t model_bytes = 0;
    std::array<std::uint8_t, 32> model_sha256{};
    std::uint16_t template_profile = 0;
    std::uint32_t context_tokens = 0;
    std::uint32_t content_tokens = 0;
    std::uint32_t candidate_bytes = 0;
    std::uint8_t requested_device = 0;
};

struct CandidateEvidence final {
    std::uint64_t actual_model_bytes = 0;
    std::array<std::uint8_t, 32> actual_model_sha256{};
    std::array<std::uint8_t, 32> template_sha256{};
    std::uint16_t template_profile = 0;
    std::uint32_t prompt_tokens = 0;
    std::uint32_t generated_tokens = 0;
    std::uint8_t finish_reason = 0;
    std::uint8_t requested_device = 0;
    std::uint8_t reported_device = 0;
};

class StopState final {
public:
    StopState() noexcept;
    void RequestStop() noexcept;
    bool IsStopped() const noexcept;
    std::chrono::steady_clock::time_point Deadline() const noexcept;
private:
    std::atomic<bool> stopped_{false};
    const std::chrono::steady_clock::time_point deadline_;
};

struct HelperArguments final {
    std::wstring pipe_name;
    std::uint32_t parent_pid = 0;
    Identity identity{};
};

bool ParseHelperArguments(int argc, wchar_t ** argv, HelperArguments & result) noexcept;
bool DecodeBegin(const std::vector<std::uint8_t> & frame, const Identity & identity, BeginRequest & result) noexcept;
std::vector<std::uint8_t> EncodeHello(const Identity & identity,
    const std::array<std::uint8_t, 20> & engine,
    const std::array<std::uint8_t, 32> & build);
std::vector<std::uint8_t> EncodeCandidate(const Identity & identity, std::string_view candidate_utf8,
    const CandidateEvidence & evidence);
std::vector<std::uint8_t> EncodeFailure(const Identity & identity, FailureCode failure);
std::vector<std::uint8_t> EncodeCandidateEnd(const Identity & identity, std::string_view candidate_utf8);
std::vector<std::uint8_t> EncodeFailureEnd(const Identity & identity, FailureCode failure);

#if defined(WD_EDIT_NATIVE_TESTS)
namespace test {
using TransferStep = bool(*)(void *, bool, std::uint8_t *, std::uint32_t,
    std::uint32_t &, StopState &);
bool ProbeReadBegin(TransferStep step, void * state, const Identity & identity,
    BeginRequest & result, StopState & stop) noexcept;
bool ProbeWriteFrame(TransferStep step, void * state,
    const std::vector<std::uint8_t> & frame, StopState & stop) noexcept;
bool ProbeInboundWatchRequestsStop(bool wait_succeeded, bool completion_succeeded,
    std::uint32_t completion_error, bool local_stop_requested) noexcept;
} // namespace test
#endif

class PipeClient final {
public:
    PipeClient() noexcept;
    ~PipeClient();
    PipeClient(const PipeClient &) = delete;
    PipeClient & operator=(const PipeClient &) = delete;
    bool ConnectAndAuthenticate(const std::wstring & pipe_name, std::uint32_t parent_pid, StopState & stop) noexcept;
    bool ReadBegin(const Identity & identity, BeginRequest & result, StopState & stop) noexcept;
    bool WriteFrame(const std::vector<std::uint8_t> & frame, StopState & stop) noexcept;
    bool BeginInboundWatch(StopState & stop) noexcept;
    bool StopInboundWatch() noexcept;
private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};

} // namespace wdedit
