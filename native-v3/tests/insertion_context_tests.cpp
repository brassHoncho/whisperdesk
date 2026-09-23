#include "insertion_context.hpp"
#include <json.hpp>

#include <cstdint>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

namespace context = whisperdesk::insertion_context;
using nlohmann::json;

namespace {

std::u16string utf16(const std::string& input) {
    std::u16string result;
    for (std::size_t offset = 0; offset < input.size();) {
        const auto first = static_cast<unsigned char>(input[offset++]);
        std::uint32_t code_point = 0;
        std::size_t continuation_count = 0;
        if (first <= 0x7fU) code_point = first;
        else if ((first & 0xe0U) == 0xc0U) { code_point = first & 0x1fU; continuation_count = 1; }
        else if ((first & 0xf0U) == 0xe0U) { code_point = first & 0x0fU; continuation_count = 2; }
        else if ((first & 0xf8U) == 0xf0U) { code_point = first & 0x07U; continuation_count = 3; }
        else throw std::runtime_error("invalid fixture UTF-8 lead");
        if (offset + continuation_count > input.size()) throw std::runtime_error("truncated fixture UTF-8");
        for (std::size_t index = 0; index < continuation_count; ++index) {
            const auto next = static_cast<unsigned char>(input[offset++]);
            if ((next & 0xc0U) != 0x80U) throw std::runtime_error("invalid fixture UTF-8 continuation");
            code_point = (code_point << 6U) | (next & 0x3fU);
        }
        if ((continuation_count == 1 && code_point < 0x80U) ||
            (continuation_count == 2 && code_point < 0x800U) ||
            (continuation_count == 3 && code_point < 0x10000U) ||
            code_point > 0x10ffffU || (code_point >= 0xd800U && code_point <= 0xdfffU))
            throw std::runtime_error("non-canonical fixture UTF-8");
        if (code_point <= 0xffffU) result.push_back(static_cast<char16_t>(code_point));
        else {
            code_point -= 0x10000U;
            result.push_back(static_cast<char16_t>(0xd800U + (code_point >> 10U)));
            result.push_back(static_cast<char16_t>(0xdc00U + (code_point & 0x3ffU)));
        }
    }
    return result;
}

context::sentence_boundary sentence(const std::string& value) {
    if (value == "Unknown") return context::sentence_boundary::unknown;
    if (value == "Start") return context::sentence_boundary::start;
    if (value == "Continuation") return context::sentence_boundary::continuation;
    throw std::runtime_error("unknown fixture sentence");
}

context::separator_boundary separator(const std::string& value) {
    if (value == "Unknown") return context::separator_boundary::unknown;
    if (value == "Suppress") return context::separator_boundary::suppress;
    if (value == "Permit") return context::separator_boundary::permit;
    throw std::runtime_error("unknown fixture separator");
}

context::cleanup_category category(const std::string& value) {
    if (value == "Unknown") return context::cleanup_category::unknown;
    if (value == "Generic") return context::cleanup_category::generic;
    if (value == "Email") return context::cleanup_category::email;
    if (value == "Chat") return context::cleanup_category::chat;
    if (value == "Document") return context::cleanup_category::document;
    if (value == "Terminal") return context::cleanup_category::terminal;
    if (value == "Ide") return context::cleanup_category::ide;
    if (value == "AiAssistant") return context::cleanup_category::ai_assistant;
    throw std::runtime_error("unknown fixture category");
}

context::cleanup_mode mode(const std::string& value) {
    if (value == "Dictation") return context::cleanup_mode::dictation;
    if (value == "PromptWriting") return context::cleanup_mode::prompt_writing;
    throw std::runtime_error("unknown fixture mode");
}

context::exact_text_reason exact_reason(const std::string& value) {
    if (value == "None") return context::exact_text_reason::none;
    if (value == "GlobalDisabled") return context::exact_text_reason::global_disabled;
    if (value == "AppDisabled") return context::exact_text_reason::app_disabled;
    if (value == "Terminal") return context::exact_text_reason::terminal;
    if (value == "Ide") return context::exact_text_reason::ide;
    if (value == "MixedEditor") return context::exact_text_reason::mixed_editor;
    if (value == "ClassificationUnknown") return context::exact_text_reason::classification_unknown;
    throw std::runtime_error("unknown fixture exact reason");
}

context::evidence_status status(const std::string& value) {
    if (value == "Complete") return context::evidence_status::complete;
    if (value == "Unavailable") return context::evidence_status::unavailable;
    if (value == "NonAscii") return context::evidence_status::non_ascii;
    if (value == "OverCap") return context::evidence_status::over_cap;
    if (value == "Malformed") return context::evidence_status::malformed;
    throw std::runtime_error("unknown fixture evidence status");
}

void require(bool condition, const std::string& message) {
    if (!condition) throw std::runtime_error(message);
}

template <typename Callback>
void require_invalid(Callback&& callback, const std::string& message) {
    try { callback(); }
    catch (const std::invalid_argument&) { return; }
    throw std::runtime_error(message);
}

context::observed_text observed(context::evidence_status input_status, const std::string& value) {
    return context::observed_text{input_status, input_status == context::evidence_status::complete ? utf16(value) : std::u16string{}};
}

void test_spacing_fixture(const json& fixture) {
    std::size_t count = 0;
    for (const auto& item : fixture.at("spacing_cases")) {
        context::context_input input{
            {utf16(item.at("before").get<std::string>()), item.at("left_complete").get<bool>(), item.at("left_adjacent").get<bool>(), item.at("left_reaches_document_start").get<bool>()},
            {utf16(item.at("after").get<std::string>()), item.at("right_complete").get<bool>(), item.at("right_adjacent").get<bool>(), item.at("right_reaches_document_end").get<bool>()}
        };
        const auto actual = context::derive_context_facts(input);
        require(actual.sentence == sentence(item.at("sentence")), item.at("id").get<std::string>() + " sentence");
        require(actual.leading == separator(item.at("leading")), item.at("id").get<std::string>() + " leading");
        require(actual.trailing == separator(item.at("trailing")), item.at("id").get<std::string>() + " trailing");
        ++count;
    }
    require(count >= 15U, "shared spacing vector count regressed");
}

void test_character_tables(const json& fixture) {
    const auto& sets = fixture.at("character_sets");
    for (const auto& value : sets.at("python_whitespace_units")) {
        const auto unit = static_cast<char16_t>(value.get<std::uint16_t>());
        const auto actual = context::derive_context_facts({{{u'w', unit}, true, true, false}, {{unit, u'n'}, true, true, false}});
        require(actual.leading == context::separator_boundary::suppress, "whitespace leading table");
        require(actual.trailing == context::separator_boundary::suppress, "whitespace trailing table");
    }
    for (const auto& value : sets.at("trailing_closer_units")) {
        const auto unit = static_cast<char16_t>(value.get<std::uint16_t>());
        const auto actual = context::derive_context_facts({{{u'd', u'o', u'n', u'e', u'.', unit}, true, true, true}, {{}, true, false, true}});
        require(actual.sentence == context::sentence_boundary::start, "closer sentence table");
    }
    for (const auto& value : sets.at("attach_to_previous_units")) {
        const auto unit = static_cast<char16_t>(value.get<std::uint16_t>());
        const auto actual = context::derive_context_facts({{{u'w'}, true, true, false}, {{unit, u'n'}, true, true, false}});
        require(actual.trailing == context::separator_boundary::suppress, "attach-to-previous trailing table");
    }
    for (const auto& value : sets.at("attach_to_following_units")) {
        const auto unit = static_cast<char16_t>(value.get<std::uint16_t>());
        const auto actual = context::derive_context_facts({{{u'w', unit}, true, true, false}, {{u'n'}, true, true, false}});
        require(actual.leading == context::separator_boundary::suppress, "attach-to-following leading table");
    }
}

context::policy_snapshot snapshot_from(const json& item) {
    context::policy_snapshot snapshot{1U, item.at("enabled").get<bool>(), {}};
    for (const auto& entry : item.at("entries")) {
        snapshot.entries.push_back({entry.at("slot").get<std::uint16_t>(), utf16(entry.at("process").get<std::string>()), entry.at("flags").get<std::uint8_t>()});
    }
    return snapshot;
}

void test_policy_fixture(const json& fixture) {
    std::size_t count = 0;
    for (const auto& item : fixture.at("policy_cases")) {
        const auto combined = context::derive_preparation(
            {{{u'w'}, true, true, false}, {{u'n'}, true, true, false}},
            snapshot_from(item), {
            observed(status(item.at("process_status")), item.at("process").get<std::string>()),
            observed(status(item.at("title_status")), item.at("title").get<std::string>())
        });
        const auto actual = combined.policy;
        require(actual.category == category(item.at("category")), item.at("id").get<std::string>() + " category");
        require(actual.mode == mode(item.at("mode")), item.at("id").get<std::string>() + " mode");
        require(actual.exact_text == exact_reason(item.at("exact")), item.at("id").get<std::string>() + " exact");
        require(actual.matched_slot == item.at("slot").get<std::uint16_t>(), item.at("id").get<std::string>() + " slot");
        if (actual.exact_text == context::exact_text_reason::none) {
            require(combined.facts.sentence == context::sentence_boundary::continuation &&
                combined.facts.leading == context::separator_boundary::permit &&
                combined.facts.trailing == context::separator_boundary::permit,
                item.at("id").get<std::string>() + " enabled facts");
        } else {
            require(combined.facts.sentence == context::sentence_boundary::unknown &&
                combined.facts.leading == context::separator_boundary::unknown &&
                combined.facts.trailing == context::separator_boundary::unknown,
                item.at("id").get<std::string>() + " exact facts");
        }
        ++count;
    }
    require(count >= 13U, "shared policy vector count regressed");
}

void test_all_policy_sets(const json& fixture) {
    const auto& sets = fixture.at("policy_sets");
    const auto empty_snapshot = context::policy_snapshot{1U, true, {}};
    const auto check_processes = [&](const char* key, context::cleanup_category expected, context::exact_text_reason exact) {
        for (const auto& value : sets.at(key)) {
            const auto result = context::derive_policy(empty_snapshot, {
                observed(context::evidence_status::complete, value.get<std::string>()),
                observed(context::evidence_status::complete, "ordinary")});
            require(result.category == expected && result.exact_text == exact, std::string("process set ") + key);
        }
    };
    check_processes("terminal_processes", context::cleanup_category::terminal, context::exact_text_reason::terminal);
    check_processes("ide_processes", context::cleanup_category::ide, context::exact_text_reason::ide);
    check_processes("ai_processes", context::cleanup_category::ai_assistant, context::exact_text_reason::mixed_editor);
    check_processes("email_processes", context::cleanup_category::email, context::exact_text_reason::none);
    check_processes("chat_processes", context::cleanup_category::chat, context::exact_text_reason::none);
    check_processes("document_processes", context::cleanup_category::document, context::exact_text_reason::none);

    const auto check_titles = [&](const char* key, context::cleanup_category expected) {
        for (const auto& value : sets.at(key)) {
            const auto result = context::derive_policy(empty_snapshot, {
                observed(context::evidence_status::complete, "chrome.exe"),
                observed(context::evidence_status::complete, "Window - " + value.get<std::string>() + " - app")});
            require(result.category == expected, std::string("title set ") + key);
        }
    };
    check_titles("ai_title_markers", context::cleanup_category::ai_assistant);
    check_titles("email_title_markers", context::cleanup_category::email);
    check_titles("chat_title_markers", context::cleanup_category::chat);
}

void test_limits_and_invalid_inputs(const json& fixture) {
    const auto& limits = fixture.at("limits");
    const auto context_cap = limits.at("context_units").get<std::size_t>();
    const auto process_cap = limits.at("process_units").get<std::size_t>();
    const auto caption_cap = limits.at("caption_units").get<std::size_t>();
    const auto selector_cap = limits.at("selector_units").get<std::size_t>();
    const auto entry_cap = limits.at("snapshot_entries").get<std::size_t>();

    (void)context::derive_context_facts({{std::u16string(context_cap, u'a'), true, true, false}, {{}, true, false, true}});
    require_invalid([&] { (void)context::derive_context_facts({{std::u16string(context_cap + 1U, u'a'), true, true, false}, {{}, true, false, true}}); }, "context cap+1 accepted");
    (void)context::derive_policy({1U, true, {}}, {{context::evidence_status::complete, std::u16string(process_cap, u'a')}, {context::evidence_status::complete, std::u16string(caption_cap, u'a')}});
    (void)context::derive_policy({1U, true, {}}, {{context::evidence_status::complete, std::u16string(process_cap, u'a')}, {context::evidence_status::complete, std::u16string(caption_cap - 1U, u'a')}});
    require_invalid([&] { (void)context::derive_policy({1U, true, {}}, {{context::evidence_status::complete, std::u16string(process_cap + 1U, u'a')}, {context::evidence_status::complete, {}}}); }, "process cap+1 accepted");
    require_invalid([&] { (void)context::derive_policy({1U, true, {}}, {{context::evidence_status::complete, u"app.exe"}, {context::evidence_status::complete, std::u16string(caption_cap + 1U, u'a')}}); }, "caption cap+1 accepted");
    for (const auto& item : fixture.at("utf16_unit_cases")) {
        std::u16string units;
        for (const auto& unit : item.at("units")) units.push_back(static_cast<char16_t>(unit.get<std::uint16_t>()));
        if (item.at("valid").get<bool>()) {
            const auto facts = context::derive_context_facts({{units, true, true, true}, {{}, true, false, true}});
            require(facts.sentence == context::sentence_boundary::continuation, item.at("id").get<std::string>() + " valid UTF-16");
        } else {
            require_invalid([&] { (void)context::derive_context_facts({{units, true, true, false}, {{}, true, false, true}}); }, item.at("id").get<std::string>() + " malformed context accepted");
            require_invalid([&] { (void)context::derive_policy({1U, true, {}}, {{context::evidence_status::complete, units}, {context::evidence_status::complete, {}}}); }, item.at("id").get<std::string>() + " malformed process accepted");
        }
    }
    require_invalid([&] { (void)context::derive_policy({1U, true, {}}, {{context::evidence_status::unavailable, u"hidden.exe"}, {context::evidence_status::unavailable, {}}}); }, "unavailable text copied");

    context::policy_snapshot maximum{1U, true, {}};
    for (std::size_t i = 1; i <= entry_cap; ++i)
        maximum.entries.push_back({static_cast<std::uint16_t>(i), utf16("a" + std::to_string(100U + i) + ".exe"), context::disabled_flag});
    context::validate_policy_snapshot(maximum);
    maximum.entries.push_back({static_cast<std::uint16_t>(entry_cap + 1U), u"overflow.exe", context::disabled_flag});
    require_invalid([&] { context::validate_policy_snapshot(maximum); }, "snapshot cap+1 accepted");
    require_invalid([&] { context::validate_policy_snapshot({1U, true, {{1U, std::u16string(selector_cap + 1U, u'a'), context::disabled_flag}}}); }, "selector cap+1 accepted");
    context::validate_policy_snapshot({1U, true, {{1U, std::u16string(selector_cap, u'a'), context::disabled_flag}}});
    require_invalid([&] { context::validate_policy_snapshot({1U, true, {{1U, u"A.exe", context::disabled_flag}}}); }, "uppercase selector accepted");
    require_invalid([&] { context::validate_policy_snapshot({1U, true, {{1U, u"café.exe", context::disabled_flag}}}); }, "non-ASCII selector accepted");
    require_invalid([&] { context::validate_policy_snapshot({1U, true, {{1U, u"folder/app.exe", context::disabled_flag}}}); }, "path selector accepted");
    require_invalid([&] { context::validate_policy_snapshot({1U, true, {{1U, u"one.exe", 0U}}}); }, "zero flags accepted");
    require_invalid([&] { context::validate_policy_snapshot({1U, true, {{1U, u"one.exe", context::disabled_flag}, {1U, u"two.exe", context::disabled_flag}}}); }, "duplicate slot accepted");
    require_invalid([&] { context::validate_policy_snapshot({1U, true, {{1U, u"same.exe", context::disabled_flag}, {2U, u"same.exe", context::disabled_flag}}}); }, "duplicate selector accepted");
    require_invalid([&] { context::validate_policy_snapshot({2U, true, {}}); }, "rules revision accepted");

    const auto clipped_closers = context::derive_context_facts({{std::u16string(context_cap, u')'), true, true, false}, {{u'n'}, true, true, false}});
    require(clipped_closers.sentence == context::sentence_boundary::unknown, "clipped closer prefix inferred start");
    const auto complete_whitespace = context::derive_context_facts({{u"   ", true, true, true}, {{u'n'}, true, true, false}});
    require(complete_whitespace.sentence == context::sentence_boundary::start, "complete whitespace prefix did not prove start");
    const auto surrogate_context = context::derive_context_facts({{{u'\xd83d', u'\xde00'}, true, true, true}, {{u'n'}, true, true, false}});
    require(surrogate_context.sentence == context::sentence_boundary::continuation, "surrogate context classification");
}

} // namespace

int main(int argc, char** argv) {
    try {
        if (argc != 2) throw std::runtime_error("expected shared fixture path");
        std::ifstream stream(argv[1], std::ios::binary);
        if (!stream) throw std::runtime_error("shared fixture unavailable");
        const auto fixture = json::parse(stream);
        require(fixture.at("schema") == "whisperdesk-insertion-context-v1", "fixture schema");
        test_spacing_fixture(fixture);
        test_character_tables(fixture);
        test_policy_fixture(fixture);
        test_all_policy_sets(fixture);
        test_limits_and_invalid_inputs(fixture);
        std::cout << "insertion-context fixture parity passed: spacing=" << fixture.at("spacing_cases").size()
                  << " policy=" << fixture.at("policy_cases").size() << '\n';
        return 0;
    } catch (const std::exception& error) {
        std::cerr << "insertion-context test failure: " << error.what() << '\n';
        return 1;
    }
}
