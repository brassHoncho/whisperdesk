#include "../src/WhisperDesk.VoiceEditTarget/target_contract.hpp"

#include <cassert>
#include <cstdint>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

namespace {
using namespace whisperdesk::voice_edit_target;

token make_token(std::uint8_t first) {
    token value{};
    for (std::size_t index = 0; index < value.size(); ++index) value[index] = static_cast<std::uint8_t>(first + index);
    return value;
}

message request(operation op, std::uint64_t sequence, token authority = {}, bytes payload = {}) {
    return {op, sequence, status::request, authority, std::move(payload)};
}

bytes text(const std::string& value) { return bytes(value.begin(), value.end()); }

std::vector<std::uint8_t> body(const message& value) {
    auto frame = encode_reply(value);
    return {frame.begin() + 4, frame.end()};
}

int checks = 0;
void require(bool condition) { ++checks; if (!condition) throw std::runtime_error("contract check failed"); }

void test_apply_and_undo_preserve_document_edges() {
    const auto capture_token = make_token(1);
    const auto undo_token = make_token(33);
    std::vector<std::pair<document_snapshot, document_snapshot>> changes;
    document value([&] { static int count = 0; return count++ == 0 ? capture_token : undo_token; });
    require(value.user_state(L"abcSELECTxyz", 3, 9));
    auto captured = value.execute(request(operation::capture, 1), [&](const auto&, const auto&) { return true; });
    require(captured.result == status::captured && captured.authority == capture_token && *decode_text(captured.payload) == L"SELECT");
    auto applied = value.execute(request(operation::apply, 2, capture_token, text("EDIT")),
        [&](const auto& before, const auto& after) { changes.emplace_back(before, after); return true; });
    require(applied.result == status::applied && applied.authority == undo_token && value.snapshot().text == L"abcEDITxyz");
    require(value.execute(request(operation::apply, 4, capture_token, text("EDIT")),
        [](const auto&, const auto&) { return true; }).result == status::stale);
    auto undone = value.execute(request(operation::undo, 3, undo_token),
        [&](const auto& before, const auto& after) { changes.emplace_back(before, after); return true; });
    require(undone.result == status::undone && zero(undone.authority) && value.snapshot().text == L"abcSELECTxyz");
    require(value.execute(request(operation::undo, 5, undo_token),
        [](const auto&, const auto&) { return true; }).result == status::stale);
    require(changes.size() == 2 && changes[0].first.text == L"abcSELECTxyz" && changes[0].second.text == L"abcEDITxyz");
}

void test_authorities_are_single_use_and_revoke_on_state_change() {
    const auto first = make_token(1);
    const auto second = make_token(17);
    const auto third = make_token(33);
    document value([&] { static int count = 0; const auto index = count++; return index == 0 ? first : index == 1 ? second : third; });
    require(value.user_state(L"abcdef", 1, 3));
    auto captured = value.execute(request(operation::capture, 1), [](const auto&, const auto&) { return true; });
    require(captured.result == status::captured);
    require(value.user_state(L"abcdef", 2, 4));
    auto stale = value.execute(request(operation::apply, 2, captured.authority, text("X")), [](const auto&, const auto&) { return true; });
    require(stale.result == status::stale);

    auto recaptured = value.execute(request(operation::capture, 3), [](const auto&, const auto&) { return true; });
    require(recaptured.result == status::captured && recaptured.authority == second);
    auto duplicate = value.execute(request(operation::capture, 4), [&](const auto&, const auto&) { return true; });
    require(duplicate.result == status::captured && duplicate.authority != recaptured.authority);
    require(value.execute(request(operation::apply, 5, recaptured.authority, text("Y")), [](const auto&, const auto&) { return true; }).result == status::stale);

    require(value.execute(request(operation::revoke, 6), [](const auto&, const auto&) { return true; }).result == status::revoked);
    require(value.execute(request(operation::apply, 7, duplicate.authority, text("Z")), [](const auto&, const auto&) { return true; }).result == status::stale);

    document aba([&] { static int count = 0; return count++ == 0 ? first : second; });
    require(aba.user_state(L"abcdef", 1, 3));
    auto aba_capture = aba.execute(request(operation::capture, 8), [](const auto&, const auto&) { return true; });
    auto aba_apply = aba.execute(request(operation::apply, 9, aba_capture.authority, text("Q")), [](const auto&, const auto&) { return true; });
    require(aba_apply.result == status::applied);
    require(aba.user_state(L"abcdef", 2, 4));
    require(aba.user_state(L"abcdef", 1, 3));
    require(aba.execute(request(operation::undo, 10, aba_apply.authority), [](const auto&, const auto&) { return true; }).result == status::stale);
}

void test_bad_candidates_limits_and_unknown_outcomes_are_one_use() {
    const auto token_value = make_token(2);
    auto make_document = [&] {
        document value([&] { return token_value; });
        require(value.user_state(L"abcdef", 1, 3));
        auto capture = value.execute(request(operation::capture, 1), [](const auto&, const auto&) { return true; });
        require(capture.result == status::captured);
        return std::pair<document, token>{std::move(value), capture.authority};
    };
    {
        auto [value, authority] = make_document();
        require(value.execute(request(operation::apply, 2, authority, {}), [](const auto&, const auto&) { return true; }).result == status::invalid);
    }
    {
        auto [value, authority] = make_document();
        require(value.execute(request(operation::apply, 2, authority, {0xc3, 0x28}), [](const auto&, const auto&) { return true; }).result == status::invalid);
    }
    {
        auto [value, authority] = make_document();
        require(value.execute(request(operation::apply, 2, authority, bytes(16'385, 'x')), [](const auto&, const auto&) { return true; }).result == status::invalid);
    }
    {
        document value([&] { return token_value; });
        const std::wstring invalid{L'a', static_cast<wchar_t>(0xd800), L'b'};
        require(value.user_state(invalid, 1, 1) == false);
        require(value.snapshot().revision == 2);
    }
    {
        auto [value, authority] = make_document();
        auto unknown = value.execute(request(operation::apply, 2, authority, text("X")), [](const auto&, const auto&) { return false; });
        require(unknown.result == status::unknown);
        require(value.execute(request(operation::apply, 3, authority, text("X")), [](const auto&, const auto&) { return true; }).result == status::stale);
    }
}

void test_close_clears_and_wire_rejects_malformed_requests() {
    const auto authority = make_token(5);
    document value([&] { return authority; });
    require(value.user_state(L"abcdef", 1, 3));
    auto captured = value.execute(request(operation::capture, 1), [](const auto&, const auto&) { return true; });
    require(captured.result == status::captured);
    require(value.execute(request(operation::close, 2), [](const auto&, const auto&) { return true; }).result == status::closed);
    require(value.snapshot().text.empty());
    require(value.execute(request(operation::apply, 3, captured.authority, text("x")), [](const auto&, const auto&) { return true; }).result == status::stale);

    const auto valid = body(request(operation::capture, 1));
    auto bad = valid;
    bad[0] = 0;
    require(!decode_request(bad));
    bad = valid; bad[18] = 1; require(!decode_request(bad));
    bad = valid; bad[6] = 0xff; bad[7] = 0xff; require(!decode_request(bad));
    bad = valid; bad[36] = 1; require(!decode_request(bad));
    bad = valid; bad[16] = 1; require(!decode_request(bad));
    bad = body(request(operation::apply, 1, authority, text("x")));
    for (std::size_t index = 20; index < 36; ++index) bad[index] = 0;
    require(!decode_request(bad));
}
}

int main() {
    try {
        test_apply_and_undo_preserve_document_edges();
        test_authorities_are_single_use_and_revoke_on_state_change();
        test_bad_candidates_limits_and_unknown_outcomes_are_one_use();
        test_close_clears_and_wire_rejects_malformed_requests();
        std::cout << "voice_edit_target_contract_tests: " << checks << " checks\n";
        return 0;
    } catch (...) {
        std::cout << "voice_edit_target_contract_tests: failed after " << checks << " checks\n";
        return 1;
    }
}
