#include "../src/WhisperDesk.Insertion/insertion_wire.hpp"
#include <json.hpp>
#include <array>
#include <cassert>
#include <cstdint>
#include <fstream>
#include <string>
#include <vector>

namespace {
std::vector<std::uint8_t> unhex(const std::string& value) {
    if ((value.size() & 1U) != 0U) throw std::runtime_error("odd hex");
    std::vector<std::uint8_t> result(value.size() / 2U);
    const auto nibble = [](const char unit) -> std::uint8_t {
        if (unit >= '0' && unit <= '9') return static_cast<std::uint8_t>(unit - '0');
        if (unit >= 'a' && unit <= 'f') return static_cast<std::uint8_t>(unit - 'a' + 10);
        throw std::runtime_error("invalid hex");
    };
    for (std::size_t index = 0; index < result.size(); ++index)
        result[index] = static_cast<std::uint8_t>((nibble(value[index * 2U]) << 4U) | nibble(value[index * 2U + 1U]));
    return result;
}
}

int main(int argc, char** argv) {
    using namespace whisperdesk::insertion;
    if (argc != 2) return 2;
    std::ifstream input(argv[1]);
    if (!input) return 3;
    const auto vectors = nlohmann::json::parse(input);

    frame value{};
    value.kind = message_kind::capture;
    value.operation = uuid::parse(vectors.at("operation").get<std::string>());
    value.generation = 1;
    value.request = uuid::parse(vectors.at("request").get<std::string>());
    value.epoch = uuid::parse(vectors.at("epoch").get<std::string>());
    value.remaining_budget_ms = 1000;
    const auto bytes = encode(value);
    assert(bytes == unhex(vectors.at("capture_frame_hex").get<std::string>()));
    assert(parse(bytes) == value);
    auto expected_capture=value;
    expected_capture.body=unhex(vectors.at("expected_capture_body_hex").get<std::string>());
    assert(parse(encode(expected_capture))==expected_capture);
    const auto expected=parse_capture_body(expected_capture.body);
    assert(expected&&expected->top_window==0x0102030405060708&&expected->focused_window==0x1112131415161718&&
        expected->process_id==0x21222324&&expected->process_creation_time==0x3132333435363738&&expected->gui_thread_id==0x41424344);
    validate_capture_negotiation(expected_target_capabilities,expected_capture.body);
    validate_capture_negotiation(targeted_candidate_capabilities,{});
    assert(throws_protocol([&]{validate_capture_negotiation(targeted_candidate_capabilities,expected_capture.body);}));
    assert(throws_protocol([&]{validate_capture_negotiation(candidate_capabilities,expected_capture.body);}));
    assert(throws_protocol([&]{validate_capture_negotiation(expected_target_capabilities,{});}));
    for(const auto [offset,length]:std::array<std::pair<int,int>,5>{{{1,8},{9,8},{17,4},{21,8},{29,4}}}) {
        auto invalid=expected_capture;
        std::fill_n(invalid.body.begin()+offset,length,std::uint8_t{0});
        assert(throws_protocol([&]{(void)encode(invalid);}));
    }
    for(const int length:{1,32,34}) {
        auto invalid=expected_capture;invalid.body.resize(length);
        assert(throws_protocol([&]{(void)encode(invalid);}));
    }
    auto invalid_tag=expected_capture;invalid_tag.body[0]=2;
    assert(throws_protocol([&]{(void)encode(invalid_tag);}));
    auto expected_hello=frame{message_kind::hello,{},0,value.request,{},1000,hello_body({},expected_target_capabilities)};
    assert(parse(encode(expected_hello))==expected_hello);
    auto expected_ack=frame{message_kind::hello_ack,{},0,value.request,value.epoch,0,hello_ack_body(expected_target_capabilities)};
    assert(parse(encode(expected_ack))==expected_ack);
    assert(throws_protocol([&] { (void)parse(unhex(vectors.at("v1_capture_frame_hex").get<std::string>())); }));

    const std::array<std::uint16_t, 2> keys{17, 240};
    assert(hello_body(keys) == unhex(vectors.at("hello_body_hex").get<std::string>()));
    assert(hello_ack_body(candidate_capabilities) == unhex(vectors.at("hello_ack_body_hex").get<std::string>()));
    assert(valid_candidate_capabilities(0xb));
    assert(valid_candidate_capabilities(0xf));
    assert(!valid_candidate_capabilities(0x7));
    assert(!valid_candidate_capabilities(0x1f));
    assert(valid_candidate_capabilities(targeted_candidate_capabilities));
    assert(valid_candidate_capabilities(automatic_editable_capabilities));
    frame automatic_hello{message_kind::hello,{},0,value.request,{},1000,hello_body(keys,automatic_editable_capabilities)};
    assert(parse(encode(automatic_hello))==automatic_hello);
    frame automatic_ack{message_kind::hello_ack,{},0,value.request,value.epoch,0,hello_ack_body(automatic_editable_capabilities)};
    assert(parse(encode(automatic_ack))==automatic_ack);
    validate_capture_negotiation(automatic_editable_capabilities,{});
    assert(throws_protocol([&]{validate_capture_negotiation(automatic_editable_capabilities,std::vector<std::uint8_t>{1});}));
    frame targeted_hello{message_kind::hello,{},0,value.request,{},1000,hello_body(keys,targeted_candidate_capabilities)};
    assert(parse(encode(targeted_hello))==targeted_hello);
    assert(hello_keys(targeted_hello)==std::vector<std::uint16_t>(keys.begin(),keys.end()));
    frame targeted_ack{message_kind::hello_ack,{},0,value.request,value.epoch,0,hello_ack_body(targeted_candidate_capabilities)};
    assert(parse(encode(targeted_ack))==targeted_ack);
    auto unsupported_hello=targeted_hello;write_u32(unsupported_hello.body,0x1f);
    assert(throws_protocol([&]{(void)encode(unsupported_hello);}));
    frame targeted_receipt{message_kind::dispatch_reply,value.operation,1,value.request,value.epoch,0,{2}};
    assert(parse(encode(targeted_receipt))==targeted_receipt);
    for(const std::vector<std::uint8_t> malformed: {std::vector<std::uint8_t>{2,0},std::vector<std::uint8_t>{2,0,0,0,0},std::vector<std::uint8_t>{3}}){
        auto invalid_receipt=targeted_receipt;invalid_receipt.body=malformed;
        assert(throws_protocol([&]{(void)encode(invalid_receipt);}));
    }

    frame request{message_kind::context, value.operation, 1, value.request, value.epoch, 1000,
        unhex(vectors.at("context_request_body_hex").get<std::string>())};
    assert(parse(encode(request)) == request);
    const auto decoded_request = parse_context_request_body(request.body);
    assert(decoded_request.target == uuid::parse(vectors.at("target").get<std::string>()));
    assert(decoded_request.snapshot == uuid::parse(vectors.at("snapshot").get<std::string>()));
    assert(decoded_request.policy.entries.size() == 1U && decoded_request.policy.entries[0].process_basename == u"outlook.exe");

    frame response{message_kind::context_reply, value.operation, 1, value.request, value.epoch, 0,
        unhex(vectors.at("context_success_body_hex").get<std::string>())};
    assert(parse(encode(response)) == response);
    const auto decoded = parse_context_success_body(response.body);
    assert(decoded.evidence == uuid::parse(vectors.at("evidence").get<std::string>()));
    assert(decoded.snapshot == decoded_request.snapshot);
    assert(decoded.policy.category == whisperdesk::insertion_context::cleanup_category::email);
    assert(decoded.facts.sentence == whisperdesk::insertion_context::sentence_boundary::continuation);
    assert(decoded.facts.leading == whisperdesk::insertion_context::separator_boundary::permit);
    assert(decoded.facts.trailing == whisperdesk::insertion_context::separator_boundary::suppress);

    for (const auto& malformed : vectors.at("invalid_context_bodies_hex")) {
        auto invalid = response;
        invalid.body = unhex(malformed.get<std::string>());
        assert(throws_protocol([&] { (void)encode(invalid); }));
    }

    auto invalid = bytes;
    invalid[35] = 0x80;
    assert(throws_protocol([&] { (void)parse(invalid); }));
    invalid = bytes;
    invalid[4] = 'X';
    assert(throws_protocol([&] { (void)parse(invalid); }));
    assert(throws_protocol([] { validate_following_length(67); }));
    assert(throws_protocol([] { validate_following_length(32765); }));
    return 0;
}
