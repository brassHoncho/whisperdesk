#pragma once

#include "LocalEditWire.h"

#include <cstdio>
#include <string>
#include <vector>

#if defined(WD_EDIT_NATIVE_TESTS)
#include "llama.h"
#endif

namespace wdedit {

struct AttemptResult final {
    bool succeeded = false;
    FailureCode failure = FailureCode::GenerationFailed;
    std::string candidate_utf8;
    CandidateEvidence evidence{};
};

AttemptResult RunQwen35Edit(const BeginRequest & request, StopState & stop) noexcept;

#if defined(WD_EDIT_NATIVE_TESTS)
namespace test {

enum class FileOp {
    Open, HashSeek, HashRead, HashOpen, HashCreate, HashUpdate, HashFinish,
    TransferSeek, ToFd, ToFile, Unbuffer, ParseSeek, LoadSeek,
    CloseHandle, CloseFd, CloseFile
};

enum class FileFixture { Bytes, TinyGguf, SplitCountTwo, SplitContinuation, SplitWrongType };

struct FileHooks final {
    FileOp fail_op = FileOp::Open;
    std::uint32_t fail_occurrence = 0;
    FileOp second_fail_op = FileOp::Open;
    std::uint32_t second_fail_occurrence = 0;
    void * state = nullptr;
    void (*observe)(void *, FileOp, intptr_t, bool) noexcept = nullptr;
};

using BorrowedLoad = llama_model * (*)(void *, FILE *, const llama_model_params &) noexcept;

struct FileProbeResult final {
    FailureCode failure = FailureCode::GenerationFailed;
    bool opened = false;
    bool parsed = false;
    bool split_valid = false;
    bool load_called = false;
    bool closed = false;
    bool close_reported_failure = false;
    bool diagnostics_installed_before_parse = false;
};

FileProbeResult ProbeHeldFile(std::wstring_view task_path, FileFixture fixture,
    StopState & stop, FileHooks & hooks, BorrowedLoad load, void * load_state) noexcept;

struct TokenCalls final {
    void * state = nullptr;
    int32_t (*vocab_count)(void *) = nullptr;
    const char * (*text)(void *, llama_token) = nullptr;
    llama_token_attr (*attr)(void *, llama_token) = nullptr;
    bool (*is_eog)(void *, llama_token) = nullptr;
    int32_t (*tokenize)(void *, const char *, int32_t, llama_token *, int32_t, bool, bool) = nullptr;
    int32_t (*piece)(void *, llama_token, char *, int32_t, int32_t, bool) = nullptr;
    llama_token (*sample)(void *) = nullptr;
    int32_t (*decode)(void *, llama_batch) = nullptr;
    void (*batch_released)(void *) noexcept = nullptr;
};

AttemptResult ProbeTokens(const TokenCalls & calls, const std::vector<llama_token> & prompt,
    std::uint32_t actual_capacity, StopState & stop) noexcept;
bool ProbeVocabulary(const TokenCalls & calls) noexcept;
bool ProbePrompt(const TokenCalls & calls, std::string_view prompt) noexcept;
FailureCode ProbePromptStatus(const TokenCalls & calls, std::string_view prompt, bool & valid) noexcept;
FailureCode ProbeInput(const BeginRequest & request, bool & valid) noexcept;
bool ProbeProgress(float progress, StopState & stop) noexcept;
bool ProbeAbort(StopState & stop) noexcept;

} // namespace test
#endif

} // namespace wdedit
