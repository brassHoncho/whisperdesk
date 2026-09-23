#pragma once
#include <nemo_speech/asr.h>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <memory>
#include <span>
#include <stdexcept>
#include <string>
#include <vector>

namespace whisperdesk::speech {
struct Error : std::runtime_error { using std::runtime_error::runtime_error; };
// Function table is the C ABI seam. A loaded table retains its DLL module.
struct Api {
    std::shared_ptr<void> module;
    decltype(&nemo_speech_asr_create) create{};
    decltype(&nemo_speech_asr_destroy) destroy{};
    decltype(&nemo_speech_asr_recognition_options_default) defaults{};
    decltype(&nemo_speech_asr_streaming_recognize) start{};
    decltype(&nemo_speech_asr_stream_push_f32) push{};
    decltype(&nemo_speech_asr_stream_next) next{};
    decltype(&nemo_speech_asr_stream_finish) finish{};
    decltype(&nemo_speech_asr_stream_close) close{};
    decltype(&nemo_speech_asr_result_is_final) is_final{};
    decltype(&nemo_speech_asr_result_transcript) transcript{};
    decltype(&nemo_speech_asr_result_destroy) free_result{};
    static Api load(const std::filesystem::path& runtime_directory);
};
struct ModelSpec {
    std::filesystem::path path;
    std::string expected_sha256;
    uint64_t expected_bytes;
    int device; // -1 CPU; >=0 index. Binary runtime chooses CUDA versus Vulkan.
};
struct PcmFormat { uint32_t rate=16000; uint16_t channels=1; uint16_t bits=16; };
struct Frame {
    std::string session;
    uint64_t sequence;
    uint64_t sample_offset;
    std::span<const std::byte> pcm16le;
    PcmFormat format{};
};
struct Result { std::string session; std::string text; bool final; };
// Single owner thread, including destruction. Cancel is synchronous at a safe
// boundary; it cannot interrupt an SDK call. No callbacks are made by this class.
class Engine {
public:
    Engine(Api api, const ModelSpec& model);
    ~Engine();
    Engine(const Engine&)=delete;
    Engine& operator=(const Engine&)=delete;
    void start(std::string session);
    void push(const Frame& frame);
    std::vector<Result> pull(const std::string& session);
    std::vector<Result> finish(const std::string& session);
    void cancel(const std::string& session);
    int requested_device() const noexcept;
private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};
}
