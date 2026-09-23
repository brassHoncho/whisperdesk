#include "LocalEditTemplate.h"
#include "qwen35_fixture.generated.h"

#include "json.h"
#include "jinja/lexer.h"
#include "jinja/parser.h"
#include "jinja/runtime.h"
#include "jinja/value.h"

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <bcrypt.h>

#include <array>
#include <cstdint>
#include <cstdio>
#include <string>
#include <string_view>
#include <vector>

namespace {

struct TestState final {
    int total = 0;
    std::vector<int> failed;

    void Check(int id, bool condition) {
        ++total;
        if (!condition) failed.push_back(id);
    }
};

std::array<std::uint8_t, 32> Sha256(std::string_view bytes) {
    std::array<std::uint8_t, 32> digest{};
    BCRYPT_ALG_HANDLE algorithm = nullptr;
    BCRYPT_HASH_HANDLE hash = nullptr;
    DWORD object_bytes = 0;
    DWORD copied = 0;
    std::vector<std::uint8_t> object;
    if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0 ||
        BCryptGetProperty(algorithm, BCRYPT_OBJECT_LENGTH,
            reinterpret_cast<PUCHAR>(&object_bytes), sizeof(object_bytes), &copied, 0) < 0) {
        if (algorithm != nullptr) BCryptCloseAlgorithmProvider(algorithm, 0);
        return {};
    }
    object.resize(object_bytes);
    if (BCryptCreateHash(algorithm, &hash, object.data(), object_bytes, nullptr, 0, 0) < 0 ||
        BCryptHashData(hash, reinterpret_cast<PUCHAR>(const_cast<char *>(bytes.data())),
            static_cast<ULONG>(bytes.size()), 0) < 0 ||
        BCryptFinishHash(hash, digest.data(), static_cast<ULONG>(digest.size()), 0) < 0) {
        digest.fill(0);
    }
    if (hash != nullptr) BCryptDestroyHash(hash);
    BCryptCloseAlgorithmProvider(algorithm, 0);
    return digest;
}

std::array<std::uint8_t, 32> ExpectedTemplateDigest() {
    return { 0x27, 0x3d, 0x8e, 0x0e, 0x68, 0x3b, 0x88, 0x50,
             0x71, 0xfb, 0x17, 0xe0, 0x8d, 0x71, 0xe5, 0xf2,
             0xa5, 0xdd, 0xfb, 0x53, 0x09, 0x75, 0x61, 0x81,
             0x68, 0x1d, 0xe4, 0xf5, 0xa1, 0x82, 0x2d, 0x80 };
}

std::string RenderRawAtTime(std::string_view template_utf8, std::string_view system_text,
    std::string_view source, std::string_view instruction, std::time_t current_time) {
    common_json user = common_json::object();
    user["source"] = source;
    user["requested_edit"] = instruction;

    common_json inputs = common_json::object();
    inputs["messages"] = common_json::array({
        common_json::object({ {"role", "system"}, {"content", system_text} }),
        common_json::object({ {"role", "user"}, {"content", user.dump()} })
    });
    inputs["enable_thinking"] = false;
    inputs["add_generation_prompt"] = true;
    inputs["bos_token"] = "";
    inputs["eos_token"] = "<|im_end|>";

    std::string source_template(template_utf8);
    jinja::lexer lexer;
    auto tokens = lexer.tokenize(source_template);
    auto program = jinja::parse_from_tokens(tokens);
    jinja::context context(source_template);
    context.current_time = current_time;
    jinja::global_from_json(context, inputs, true);
    jinja::runtime runtime(context);
    auto result = runtime.execute(program);
    return jinja::runtime::gather_string_parts(result)->as_string().str();
}

std::string MakeBytes(std::initializer_list<unsigned int> bytes) {
    std::string result;
    for (const auto byte : bytes) result.push_back(static_cast<char>(byte));
    return result;
}

void TestFixtureAndGoldens(TestState & state, const common_json & fixture,
    std::string_view template_utf8, std::string_view system_text) {
    state.Check(1, template_utf8.size() == 7755 && Sha256(template_utf8) == ExpectedTemplateDigest());
    const auto & tokens = fixture.at("selected_tokens");
    state.Check(2, tokens.size() == 276);

    constexpr std::array<std::string_view, 33> active = {
        "<|endoftext|>", "<|im_start|>", "<|im_end|>", "<|object_ref_start|>",
        "<|object_ref_end|>", "<|box_start|>", "<|box_end|>", "<|quad_start|>",
        "<|quad_end|>", "<|vision_start|>", "<|vision_end|>", "<|vision_pad|>",
        "<|image_pad|>", "<|video_pad|>", "<tool_call>", "</tool_call>",
        "<|fim_prefix|>", "<|fim_middle|>", "<|fim_suffix|>", "<|fim_pad|>",
        "<|repo_name|>", "<|file_sep|>", "<tool_response>", "</tool_response>",
        "<think>", "</think>", "<|audio_start|>", "<|audio_end|>", "<tts_pad>",
        "<tts_text_bos>", "<tts_text_eod>", "<tts_text_bos_single>", "<|audio_pad|>"
    };
    bool inventory_ok = tokens.size() == 276;
    for (std::size_t index = 0; inventory_ok && index < active.size(); ++index) {
        const auto & token = tokens.at(index);
        const auto expected_type = index == 14 || index == 15 || (index >= 22 && index <= 25) ? 4 : 3;
        inventory_ok = token.at("id").get<int>() == 248044 + static_cast<int>(index) &&
            token.at("type").get<int>() == expected_type &&
            token.at("text").get<std::string>() == active[index];
    }
    for (int id = 248077; inventory_ok && id <= 248319; ++id) {
        const auto & token = tokens.at(static_cast<std::size_t>(id - 248044));
        inventory_ok = token.at("id").get<int>() == id && token.at("type").get<int>() == 5 &&
            token.at("text").get<std::string>() == "[PAD" + std::to_string(id) + "]";
    }
    state.Check(3, inventory_ok);

    TemplateResult invalid_default;
    state.Check(4, invalid_default.status == TemplateStatus::Invalid && invalid_default.prompt_utf8.empty());

    const auto & cases = fixture.at("cases");
    state.Check(5, cases.size() == 5);
    for (std::size_t index = 0; index < cases.size(); ++index) {
        const auto & test_case = cases.at(index);
        const auto source = test_case.at("source").get<std::string>();
        const auto instruction = test_case.at("requested_edit").get<std::string>();
        const auto expected = test_case.at("expected_prompt").get<std::string>();
        const auto result = RenderQwen35Edit(template_utf8, source, instruction);
        state.Check(10 + static_cast<int>(index), result.status == TemplateStatus::Rendered &&
            result.prompt_utf8 == expected);
    }

    const auto whitespace_user_json = cases.at(3).at("user_json").get<std::string>();
    const auto decoded_whitespace = common_json::parse(whitespace_user_json).at("source").get<std::string>();
    state.Check(16, decoded_whitespace == std::string(" \t\r\n ", 5));

    try {
        const auto & grammar = cases.at(0);
        const auto first = RenderRawAtTime(template_utf8, system_text,
            grammar.at("source").get<std::string>(), grammar.at("requested_edit").get<std::string>(), 1);
        const auto second = RenderRawAtTime(template_utf8, system_text,
            grammar.at("source").get<std::string>(), grammar.at("requested_edit").get<std::string>(), 2'000'000'000);
        state.Check(20, first == second && first == grammar.at("expected_prompt").get<std::string>());
    } catch (...) {
        state.Check(20, false);
    }
}

void TestForbiddenInventory(TestState & state, const common_json & fixture, std::string_view template_utf8) {
    bool source_rejected = true;
    bool instruction_rejected = true;
    const auto & tokens = fixture.at("selected_tokens");
    for (std::size_t index = 0; index < tokens.size(); ++index) {
        const auto spelling = tokens.at(index).at("text").get<std::string>();
        const auto source = RenderQwen35Edit(template_utf8, "prefix " + spelling + " suffix", "rewrite");
        const auto instruction = RenderQwen35Edit(template_utf8, "source", "prefix " + spelling + " suffix");
        source_rejected = source_rejected && source.status == TemplateStatus::TemplateRejected && source.prompt_utf8.empty();
        instruction_rejected = instruction_rejected && instruction.status == TemplateStatus::TemplateRejected && instruction.prompt_utf8.empty();
    }
    state.Check(30, source_rejected);
    state.Check(31, instruction_rejected);
}

void TestInputAndLimits(TestState & state, std::string_view template_utf8) {
    const std::array<std::string, 9> malformed = {
        MakeBytes({0x80}), MakeBytes({0xc0, 0x80}), MakeBytes({0xe0, 0x80, 0x80}),
        MakeBytes({0xed, 0xa0, 0x80}), MakeBytes({0xf4, 0x90, 0x80, 0x80}),
        MakeBytes({0xf8, 0x88, 0x80, 0x80, 0x80}), MakeBytes({0xc2}),
        MakeBytes({0xe2, 0x82}), MakeBytes({0xf0, 0x9f, 0x8c})
    };
    bool malformed_rejected = true;
    for (const auto & value : malformed) {
        const auto source = RenderQwen35Edit(template_utf8, value, "rewrite");
        const auto instruction = RenderQwen35Edit(template_utf8, "source", value);
        malformed_rejected = malformed_rejected && source.status == TemplateStatus::InvalidInput &&
            instruction.status == TemplateStatus::InvalidInput && source.prompt_utf8.empty() && instruction.prompt_utf8.empty();
    }
    state.Check(40, malformed_rejected);

    const std::string nul("a\0b", 3);
    state.Check(41,
        RenderQwen35Edit(template_utf8, "", "rewrite").status == TemplateStatus::InvalidInput &&
        RenderQwen35Edit(template_utf8, "source", "").status == TemplateStatus::InvalidInput &&
        RenderQwen35Edit(template_utf8, nul, "rewrite").status == TemplateStatus::InvalidInput &&
        RenderQwen35Edit(template_utf8, "source", nul).status == TemplateStatus::InvalidInput);

    state.Check(42,
        RenderQwen35Edit(template_utf8, "source", " \t\r\n").status == TemplateStatus::InvalidInput &&
        RenderQwen35Edit(template_utf8, "source", "\xc2\xa0").status == TemplateStatus::InvalidInput &&
        RenderQwen35Edit(template_utf8, "source", "\xe3\x80\x80").status == TemplateStatus::InvalidInput);

    const auto source_boundary = RenderQwen35Edit(template_utf8, std::string(16'384, 's'), "rewrite");
    const auto instruction_boundary = RenderQwen35Edit(template_utf8, "source", std::string(4'096, 'i'));
    state.Check(50, source_boundary.status == TemplateStatus::Rendered &&
        instruction_boundary.status == TemplateStatus::Rendered);
    state.Check(51,
        RenderQwen35Edit(template_utf8, std::string(16'385, 's'), "rewrite").status == TemplateStatus::LimitExceeded &&
        RenderQwen35Edit(template_utf8, "source", std::string(4'097, 'i')).status == TemplateStatus::LimitExceeded);
    state.Check(52,
        RenderQwen35Edit(template_utf8, std::string(16'384, '\x01'), "rewrite").status == TemplateStatus::LimitExceeded);

    std::string wrong_length(template_utf8.substr(0, template_utf8.size() - 1));
    std::string wrong_length_over(template_utf8);
    wrong_length_over.push_back('x');
    std::string wrong_digest(template_utf8);
    wrong_digest[100] = static_cast<char>(wrong_digest[100] ^ 1);
    state.Check(60,
        RenderQwen35Edit(wrong_length, "source", "rewrite").status == TemplateStatus::UnsupportedProfile &&
        RenderQwen35Edit(wrong_length_over, "source", "rewrite").status == TemplateStatus::UnsupportedProfile &&
        RenderQwen35Edit(wrong_digest, "source", "rewrite").status == TemplateStatus::UnsupportedProfile);
}

} // namespace

int main(int argc, char ** argv) {
    if (argc != 1 || argv == nullptr) {
        std::fputs("TASK12C_TEMPLATE_TESTS result=FAIL total=1 failed=1 ids=90\n", stdout);
        return 1;
    }

    TestState state;
    try {
        const std::string fixture_bytes(reinterpret_cast<const char *>(kQwen35FixtureJson), kQwen35FixtureJsonBytes);
        const auto fixture = common_json::parse(fixture_bytes);
        const auto template_utf8 = fixture.at("template").at("utf8").get<std::string>();
        const auto system_text = fixture.at("system_text").get<std::string>();
        TestFixtureAndGoldens(state, fixture, template_utf8, system_text);
        TestForbiddenInventory(state, fixture, template_utf8);
        TestInputAndLimits(state, template_utf8);
    } catch (...) {
        state.Check(99, false);
    }

    if (state.failed.empty()) {
        std::fprintf(stdout, "TASK12C_TEMPLATE_TESTS result=PASS total=%d failed=0\n", state.total);
        return 0;
    }
    std::fprintf(stdout, "TASK12C_TEMPLATE_TESTS result=FAIL total=%d failed=%zu ids=", state.total, state.failed.size());
    for (std::size_t index = 0; index < state.failed.size(); ++index) {
        if (index != 0) std::fputc(',', stdout);
        std::fprintf(stdout, "%d", state.failed[index]);
    }
    std::fputc('\n', stdout);
    return 1;
}
