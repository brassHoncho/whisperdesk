#include "LocalEditWire.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <bcrypt.h>

#include <algorithm>
#if defined(WD_EDIT_NATIVE_TESTS)
#include <cstdio>
#endif
#include <cstring>
#include <limits>
#include <thread>

namespace wdedit {
namespace {

constexpr std::uint16_t kVersion = 1;
constexpr std::uint16_t kProtocolProfile = 1;

void Put16(std::vector<std::uint8_t> & data, std::size_t offset, std::uint16_t value) {
    data.at(offset) = static_cast<std::uint8_t>(value);
    data.at(offset + 1) = static_cast<std::uint8_t>(value >> 8);
}
void Put32(std::vector<std::uint8_t> & data, std::size_t offset, std::uint32_t value) {
    for (std::size_t i = 0; i < 4; ++i) data.at(offset + i) = static_cast<std::uint8_t>(value >> (8 * i));
}
void Put64(std::vector<std::uint8_t> & data, std::size_t offset, std::uint64_t value) {
    for (std::size_t i = 0; i < 8; ++i) data.at(offset + i) = static_cast<std::uint8_t>(value >> (8 * i));
}
std::uint16_t Get16(const std::uint8_t * data) {
    return static_cast<std::uint16_t>(data[0] | (static_cast<std::uint16_t>(data[1]) << 8));
}
std::uint32_t Get32(const std::uint8_t * data) {
    return static_cast<std::uint32_t>(data[0]) |
        (static_cast<std::uint32_t>(data[1]) << 8) |
        (static_cast<std::uint32_t>(data[2]) << 16) |
        (static_cast<std::uint32_t>(data[3]) << 24);
}
std::uint64_t Get64(const std::uint8_t * data) {
    std::uint64_t result = 0;
    for (std::size_t i = 0; i < 8; ++i) result |= static_cast<std::uint64_t>(data[i]) << (8 * i);
    return result;
}
bool Nonzero(const std::uint8_t * data, std::size_t size) {
    for (std::size_t i = 0; i < size; ++i) if (data[i] != 0) return true;
    return false;
}
bool SameIdentity(const Identity & left, const Identity & right) {
    return left.session == right.session && left.attempt == right.attempt;
}
bool ValidUtf8(std::string_view value, bool allow_empty) {
    if ((!allow_empty && value.empty()) || value.find('\0') != std::string_view::npos ||
        value.size() > static_cast<std::size_t>((std::numeric_limits<int>::max)())) return false;
    if (value.empty()) return allow_empty;
    return MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), static_cast<int>(value.size()), nullptr, 0) > 0;
}
bool ReadString(const std::vector<std::uint8_t> & body, std::size_t & offset,
    std::size_t maximum, bool allow_empty, std::string & result) {
    if (offset > body.size() || body.size() - offset < 4) return false;
    const auto size = Get32(body.data() + offset);
    offset += 4;
    if (size > maximum || size > body.size() - offset) return false;
    result.assign(reinterpret_cast<const char *>(body.data() + offset), size);
    offset += size;
    return ValidUtf8(result, allow_empty);
}
void AppendString(std::vector<std::uint8_t> & body, std::string_view value) {
    const auto offset = body.size();
    body.resize(offset + 4 + value.size());
    Put32(body, offset, static_cast<std::uint32_t>(value.size()));
    std::memcpy(body.data() + offset + 4, value.data(), value.size());
}
std::vector<std::uint8_t> Frame(std::uint16_t kind, std::uint32_t sequence,
    const Identity & identity, const std::vector<std::uint8_t> & body) {
    if (!Nonzero(identity.session.data(), identity.session.size()) ||
        !Nonzero(identity.attempt.data(), identity.attempt.size()) || body.size() > kMaximumBodyBytes)
        return {};
    std::vector<std::uint8_t> result(kHeaderBytes + body.size());
    result[0] = 'W'; result[1] = 'D'; result[2] = 'E'; result[3] = 'V';
    Put16(result, 4, kVersion); Put16(result, 6, kind);
    Put32(result, 8, static_cast<std::uint32_t>(body.size()));
    std::copy(identity.session.begin(), identity.session.end(), result.begin() + 12);
    std::copy(identity.attempt.begin(), identity.attempt.end(), result.begin() + 28);
    Put32(result, 44, sequence);
    std::copy(body.begin(), body.end(), result.begin() + kHeaderBytes);
    return result;
}
bool ValidateHeader(const std::uint8_t * header, std::size_t bytes, std::uint16_t expectedKind,
    std::uint32_t expectedSequence, const Identity & expected, std::uint32_t & bodyBytes) {
    if (!header || bytes < kHeaderBytes || header[0] != 'W' || header[1] != 'D' || header[2] != 'E' || header[3] != 'V' ||
        Get16(header + 4) != kVersion || Get16(header + 6) != expectedKind || Get32(header + 44) != expectedSequence) return false;
    bodyBytes = Get32(header + 8);
    if (bodyBytes > kMaximumBodyBytes) return false;
    Identity actual{};
    std::copy_n(header + 12, 16, actual.session.begin());
    std::copy_n(header + 28, 16, actual.attempt.begin());
    if (!Nonzero(actual.session.data(), 16) || !Nonzero(actual.attempt.data(), 16) || !SameIdentity(actual, expected)) return false;
    return true;
}
bool Header(const std::vector<std::uint8_t> & frame, std::uint16_t expectedKind,
    std::uint32_t expectedSequence, const Identity & expected, std::vector<std::uint8_t> & body) {
    std::uint32_t length = 0;
    if (!ValidateHeader(frame.data(), frame.size(), expectedKind, expectedSequence, expected, length) ||
        frame.size() != kHeaderBytes + length) return false;
    body.assign(frame.begin() + kHeaderBytes, frame.end());
    return true;
}

bool InboundWatchRequestsStop(bool waitSucceeded, bool completionSucceeded,
    std::uint32_t completionError, bool localStopRequested) noexcept {
    if (!waitSucceeded || completionSucceeded) return true;
    return completionError != ERROR_OPERATION_ABORTED || !localStopRequested;
}

template<class Step>
bool TransferExact(bool write, std::uint8_t * next, std::uint32_t bytes, StopState & stop, Step && step) {
    std::uint32_t offset = 0;
    while (offset < bytes) {
        if (stop.IsStopped()) return false;
        std::uint32_t completed = 0;
        const auto remaining = bytes - offset;
        if (!step(write, next + offset, remaining, completed, stop) || completed == 0 || completed > remaining || stop.IsStopped()) return false;
        offset += completed;
    }
    return true;
}

template<class Step>
bool ReadBeginFrom(Step && step, const Identity & identity, BeginRequest & result, StopState & stop) {
    std::vector<std::uint8_t> header(kHeaderBytes);
    if (!TransferExact(false, header.data(), static_cast<std::uint32_t>(header.size()), stop, step)) return false;
    std::uint32_t bodyBytes = 0;
    if (!ValidateHeader(header.data(), header.size(), 2, 0, identity, bodyBytes)) return false;
    std::vector<std::uint8_t> frame = header;
    frame.resize(kHeaderBytes + bodyBytes);
    if (bodyBytes != 0 && !TransferExact(false, frame.data() + kHeaderBytes, bodyBytes, stop, step)) return false;
    return DecodeBegin(frame, identity, result);
}
std::array<std::uint8_t, 32> Sha256(std::string_view value) {
    std::array<std::uint8_t, 32> result{};
    BCRYPT_ALG_HANDLE algorithm = nullptr;
    BCRYPT_HASH_HANDLE hash = nullptr;
    if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0) return {};
    const auto cleanup = [&]() { if (hash) BCryptDestroyHash(hash); if (algorithm) BCryptCloseAlgorithmProvider(algorithm, 0); };
    if (BCryptCreateHash(algorithm, &hash, nullptr, 0, nullptr, 0, 0) < 0 ||
        BCryptHashData(hash, reinterpret_cast<PUCHAR>(const_cast<char *>(value.data())), static_cast<ULONG>(value.size()), 0) < 0 ||
        BCryptFinishHash(hash, result.data(), static_cast<ULONG>(result.size()), 0) < 0) {
        result.fill(0); cleanup(); return result;
    }
    cleanup();
    return result;
}
bool ParseHexGuid(const wchar_t * text, std::array<std::uint8_t, 16> & result) {
    if (!text || wcslen(text) != 32) return false;
    auto nibble = [](wchar_t value) -> int {
        if (value >= L'0' && value <= L'9') return value - L'0';
        if (value >= L'a' && value <= L'f') return value - L'a' + 10;
        return -1;
    };
    for (std::size_t i = 0; i < 16; ++i) {
        const int high = nibble(text[i * 2]); const int low = nibble(text[i * 2 + 1]);
        if (high < 0 || low < 0) return false;
        result[i] = static_cast<std::uint8_t>((high << 4) | low);
    }
    return Nonzero(result.data(), result.size());
}

} // namespace

StopState::StopState() noexcept : deadline_(std::chrono::steady_clock::now() + std::chrono::seconds(120)) {}
void StopState::RequestStop() noexcept { stopped_.store(true, std::memory_order_release); }
bool StopState::IsStopped() const noexcept {
    return stopped_.load(std::memory_order_acquire) || std::chrono::steady_clock::now() >= deadline_;
}
std::chrono::steady_clock::time_point StopState::Deadline() const noexcept { return deadline_; }

bool ParseHelperArguments(int argc, wchar_t ** argv, HelperArguments & result) noexcept {
    try {
        if (argc != 6 || !argv || !argv[1] || !argv[2] || !argv[3] || !argv[4] || !argv[5]) return false;
        const std::wstring name(argv[1]);
        constexpr std::wstring_view prefix = L"whisperdesk-edit-";
        if (name.size() != prefix.size() + 32 || name.compare(0, prefix.size(), prefix) != 0) return false;
        for (std::size_t i = prefix.size(); i < name.size(); ++i) {
            const auto c = name[i]; if (!((c >= L'0' && c <= L'9') || (c >= L'a' && c <= L'f'))) return false;
        }
        wchar_t * end = nullptr;
        for (const wchar_t * cursor = argv[2]; *cursor; ++cursor) if (*cursor < L'0' || *cursor > L'9') return false;
        const unsigned long rawPid = wcstoul(argv[2], &end, 10);
        if (!end || *end != L'\0' || rawPid == 0 || rawPid > MAXDWORD) return false;
        Identity identity{};
        if (!ParseHexGuid(argv[3], identity.session) || !ParseHexGuid(argv[4], identity.attempt) || wcscmp(argv[5], L"1") != 0) return false;
        result.pipe_name = name; result.parent_pid = static_cast<std::uint32_t>(rawPid); result.identity = identity;
        return true;
    } catch (...) { return false; }
}

bool DecodeBegin(const std::vector<std::uint8_t> & frame, const Identity & identity, BeginRequest & result) noexcept {
    try {
        std::vector<std::uint8_t> body;
        if (!Header(frame, 2, 0, identity, body)) return false;
        BeginRequest parsed{}; std::size_t offset = 0;
        if (!ReadString(body, offset, kMaximumBodyBytes, true, parsed.source_utf8) ||
            !ReadString(body, offset, kMaximumBodyBytes, true, parsed.instruction_utf8) ||
            !ReadString(body, offset, kMaximumBodyBytes, true, parsed.model_path_utf8) || body.size() - offset != 55) return false;
        parsed.model_bytes = Get64(body.data() + offset); offset += 8;
        std::copy_n(body.data() + offset, 32, parsed.model_sha256.begin()); offset += 32;
        parsed.template_profile = Get16(body.data() + offset); offset += 2;
        parsed.context_tokens = Get32(body.data() + offset); offset += 4;
        parsed.content_tokens = Get32(body.data() + offset); offset += 4;
        parsed.candidate_bytes = Get32(body.data() + offset); offset += 4;
        parsed.requested_device = body[offset++];
        if (offset != body.size()) return false;
        result = std::move(parsed); return true;
    } catch (...) { return false; }
}

std::vector<std::uint8_t> EncodeHello(const Identity & identity,
    const std::array<std::uint8_t, 20> & engine, const std::array<std::uint8_t, 32> & build) {
    std::vector<std::uint8_t> body(54);
    std::copy(engine.begin(), engine.end(), body.begin());
    std::copy(build.begin(), build.end(), body.begin() + 20);
    Put16(body, 52, kProtocolProfile);
    return Frame(1, 0, identity, body);
}

std::vector<std::uint8_t> EncodeCandidate(const Identity & identity, std::string_view candidate,
    const CandidateEvidence & evidence) {
    if (!ValidUtf8(candidate, false) || candidate.size() > 8192 || evidence.actual_model_bytes == 0 ||
        (evidence.template_profile != 1 && evidence.template_profile != 65535) ||
        evidence.prompt_tokens == 0 || evidence.generated_tokens == 0 || evidence.generated_tokens > 512 ||
        static_cast<std::uint64_t>(evidence.prompt_tokens) + 513 > 8192 ||
        evidence.finish_reason != 1 || evidence.requested_device != 1 ||
        (evidence.reported_device != 1 && evidence.reported_device != 2)) return {};
    std::vector<std::uint8_t> body; AppendString(body, candidate);
    const auto tail = body.size(); body.resize(tail + 85);
    Put64(body, tail, evidence.actual_model_bytes);
    std::copy(evidence.actual_model_sha256.begin(), evidence.actual_model_sha256.end(), body.begin() + tail + 8);
    std::copy(evidence.template_sha256.begin(), evidence.template_sha256.end(), body.begin() + tail + 40);
    Put16(body, tail + 72, evidence.template_profile); Put32(body, tail + 74, evidence.prompt_tokens);
    Put32(body, tail + 78, evidence.generated_tokens); body[tail + 82] = evidence.finish_reason;
    body[tail + 83] = evidence.requested_device; body[tail + 84] = evidence.reported_device;
    return Frame(3, 1, identity, body);
}
std::vector<std::uint8_t> EncodeFailure(const Identity & identity, FailureCode failure) {
    if (static_cast<std::uint16_t>(failure) < 1 || static_cast<std::uint16_t>(failure) > 11) return {};
    std::vector<std::uint8_t> body(2); Put16(body, 0, static_cast<std::uint16_t>(failure));
    return Frame(4, 1, identity, body);
}
std::vector<std::uint8_t> EncodeCandidateEnd(const Identity & identity, std::string_view candidate) {
    if (!ValidUtf8(candidate, false) || candidate.size() > 8192) return {};
    std::vector<std::uint8_t> body(39); body[0] = 1; Put32(body, 1, static_cast<std::uint32_t>(candidate.size()));
    const auto digest = Sha256(candidate); std::copy(digest.begin(), digest.end(), body.begin() + 5); Put16(body, 37, 0);
    return Frame(5, 2, identity, body);
}
std::vector<std::uint8_t> EncodeFailureEnd(const Identity & identity, FailureCode failure) {
    if (static_cast<std::uint16_t>(failure) < 1 || static_cast<std::uint16_t>(failure) > 11) return {};
    std::vector<std::uint8_t> body(39); body[0] = 2; Put16(body, 37, static_cast<std::uint16_t>(failure));
    return Frame(5, 2, identity, body);
}

struct PipeClient::Impl final {
    HANDLE pipe = INVALID_HANDLE_VALUE;
    HANDLE watcher_event = nullptr;
    OVERLAPPED watcher_overlapped{};
    std::thread watcher;
    StopState * watcher_stop = nullptr;
    std::uint8_t watcher_byte = 0;
    std::atomic<bool> watcher_local_stop_requested{false};

    bool TransferStep(bool write, std::uint8_t * buffer, std::uint32_t bytes,
        std::uint32_t & completed, StopState & stop) noexcept {
        completed = 0;
        if (pipe == INVALID_HANDLE_VALUE || bytes == 0) return false;
        OVERLAPPED operation{};
        operation.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!operation.hEvent) return false;
        DWORD actual = 0;
        const BOOL started = write ? WriteFile(pipe, buffer, bytes, nullptr, &operation) : ReadFile(pipe, buffer, bytes, nullptr, &operation);
        if (!started && GetLastError() != ERROR_IO_PENDING) { CloseHandle(operation.hEvent); return false; }
        bool ok = true;
        while (true) {
            const auto wait = WaitForSingleObject(operation.hEvent, 50);
            if (wait == WAIT_OBJECT_0) break;
            if (wait != WAIT_TIMEOUT || stop.IsStopped()) { CancelIoEx(pipe, &operation); ok = false; break; }
        }
        if (!GetOverlappedResult(pipe, &operation, &actual, TRUE)) ok = false;
        CloseHandle(operation.hEvent);
        if (ok) completed = actual;
        return ok;
    }
};

PipeClient::PipeClient() noexcept : impl_(new (std::nothrow) Impl()) {}
PipeClient::~PipeClient() {
    StopInboundWatch();
    if (impl_ && impl_->pipe != INVALID_HANDLE_VALUE) CloseHandle(impl_->pipe);
}
bool PipeClient::ConnectAndAuthenticate(const std::wstring & name, std::uint32_t parentPid, StopState & stop) noexcept {
    if (!impl_ || parentPid == 0 || stop.IsStopped()) return false;
    const std::wstring path = L"\\\\.\\pipe\\" + name;
    while (!stop.IsStopped()) {
        impl_->pipe = CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED, nullptr);
        if (impl_->pipe != INVALID_HANDLE_VALUE) break;
        if (GetLastError() != ERROR_PIPE_BUSY || !WaitNamedPipeW(path.c_str(), 50)) return false;
    }
    if (impl_->pipe == INVALID_HANDLE_VALUE) return false;
    ULONG server = 0;
    if (!GetNamedPipeServerProcessId(impl_->pipe, &server) || server != parentPid) return false;
    return true;
}
bool PipeClient::ReadBegin(const Identity & identity, BeginRequest & result, StopState & stop) noexcept {
    if (!impl_) return false;
    auto step = [this](bool write, std::uint8_t * next, std::uint32_t remaining,
        std::uint32_t & completed, StopState & currentStop) {
        return impl_->TransferStep(write, next, remaining, completed, currentStop);
    };
    try { return ReadBeginFrom(step, identity, result, stop); } catch (...) { return false; }
}
bool PipeClient::WriteFrame(const std::vector<std::uint8_t> & frame, StopState & stop) noexcept {
    if (!impl_ || frame.empty() || frame.size() > kHeaderBytes + kMaximumBodyBytes) return false;
    auto step = [this](bool write, std::uint8_t * next, std::uint32_t remaining,
        std::uint32_t & completed, StopState & currentStop) {
        return impl_->TransferStep(write, next, remaining, completed, currentStop);
    };
    try { return TransferExact(true, const_cast<std::uint8_t *>(frame.data()),
        static_cast<std::uint32_t>(frame.size()), stop, step); } catch (...) { return false; }
}

#if defined(WD_EDIT_NATIVE_TESTS)
namespace test {
bool ProbeReadBegin(TransferStep step, void * state, const Identity & identity,
    BeginRequest & result, StopState & stop) noexcept {
    if (!step || !state) return false;
    auto invoke = [=](bool write, std::uint8_t * next, std::uint32_t remaining,
        std::uint32_t & completed, StopState & currentStop) {
        return step(state, write, next, remaining, completed, currentStop);
    };
    try { return ReadBeginFrom(invoke, identity, result, stop); } catch (...) { return false; }
}
bool ProbeWriteFrame(TransferStep step, void * state,
    const std::vector<std::uint8_t> & frame, StopState & stop) noexcept {
    if (!step || !state || frame.empty() || frame.size() > kHeaderBytes + kMaximumBodyBytes) return false;
    auto invoke = [=](bool write, std::uint8_t * next, std::uint32_t remaining,
        std::uint32_t & completed, StopState & currentStop) {
        return step(state, write, next, remaining, completed, currentStop);
    };
    try { return TransferExact(true, const_cast<std::uint8_t *>(frame.data()),
        static_cast<std::uint32_t>(frame.size()), stop, invoke); } catch (...) { return false; }
}
bool ProbeInboundWatchRequestsStop(bool waitSucceeded, bool completionSucceeded,
    std::uint32_t completionError, bool localStopRequested) noexcept {
    return InboundWatchRequestsStop(waitSucceeded, completionSucceeded, completionError, localStopRequested);
}
} // namespace test
#endif

bool PipeClient::BeginInboundWatch(StopState & stop) noexcept {
    if (!impl_ || impl_->pipe == INVALID_HANDLE_VALUE || impl_->watcher.joinable()) return false;
    impl_->watcher_event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!impl_->watcher_event) return false;
    impl_->watcher_overlapped = {}; impl_->watcher_overlapped.hEvent = impl_->watcher_event;
    impl_->watcher_stop = &stop;
    impl_->watcher_local_stop_requested.store(false, std::memory_order_release);
    const BOOL started = ReadFile(impl_->pipe, &impl_->watcher_byte, 1, nullptr, &impl_->watcher_overlapped);
    if (!started && GetLastError() != ERROR_IO_PENDING) {
        CloseHandle(impl_->watcher_event);
        impl_->watcher_event = nullptr;
        impl_->watcher_overlapped = {};
        impl_->watcher_stop = nullptr;
        impl_->watcher_byte = 0;
        return false;
    }
    try {
        impl_->watcher = std::thread([state = impl_.get()]() {
            const DWORD wait = WaitForSingleObject(state->watcher_event, INFINITE);
            DWORD bytes = 0;
            BOOL completed = FALSE;
            DWORD completionError = ERROR_SUCCESS;
            if (wait == WAIT_OBJECT_0) {
                completed = GetOverlappedResult(state->pipe, &state->watcher_overlapped, &bytes, FALSE);
                if (!completed) completionError = GetLastError();
            }
            if (InboundWatchRequestsStop(wait == WAIT_OBJECT_0, completed != FALSE, completionError,
                state->watcher_local_stop_requested.load(std::memory_order_acquire)))
                state->watcher_stop->RequestStop();
        });
    } catch (...) {
        impl_->watcher_local_stop_requested.store(true, std::memory_order_release);
        CancelIoEx(impl_->pipe, &impl_->watcher_overlapped);
        DWORD bytes = 0;
        const BOOL completed = GetOverlappedResult(impl_->pipe, &impl_->watcher_overlapped, &bytes, TRUE);
        const DWORD completionError = completed ? ERROR_SUCCESS : GetLastError();
        if (completed || completionError != ERROR_IO_INCOMPLETE) {
            if (CloseHandle(impl_->watcher_event)) {
                impl_->watcher_event = nullptr;
                impl_->watcher_overlapped = {};
                impl_->watcher_stop = nullptr;
                impl_->watcher_byte = 0;
                impl_->watcher_local_stop_requested.store(false, std::memory_order_release);
            }
        }
        return false;
    }
    return true;
}
bool PipeClient::StopInboundWatch() noexcept {
    if (!impl_ || !impl_->watcher_event) return true;
    bool ok = true;
    impl_->watcher_local_stop_requested.store(true, std::memory_order_release);
    const BOOL cancelled = CancelIoEx(impl_->pipe, &impl_->watcher_overlapped);
    const DWORD cancelError = cancelled ? ERROR_SUCCESS : GetLastError();
    if (!cancelled && cancelError != ERROR_NOT_FOUND) ok = false;
    if (impl_->watcher.joinable()) impl_->watcher.join();
    DWORD bytes = 0;
    const BOOL completed = GetOverlappedResult(impl_->pipe, &impl_->watcher_overlapped, &bytes, TRUE);
    const DWORD completionError = completed ? ERROR_SUCCESS : GetLastError();
    if (!completed && completionError != ERROR_OPERATION_ABORTED && completionError != ERROR_BROKEN_PIPE &&
        completionError != ERROR_PIPE_NOT_CONNECTED) ok = false;
    const BOOL closed = CloseHandle(impl_->watcher_event);
    const DWORD closeError = closed ? ERROR_SUCCESS : GetLastError();
#if defined(WD_EDIT_NATIVE_TESTS)
    if (!ok || !closed) {
        std::fprintf(stderr,
            "WIRE_WATCH_STOP_DIAGNOSTIC cancel=%lu cancel_error=%lu completion=%lu completion_error=%lu close=%lu close_error=%lu\n",
            static_cast<unsigned long>(cancelled != FALSE), static_cast<unsigned long>(cancelError),
            static_cast<unsigned long>(completed != FALSE), static_cast<unsigned long>(completionError),
            static_cast<unsigned long>(closed != FALSE), static_cast<unsigned long>(closeError));
    }
#endif
    if (!closed) return false;
    impl_->watcher_event = nullptr;
    impl_->watcher_overlapped = {};
    impl_->watcher_stop = nullptr;
    impl_->watcher_byte = 0;
    impl_->watcher_local_stop_requested.store(false, std::memory_order_release);
    return ok;
}

} // namespace wdedit
