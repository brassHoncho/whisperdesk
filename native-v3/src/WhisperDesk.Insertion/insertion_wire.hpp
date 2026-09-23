#pragma once
#include "insertion_context.hpp"
#include "expected_target.hpp"
#include <optional>
#include <algorithm>
#include <array>
#include <bit>
#include <cstdint>
#include <functional>
#include <span>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>

namespace whisperdesk::insertion {

struct protocol_error final : std::runtime_error { protocol_error() : std::runtime_error("insertion protocol validation failed") {} };
template<class F> bool throws_protocol(F&& action) { try { action(); return false; } catch (const protocol_error&) { return true; } }

struct uuid {
    std::array<std::uint8_t, 16> bytes{};
    bool empty() const noexcept { return std::ranges::all_of(bytes, [](auto value) { return value == 0; }); }
    static uuid parse(std::string_view text) {
        if (text.size() != 36 || text[8] != '-' || text[13] != '-' || text[18] != '-' || text[23] != '-') throw protocol_error{};
        uuid result{}; std::size_t output = 0;
        auto nibble = [](char value) -> std::uint8_t {
            if (value >= '0' && value <= '9') return static_cast<std::uint8_t>(value - '0');
            if (value >= 'a' && value <= 'f') return static_cast<std::uint8_t>(value - 'a' + 10);
            throw protocol_error{};
        };
        for (std::size_t index = 0; index < text.size();) {
            if (text[index] == '-') { ++index; continue; }
            if (index + 1 >= text.size() || output >= result.bytes.size()) throw protocol_error{};
            result.bytes[output++] = static_cast<std::uint8_t>((nibble(text[index]) << 4) | nibble(text[index + 1])); index += 2;
        }
        if (output != result.bytes.size()) throw protocol_error{};
        return result;
    }
    friend bool operator==(const uuid&, const uuid&) = default;
};

enum class message_kind : std::uint16_t {
    hello=0x0001, hello_ack=0x8001, capture=0x0002, capture_reply=0x8002,
    prepare=0x0003, prepare_reply=0x8003, dispatch=0x0004, dispatch_reply=0x8004,
    observe=0x0005, observe_reply=0x8005, cancel=0x0006, cancel_ack=0x8006,
    shutdown=0x0007, bye=0x8007, context=0x0008, context_reply=0x8008
};

struct frame {
    message_kind kind{}; uuid operation{}; std::int64_t generation{}; uuid request{};
    uuid epoch{}; std::uint32_t remaining_budget_ms{}; std::vector<std::uint8_t> body{};
    friend bool operator==(const frame&, const frame&) = default;
};

inline constexpr std::uint32_t maximum_frame_bytes=32768, maximum_utf16_units=4096, maximum_events=8192, target_lease_ms=1800000;
inline constexpr std::uint16_t protocol_version=2, facts_revision=1, rules_revision=1;
inline constexpr std::uint32_t finite_context_capability=0x00000008;
inline constexpr std::uint32_t base_candidate_capabilities=0x00000003|finite_context_capability;
inline constexpr std::uint32_t exact_span_observation_capability=0x00000004;
inline constexpr std::uint32_t candidate_capabilities=base_candidate_capabilities|exact_span_observation_capability;
inline constexpr std::uint32_t target_addressed_edit_capability=0x00000010;
inline constexpr std::uint32_t targeted_candidate_capabilities=0x0000001d;
inline constexpr std::uint32_t expected_target_capture_capability=0x00000020;
inline constexpr std::uint32_t expected_target_capabilities=targeted_candidate_capabilities|expected_target_capture_capability;
inline constexpr std::uint32_t automatic_editable_field_capability=0x00000040;
inline constexpr std::uint32_t automatic_editable_capabilities=0x0000007f;
inline bool valid_candidate_capabilities(std::uint32_t value) noexcept{return value==base_candidate_capabilities||value==candidate_capabilities||value==targeted_candidate_capabilities||value==expected_target_capabilities||value==automatic_editable_capabilities;}

struct context_request_payload { uuid target{}; uuid snapshot{}; insertion_context::policy_snapshot policy{}; };
struct context_success_payload {
    uuid evidence{}; uuid snapshot{}; std::uint16_t rules_revision{};
    insertion_context::policy_selection policy{}; insertion_context::context_facts facts{};
};

inline void write_u16(std::span<std::uint8_t> out, std::uint16_t value) { out[0]=static_cast<std::uint8_t>(value); out[1]=static_cast<std::uint8_t>(value>>8); }
inline void write_u32(std::span<std::uint8_t> out, std::uint32_t value) { for (int i=0;i<4;++i) out[static_cast<std::size_t>(i)]=static_cast<std::uint8_t>(value>>(i*8)); }
inline void write_i64(std::span<std::uint8_t> out, std::int64_t value) { const auto bits=std::bit_cast<std::uint64_t>(value); for(int i=0;i<8;++i) out[static_cast<std::size_t>(i)]=static_cast<std::uint8_t>(bits>>(i*8)); }
inline std::uint16_t read_u16(std::span<const std::uint8_t> in) { if(in.size()<2) throw protocol_error{}; return static_cast<std::uint16_t>(in[0]|(static_cast<std::uint16_t>(in[1])<<8)); }
inline std::uint32_t read_u32(std::span<const std::uint8_t> in) { if(in.size()<4) throw protocol_error{}; std::uint32_t result=0; for(int i=0;i<4;++i) result|=static_cast<std::uint32_t>(in[static_cast<std::size_t>(i)])<<(i*8); return result; }
inline std::int64_t read_i64(std::span<const std::uint8_t> in) { if(in.size()<8) throw protocol_error{}; std::uint64_t result=0; for(int i=0;i<8;++i) result|=static_cast<std::uint64_t>(in[static_cast<std::size_t>(i)])<<(i*8); if((result>>63)!=0) throw protocol_error{}; return static_cast<std::int64_t>(result); }
inline uuid read_uuid(std::span<const std::uint8_t> in) { if(in.size()<16) throw protocol_error{}; uuid value{}; std::ranges::copy(in.first(16), value.bytes.begin()); return value; }
inline void write_uuid(std::span<std::uint8_t> out, const uuid& value) { if(out.size()<16) throw protocol_error{}; std::ranges::copy(value.bytes, out.begin()); }

inline std::uint64_t read_u64(std::span<const std::uint8_t> in) {
    if(in.size()<8)throw protocol_error{};
    std::uint64_t result=0;
    for(int i=0;i<8;++i)result|=static_cast<std::uint64_t>(in[static_cast<std::size_t>(i)])<<(i*8);
    return result;
}
inline std::optional<expected_target_identity> parse_capture_body(std::span<const std::uint8_t> body) {
    if(body.empty())return std::nullopt;
    if(body.size()!=33||body[0]!=1)throw protocol_error{};
    expected_target_identity value{read_u64(body.subspan(1)),read_u64(body.subspan(9)),
        read_u32(body.subspan(17)),read_u64(body.subspan(21)),read_u32(body.subspan(29))};
    if(!value.valid())throw protocol_error{};
    return value;
}
inline void validate_capture_negotiation(std::uint32_t capabilities, std::span<const std::uint8_t> body) {
    if(!valid_candidate_capabilities(capabilities))throw protocol_error{};
    const auto expected=parse_capture_body(body);
    if(capabilities!=automatic_editable_capabilities && expected.has_value()!=(capabilities==expected_target_capabilities))throw protocol_error{};
}

inline void validate_following_length(std::uint32_t length) { if(length<68 || length>32764) throw protocol_error{}; }
inline bool known_kind(message_kind kind) {
    switch(kind) { case message_kind::hello: case message_kind::hello_ack: case message_kind::capture: case message_kind::capture_reply:
    case message_kind::prepare: case message_kind::prepare_reply: case message_kind::dispatch: case message_kind::dispatch_reply:
    case message_kind::observe: case message_kind::observe_reply: case message_kind::cancel: case message_kind::cancel_ack:
    case message_kind::shutdown: case message_kind::bye: case message_kind::context: case message_kind::context_reply: return true; default: return false; }
}

inline bool valid_policy_consistency(const insertion_context::policy_selection& value) noexcept {
    using namespace insertion_context;
    switch(value.exact_text) {
        case exact_text_reason::none:return value.category!=cleanup_category::unknown&&value.category!=cleanup_category::terminal&&value.category!=cleanup_category::ide&&value.mode==(value.category==cleanup_category::ai_assistant?cleanup_mode::prompt_writing:cleanup_mode::dictation);
        case exact_text_reason::global_disabled:return value.matched_slot==0&&value.category==cleanup_category::unknown&&value.mode==cleanup_mode::dictation;
        case exact_text_reason::app_disabled:return value.matched_slot!=0&&value.category==cleanup_category::unknown&&value.mode==cleanup_mode::dictation;
        case exact_text_reason::classification_unknown:return value.category==cleanup_category::unknown&&value.mode==cleanup_mode::dictation;
        case exact_text_reason::terminal:return value.category==cleanup_category::terminal&&value.mode==cleanup_mode::dictation;
        case exact_text_reason::ide:return value.category==cleanup_category::ide&&value.mode==cleanup_mode::dictation;
        case exact_text_reason::mixed_editor:return value.category==cleanup_category::ai_assistant&&value.mode==cleanup_mode::prompt_writing;
        default:return false;
    }
}

inline context_request_payload parse_context_request_body(std::span<const std::uint8_t> body) {
    if(body.size()<37)throw protocol_error{};context_request_payload result{};result.target=read_uuid(body);result.snapshot=read_uuid(body.subspan(16));
    if(result.target.empty()||result.snapshot.empty()||read_u16(body.subspan(32))!=rules_revision||body[34]>1)throw protocol_error{};
    result.policy.rules_revision=rules_revision;result.policy.enabled=body[34]!=0;const auto count=read_u16(body.subspan(35));if(count>64)throw protocol_error{};std::size_t offset=37;
    try { for(std::size_t index=0;index<count;++index){if(offset>body.size()||body.size()-offset<5)throw protocol_error{};const auto slot=read_u16(body.subspan(offset));const auto flags=body[offset+2];const auto units=read_u16(body.subspan(offset+3));if(units==0||units>128||offset+5u+2u*units>body.size())throw protocol_error{};std::u16string name;name.reserve(units);for(std::size_t unit=0;unit<units;++unit)name.push_back(static_cast<char16_t>(read_u16(body.subspan(offset+5+2*unit))));result.policy.entries.push_back({slot,std::move(name),flags});offset+=5u+2u*units;} insertion_context::validate_policy_snapshot(result.policy); }
    catch(const std::invalid_argument&){throw protocol_error{};} if(offset!=body.size())throw protocol_error{};return result;
}

inline context_success_payload parse_context_success_body(std::span<const std::uint8_t> body) {
    using namespace insertion_context;if(body.size()!=43||body[0]!=0)throw protocol_error{};context_success_payload result{};result.evidence=read_uuid(body.subspan(1));result.snapshot=read_uuid(body.subspan(17));result.rules_revision=read_u16(body.subspan(33));
    result.policy={static_cast<cleanup_category>(body[35]),static_cast<cleanup_mode>(body[36]),static_cast<exact_text_reason>(body[37]),read_u16(body.subspan(41))};result.facts={static_cast<sentence_boundary>(body[38]),static_cast<separator_boundary>(body[39]),static_cast<separator_boundary>(body[40])};
    const auto finite=[](auto value,auto maximum){return static_cast<unsigned>(value)<=static_cast<unsigned>(maximum);};if(result.evidence.empty()||result.snapshot.empty()||result.rules_revision!=rules_revision||!finite(result.policy.category,cleanup_category::ai_assistant)||!finite(result.policy.mode,cleanup_mode::prompt_writing)||!finite(result.policy.exact_text,exact_text_reason::classification_unknown)||!finite(result.facts.sentence,sentence_boundary::continuation)||!finite(result.facts.leading,separator_boundary::permit)||!finite(result.facts.trailing,separator_boundary::permit)||result.policy.matched_slot>64||!valid_policy_consistency(result.policy))throw protocol_error{};
    if(result.policy.exact_text!=exact_text_reason::none&&(result.facts.sentence!=sentence_boundary::unknown||result.facts.leading!=separator_boundary::unknown||result.facts.trailing!=separator_boundary::unknown))throw protocol_error{};return result;
}

inline void validate_unicode_text(std::u16string_view text) {
    if(text.empty() || text.size()>maximum_utf16_units) throw protocol_error{};
    for(std::size_t i=0;i<text.size();++i) {
        const auto unit=static_cast<std::uint16_t>(text[i]);
        if(unit>=0xd800 && unit<=0xdbff) { if(++i>=text.size()) throw protocol_error{}; const auto low=static_cast<std::uint16_t>(text[i]); if(low<0xdc00 || low>0xdfff) throw protocol_error{}; continue; }
        if((unit>=0xdc00 && unit<=0xdfff) || unit<=0x001f || (unit>=0x007f && unit<=0x009f) || unit==0x2028 || unit==0x2029) throw protocol_error{};
    }
}

inline void validate_frame(const frame& value) {
    if(!known_kind(value.kind) || value.request.empty() || value.generation<0) throw protocol_error{};
    const auto request_control=[&](bool empty_epoch,std::uint32_t cap){ if(!value.operation.empty() || value.generation!=0 || value.epoch.empty()!=empty_epoch || value.remaining_budget_ms==0 || value.remaining_budget_ms>cap) throw protocol_error{}; };
    const auto reply_control=[&](bool empty_epoch){ if(!value.operation.empty() || value.generation!=0 || value.epoch.empty()!=empty_epoch || value.remaining_budget_ms!=0) throw protocol_error{}; };
    const auto ordinary=[&](bool reply,std::uint32_t cap){ if(value.operation.empty() || value.generation<=0 || value.epoch.empty() || (reply ? value.remaining_budget_ms!=0 : value.remaining_budget_ms==0 || value.remaining_budget_ms>cap)) throw protocol_error{}; };
    switch(value.kind) {
        case message_kind::hello: {
            request_control(true,5000); if(value.body.size()<9||(read_u32(value.body)!=candidate_capabilities&&read_u32(value.body)!=targeted_candidate_capabilities&&read_u32(value.body)!=expected_target_capabilities&&read_u32(value.body)!=automatic_editable_capabilities)||read_u16(std::span(value.body).subspan(4))!=facts_revision||read_u16(std::span(value.body).subspan(6))!=rules_revision||value.body[8]>8||value.body.size()!=9u+2u*value.body[8])throw protocol_error{};
            std::array<bool,256> seen{}; for(std::size_t i=0;i<value.body[8];++i){const auto key=read_u16(std::span(value.body).subspan(9+2*i)); if(key==0 || key>255 || seen[key]) throw protocol_error{}; seen[key]=true;} break;
        }
        case message_kind::hello_ack: reply_control(false); if(value.body.size()!=24 || !valid_candidate_capabilities(read_u32(value.body)) || read_u32(std::span(value.body).subspan(4))!=maximum_frame_bytes || read_u32(std::span(value.body).subspan(8))!=maximum_utf16_units || read_u32(std::span(value.body).subspan(12))!=maximum_events || read_u32(std::span(value.body).subspan(16))!=target_lease_ms||read_u16(std::span(value.body).subspan(20))!=facts_revision||read_u16(std::span(value.body).subspan(22))!=rules_revision) throw protocol_error{}; break;
        case message_kind::shutdown: request_control(false,250); if(!value.body.empty()) throw protocol_error{}; break;
        case message_kind::bye: reply_control(false); if(!value.body.empty()) throw protocol_error{}; break;
        case message_kind::cancel: ordinary(false,250); if(value.body.size()!=16 || read_uuid(value.body).empty()) throw protocol_error{}; break;
        case message_kind::cancel_ack: ordinary(true,0); if(!value.body.empty()) throw protocol_error{}; break;
        case message_kind::capture: ordinary(false,1000); (void)parse_capture_body(value.body); break;
        case message_kind::context:ordinary(false,1000);(void)parse_context_request_body(value.body);break;
        case message_kind::prepare: case message_kind::dispatch: {
            ordinary(false,1000); if(value.body.size()<22 || read_uuid(value.body).empty()) throw protocol_error{}; const auto count=read_u32(std::span(value.body).subspan(16)); if(count==0 || count>maximum_utf16_units || value.body.size()!=20u+2u*count) throw protocol_error{};
            std::u16string text; text.reserve(count); for(std::size_t i=0;i<count;++i) text.push_back(static_cast<char16_t>(read_u16(std::span(value.body).subspan(20+2*i)))); validate_unicode_text(text); break;
        }
        case message_kind::observe: ordinary(false,2000); if(value.body.size()!=16 || read_uuid(value.body).empty()) throw protocol_error{}; break;
        case message_kind::capture_reply: case message_kind::prepare_reply:
            ordinary(true,0); if(value.body.size()==17 && value.body[0]==0 && !read_uuid(std::span(value.body).subspan(1)).empty()) break; if(value.body.size()==3 && value.body[0]==1 && read_u16(std::span(value.body).subspan(1))<=12) break; throw protocol_error{};
        case message_kind::context_reply:ordinary(true,0);if(value.body.size()==3&&value.body[0]==1&&read_u16(std::span(value.body).subspan(1))<=12)break;(void)parse_context_success_body(value.body);break;
        case message_kind::dispatch_reply:
            ordinary(true,0); if(value.body.size()==1 && value.body[0]==2) break; if(value.body.size()==3 && value.body[0]==0 && read_u16(std::span(value.body).subspan(1))<=12) break; if(value.body.size()==5 && value.body[0]==1 && read_u32(std::span(value.body).subspan(1))<=maximum_events) break; throw protocol_error{};
        case message_kind::observe_reply:
            ordinary(true,0); if(value.body.size()==1 && value.body[0]==0) break; if(value.body.size()==3 && value.body[0]==1 && read_u16(std::span(value.body).subspan(1))<=12) break; throw protocol_error{};
        default: throw protocol_error{};
    }
}

inline std::vector<std::uint8_t> encode(const frame& value) {
    validate_frame(value); const auto total=72u+value.body.size(); if(total>maximum_frame_bytes) throw protocol_error{};
    std::vector<std::uint8_t> out(total); write_u32(out,static_cast<std::uint32_t>(total-4)); out[4]='W';out[5]='D';out[6]='I';out[7]='1'; write_u16(std::span(out).subspan(8),protocol_version); write_u16(std::span(out).subspan(10),static_cast<std::uint16_t>(value.kind)); write_uuid(std::span(out).subspan(12),value.operation); write_i64(std::span(out).subspan(28),value.generation); write_uuid(std::span(out).subspan(36),value.request); write_uuid(std::span(out).subspan(52),value.epoch); write_u32(std::span(out).subspan(68),value.remaining_budget_ms); std::ranges::copy(value.body,std::next(out.begin(),72)); return out;
}

inline frame parse(std::span<const std::uint8_t> bytes) {
    if(bytes.size()<72) throw protocol_error{}; const auto following=read_u32(bytes); validate_following_length(following); if(bytes.size()!=following+4 || !std::ranges::equal(bytes.subspan(4,4),std::array<std::uint8_t,4>{'W','D','I','1'}) || read_u16(bytes.subspan(8))!=protocol_version) throw protocol_error{};
    frame result{}; result.kind=static_cast<message_kind>(read_u16(bytes.subspan(10))); result.operation=read_uuid(bytes.subspan(12)); result.generation=read_i64(bytes.subspan(28)); result.request=read_uuid(bytes.subspan(36)); result.epoch=read_uuid(bytes.subspan(52)); result.remaining_budget_ms=read_u32(bytes.subspan(68)); result.body.assign(bytes.begin()+72,bytes.end()); validate_frame(result); return result;
}

inline std::string hex(std::span<const std::uint8_t> bytes) { static constexpr char chars[]="0123456789abcdef"; std::string result; result.reserve(bytes.size()*2); for(auto value:bytes){result.push_back(chars[value>>4]);result.push_back(chars[value&15]);} return result; }
inline std::vector<std::uint8_t> token_body(const uuid& value) { if(value.empty()) throw protocol_error{}; return {value.bytes.begin(),value.bytes.end()}; }
inline std::vector<std::uint8_t> refusal_body(std::uint16_t reason) { if(reason>12) throw protocol_error{}; std::vector<std::uint8_t> body(3); body[0]=1; write_u16(std::span(body).subspan(1),reason); return body; }
inline std::vector<std::uint8_t> no_input_body(std::uint16_t reason) { if(reason>12) throw protocol_error{}; std::vector<std::uint8_t> body(3); body[0]=0; write_u16(std::span(body).subspan(1),reason); return body; }
inline std::vector<std::uint8_t> submission_count_body(std::uint32_t count) { if(count>maximum_events)throw protocol_error{};std::vector<std::uint8_t> body(5);body[0]=1;write_u32(std::span(body).subspan(1),count);return body; }
inline std::vector<std::uint8_t> token_reply_body(const uuid& value) { auto body=token_body(value); body.insert(body.begin(),0); return body; }
inline std::vector<std::uint8_t> text_body(const uuid& token,std::u16string_view text) { validate_unicode_text(text); std::vector<std::uint8_t> body(20+2*text.size()); write_uuid(body,token); write_u32(std::span(body).subspan(16),static_cast<std::uint32_t>(text.size())); for(std::size_t i=0;i<text.size();++i) write_u16(std::span(body).subspan(20+2*i),static_cast<std::uint16_t>(text[i])); return body; }
inline std::vector<std::uint8_t> hello_body(std::span<const std::uint16_t> keys,std::uint32_t capabilities=candidate_capabilities){if(capabilities!=candidate_capabilities&&capabilities!=targeted_candidate_capabilities&&capabilities!=expected_target_capabilities&&capabilities!=automatic_editable_capabilities)throw protocol_error{};std::vector<std::uint8_t> body(9+2*keys.size());write_u32(body,capabilities);write_u16(std::span(body).subspan(4),facts_revision);write_u16(std::span(body).subspan(6),rules_revision);body[8]=static_cast<std::uint8_t>(keys.size());for(std::size_t i=0;i<keys.size();++i)write_u16(std::span(body).subspan(9+2*i),keys[i]);return body;}
inline std::vector<std::uint8_t> hello_ack_body(std::uint32_t capabilities){std::vector<std::uint8_t> body(24);write_u32(body,capabilities);write_u32(std::span(body).subspan(4),maximum_frame_bytes);write_u32(std::span(body).subspan(8),maximum_utf16_units);write_u32(std::span(body).subspan(12),maximum_events);write_u32(std::span(body).subspan(16),target_lease_ms);write_u16(std::span(body).subspan(20),facts_revision);write_u16(std::span(body).subspan(22),rules_revision);return body;}
inline std::vector<std::uint16_t> hello_keys(const frame& hello){if(hello.kind!=message_kind::hello)throw protocol_error{};std::vector<std::uint16_t> keys;keys.reserve(hello.body[8]);for(std::size_t i=0;i<hello.body[8];++i)keys.push_back(read_u16(std::span(hello.body).subspan(9+2*i)));return keys;}
inline std::vector<std::uint8_t> context_success_body(const uuid& evidence,const uuid& snapshot,const insertion_context::preparation_result& result){if(evidence.empty()||snapshot.empty()||!valid_policy_consistency(result.policy))throw protocol_error{};if(result.policy.exact_text!=insertion_context::exact_text_reason::none&&(result.facts.sentence!=insertion_context::sentence_boundary::unknown||result.facts.leading!=insertion_context::separator_boundary::unknown||result.facts.trailing!=insertion_context::separator_boundary::unknown))throw protocol_error{};std::vector<std::uint8_t> body(43);body[0]=0;write_uuid(std::span(body).subspan(1),evidence);write_uuid(std::span(body).subspan(17),snapshot);write_u16(std::span(body).subspan(33),rules_revision);body[35]=static_cast<std::uint8_t>(result.policy.category);body[36]=static_cast<std::uint8_t>(result.policy.mode);body[37]=static_cast<std::uint8_t>(result.policy.exact_text);body[38]=static_cast<std::uint8_t>(result.facts.sentence);body[39]=static_cast<std::uint8_t>(result.facts.leading);body[40]=static_cast<std::uint8_t>(result.facts.trailing);write_u16(std::span(body).subspan(41),result.policy.matched_slot);(void)parse_context_success_body(body);return body;}

}
