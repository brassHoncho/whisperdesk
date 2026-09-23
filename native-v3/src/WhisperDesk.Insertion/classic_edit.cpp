#include "classic_edit.hpp"
#include "uia_editable.hpp"
#include "insertion_session.hpp"
#include "insertion_wire.hpp"
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <imm.h>
#include <oleauto.h>
#include <uiautomation.h>
#include <algorithm>
#include <array>
#include <limits>
#include <vector>

namespace whisperdesk::insertion {

#if defined(WHISPERDESK_INSERTION_SYNTHETIC_TESTS) && defined(WHISPERDESK_INSERTION_ENGINEERING_PREVIEW)
#error Synthetic and live engineering preview build modes must remain separate.
#endif

#if defined(WHISPERDESK_INSERTION_SYNTHETIC_TESTS) || defined(WHISPERDESK_INSERTION_ENGINEERING_PREVIEW)
inline constexpr bool delivery_enabled=true;
#else
inline constexpr bool delivery_enabled=false;
#endif

std::vector<unicode_input_event> make_unicode_input_events(std::u16string_view text) {
    validate_unicode_text(text); std::vector<unicode_input_event> result; result.reserve(text.size()*2);
    for(const auto unit:text){result.push_back({static_cast<std::uint16_t>(unit),false});result.push_back({static_cast<std::uint16_t>(unit),true});} return result;
}

bool well_formed_guard_text(std::u16string_view text) noexcept {
    for(std::size_t index=0;index<text.size();++index){const auto unit=static_cast<std::uint16_t>(text[index]);if(unit>=0xd800&&unit<=0xdbff){if(++index>=text.size())return false;const auto low=static_cast<std::uint16_t>(text[index]);if(low<0xdc00||low>0xdfff)return false;}else if(unit>=0xdc00&&unit<=0xdfff)return false;}return true;
}
bool complete_bounded_guard_evidence(const bounded_guard_evidence& evidence) noexcept {
    return evidence.selection_mode_single&&evidence.left_clone_present&&evidence.right_clone_present&&!evidence.left_truncated&&!evidence.right_truncated&&well_formed_guard_text(evidence.left)&&well_formed_guard_text(evidence.right);
}
bool collect_strict_guard(operation_authority& authority,const identity_query& initial,const guard_query& guards,const identity_query& final,std::u16string& left,std::u16string& right){
    target_identity_snapshot before{},after{};if(!authority.is_open()||!initial(before)||!before.retained_element_same||!authority.is_open())return false;std::u16string candidate_left,candidate_right;if(!guards(candidate_left,candidate_right)||!authority.is_open())return false;if(!final(after)||!after.retained_element_same||before!=after||!authority.is_open())return false;left=std::move(candidate_left);right=std::move(candidate_right);return true;
}
bool collect_strict_observation(operation_authority& authority,const identity_query& initial,const observation_read_query& read,const identity_query& final,exact_span_evidence& evidence){
    target_identity_snapshot before{},after{};if(!authority.is_open()||!initial(before)||!before.retained_element_same||!authority.is_open())return false;exact_span_evidence candidate{};if(!read(candidate)||!authority.is_open())return false;if(!final(after)||!after.retained_element_same||before!=after||!authority.is_open())return false;evidence=std::move(candidate);return true;
}
bool validate_context_read_safety(operation_authority& authority,const context_safety_queries& queries){
    if(!queries.initial_target_protection||!queries.provider_origin||!queries.remaining_non_provider_safety||!queries.provider_composition||!queries.final_target_protection)return false;
    if(!authority.is_open()||!queries.initial_target_protection()||!authority.is_open())return false;
    if(!queries.provider_origin()||!authority.is_open())return false;
    if(!queries.remaining_non_provider_safety()||!authority.is_open())return false;
    if(queries.provider_composition()==context_composition_state::active||!authority.is_open())return false;
    return queries.final_target_protection()&&authority.is_open();
}

std::optional<context_probe_result> collect_bounded_context(
    const probe_snapshot& original,const insertion_context::policy_snapshot& snapshot,operation_authority& authority,
    const context_collector_queries& queries) {
    using namespace insertion_context;
    if(!queries.safety||!queries.guard_origin||!queries.guard_left_move||!queries.guard_left_text||!queries.guard_right_move||!queries.guard_right_text)return std::nullopt;
    const auto safe=[&](context_read_step step){return authority.is_open()&&queries.safety(step)&&authority.is_open();};
    const auto guard=[&](){
        if(!safe(context_read_step::guard_origin)||!queries.guard_origin()||!authority.is_open())return false;
        if(!safe(context_read_step::guard_left_move)||!queries.guard_left_move()||!authority.is_open())return false;
        if(!safe(context_read_step::guard_left_text))return false;const auto left=queries.guard_left_text();if(!left||!authority.is_open())return false;
        if(!safe(context_read_step::guard_right_move)||!queries.guard_right_move()||!authority.is_open())return false;
        if(!safe(context_read_step::guard_right_text))return false;const auto right=queries.guard_right_text();if(!right||!authority.is_open())return false;
        return *left==original.left_guard&&*right==original.right_guard;
    };
    const auto fence=[&](context_read_step step){return safe(step)&&guard()&&safe(step);};
    if(!fence(context_read_step::initial))return std::nullopt;
    classification_input classification{{evidence_status::unavailable,{}},{evidence_status::unavailable,{}}};
    context_probe_evidence evidence{};
    if(snapshot.enabled){
        if(!queries.process_image||!fence(context_read_step::process_image))return std::nullopt;
        classification.process_basename=queries.process_image();evidence.process_basename=classification.process_basename;
        if(!authority.is_open())return std::nullopt;
        bool title_required=true;try{title_required=derive_policy(snapshot,classification).exact_text==exact_text_reason::classification_unknown;}catch(const std::invalid_argument&){return std::nullopt;}
        if(title_required){
            if(!queries.caption_length||!queries.caption_text||!fence(context_read_step::caption_length_before))return std::nullopt;
            const auto first=queries.caption_length();if(!authority.is_open())return std::nullopt;
            if(!first)classification.caption={evidence_status::unavailable,{}};
            else if(*first>512)classification.caption={evidence_status::over_cap,{}};
            else {
                if(!fence(context_read_step::caption_text))return std::nullopt;
                const auto text=queries.caption_text(*first);if(!authority.is_open())return std::nullopt;
                if(!text)classification.caption={evidence_status::unavailable,{}};
                else if(text->size()>512)classification.caption={evidence_status::over_cap,{}};
                else {
                    if(!fence(context_read_step::caption_length_after))return std::nullopt;
                    const auto second=queries.caption_length();if(!authority.is_open())return std::nullopt;
                    if(!second||*second!=*first||text->size()!=*first)classification.caption={evidence_status::unavailable,{}};
                    else if(!well_formed_guard_text(*text))classification.caption={evidence_status::malformed,{}};
                    else classification.caption={evidence_status::complete,*text};
                }
            }
            evidence.caption=classification.caption;
        }
        policy_selection policy{};try{policy=derive_policy(snapshot,classification);}catch(const std::invalid_argument&){return std::nullopt;}
        if(policy.exact_text==exact_text_reason::none&&queries.cursor_origin&&queries.cursor_left_move&&queries.cursor_left_compare&&queries.cursor_left_text&&queries.cursor_right_move&&queries.cursor_right_compare&&queries.cursor_right_text){
            if(!fence(context_read_step::cursor_origin))return std::nullopt;
            if(queries.cursor_origin()){
                if(!fence(context_read_step::cursor_left_move))return std::nullopt;
                if(queries.cursor_left_move()){
                    if(!fence(context_read_step::cursor_left_compare))return std::nullopt;
                    const auto left_comparison=queries.cursor_left_compare();if(!authority.is_open())return std::nullopt;
                    if(left_comparison){
                        if(!fence(context_read_step::cursor_left_text))return std::nullopt;
                        const auto left_text=queries.cursor_left_text();if(!authority.is_open())return std::nullopt;
                        if(!left_text)return std::nullopt;
                        auto left=*left_comparison;left.side=*left_text;left.side.reaches_document_endpoint=left.document_endpoint_comparison==0;
                        if(!fence(context_read_step::cursor_right_move))return std::nullopt;
                        if(queries.cursor_right_move()){
                            if(!fence(context_read_step::cursor_right_compare))return std::nullopt;
                            const auto right_comparison=queries.cursor_right_compare();if(!authority.is_open())return std::nullopt;
                            if(right_comparison){
                                if(!fence(context_read_step::cursor_right_text))return std::nullopt;
                                const auto right_text=queries.cursor_right_text();if(!right_text||!authority.is_open())return std::nullopt;
                                auto right=*right_comparison;right.side=*right_text;right.side.reaches_document_endpoint=right.document_endpoint_comparison==0;
                                const bool relationships=left.origin_endpoint_comparison==0&&right.origin_endpoint_comparison==0&&left.moved_units>=-32&&left.moved_units<=0&&right.moved_units>=0&&right.moved_units<=32&&left.document_endpoint_comparison>=0&&right.document_endpoint_comparison<=0&&left.side.reaches_document_endpoint==(left.document_endpoint_comparison==0)&&right.side.reaches_document_endpoint==(right.document_endpoint_comparison==0);
                                if(!relationships)return std::nullopt;evidence.cursor_collected=true;evidence.left=std::move(left);evidence.right=std::move(right);
                            }
                        }
                    }
                }
            }
        }
    }
    if(!fence(context_read_step::final))return std::nullopt;
    context_input context{{{},false,false,false},{{},false,false,false}};
    if(evidence.cursor_collected)context={evidence.left.side,evidence.right.side};
    preparation_result preparation{};try{preparation=derive_preparation(context,snapshot,classification);}catch(const std::invalid_argument&){return std::nullopt;}
    return context_probe_result{preparation,std::move(evidence)};
}

std::vector<INPUT> make_windows_inputs(std::span<const unicode_input_event> events) {
    if(events.empty() || events.size()>maximum_events) throw protocol_error{};
    std::vector<INPUT> native(events.size());
    for(std::size_t index=0;index<events.size();++index){native[index].type=INPUT_KEYBOARD;native[index].ki.wVk=0;native[index].ki.wScan=events[index].code_unit;native[index].ki.dwFlags=KEYEVENTF_UNICODE|(events[index].key_up?KEYEVENTF_KEYUP:0);native[index].ki.time=0;native[index].ki.dwExtraInfo=0;}
    return native;
}

std::uint32_t submit_unicode_events(std::span<const unicode_input_event> events) {
    auto native=make_windows_inputs(events);
    return SendInput(static_cast<UINT>(native.size()),native.data(),sizeof(INPUT));
}

refusal_reason classic_edit_candidate::validate(const probe_snapshot& original,const probe_snapshot& fresh,probe_stage stage) {
    if(!fresh.accessible_active_desktop) return refusal_reason::unknown_safety;
    if(!fresh.acceptable_integrity) return refusal_reason::elevated_target;
    if(!fresh.same_process_identity || fresh.process_id!=original.process_id || fresh.process_creation_time!=original.process_creation_time) return refusal_reason::stale_target;
    if(!fresh.same_focus_chain || fresh.gui_thread_id!=original.gui_thread_id || fresh.top_window!=original.top_window || fresh.focused_window!=original.focused_window) return refusal_reason::non_original_focus;
    if(fresh.modern_editable_profile != original.modern_editable_profile ||
        (!fresh.modern_editable_profile && (!fresh.exact_classic_edit_profile || !fresh.unicode_enabled_single_line))) return refusal_reason::non_editable_target;
    if(fresh.provider_process_id!=original.provider_process_id || fresh.provider_creation_time!=original.provider_creation_time ||
        fresh.element_runtime_id!=original.element_runtime_id) return refusal_reason::stale_target;
    if(!fresh.protection_known_absent) return refusal_reason::protected_target;
    if(!fresh.selection_collapsed || fresh.caret!=original.caret) return refusal_reason::non_collapsed_selection;
    if(!fresh.bounded_guard_complete || fresh.left_guard!=original.left_guard || fresh.right_guard!=original.right_guard) return refusal_reason::stale_target;
    if(!fresh.us_layout_reference_match) return refusal_reason::unknown_safety;
    if(!fresh.composition_known_absent) return refusal_reason::unsupported_composition;
    if(stage==probe_stage::dispatch && !fresh.invocation_keys_released) return refusal_reason::held_keys;
    return refusal_reason::adapter_unavailable;
}

capture_decision classic_edit_candidate::capture(operation_authority& authority, std::optional<expected_target_identity> expected) {
    if(!authority.is_open())return {false,refusal_reason::stale_target,{}};
    if(expected && (mode_ == dispatch_mode::unicode_batch || !expected->valid())) return {false,refusal_reason::stale_target,{}};
    auto fresh=probes_.inspect(probe_stage::capture,authority,expected);if(!authority.is_open())return {false,refusal_reason::stale_target,{}};const auto reason=validate(fresh,fresh,probe_stage::capture);
    // Expected identity constrains independently collected native evidence; it
    // never supplies protection, focus, selection or context evidence itself.
    if(fresh.modern_editable_profile && mode_!=dispatch_mode::automatic_editable) return {false,refusal_reason::unsupported_adapter,{}};
    if(expected && (mode_ == dispatch_mode::unicode_batch || !expected->valid() ||
        expected->top_window != fresh.top_window || expected->focused_window != fresh.focused_window ||
        expected->process_id != fresh.process_id || expected->process_creation_time != fresh.process_creation_time ||
        expected->gui_thread_id != fresh.gui_thread_id)) return {false,refusal_reason::stale_target,{}};
    if(reason!=refusal_reason::adapter_unavailable) return {false,reason,{}};context_ready_=false;prepared_=false;consumed_=false;observation_consumed_=false;accepted_events_=0;prepared_text_.clear();return {true,reason,std::move(fresh)};
}
namespace {
bool same_facts(const insertion_context::context_facts& first,const insertion_context::context_facts& second){return first.sentence==second.sentence&&first.leading==second.leading&&first.trailing==second.trailing;}
bool same_policy(const insertion_context::policy_selection& first,const insertion_context::policy_selection& second){return first.category==second.category&&first.mode==second.mode&&first.exact_text==second.exact_text&&first.matched_slot==second.matched_slot;}
bool same_preparation(const insertion_context::preparation_result& first,const insertion_context::preparation_result& second){return same_facts(first.facts,second.facts)&&same_policy(first.policy,second.policy);}
bool same_observed(const insertion_context::observed_text& first,const insertion_context::observed_text& second){return first.status==second.status&&first.value==second.value;}
bool same_side(const insertion_context::context_side& first,const insertion_context::context_side& second){return first.text==second.text&&first.complete==second.complete&&first.adjacent_unit_known==second.adjacent_unit_known&&first.reaches_document_endpoint==second.reaches_document_endpoint;}
bool same_window(const context_window_evidence& first,const context_window_evidence& second){return same_side(first.side,second.side)&&first.moved_units==second.moved_units&&first.document_endpoint_comparison==second.document_endpoint_comparison&&first.origin_endpoint_comparison==second.origin_endpoint_comparison;}
bool same_context_result(const context_probe_result& first,const context_probe_result& second){return same_preparation(first.preparation,second.preparation)&&same_observed(first.evidence.process_basename,second.evidence.process_basename)&&same_observed(first.evidence.caption,second.evidence.caption)&&first.evidence.cursor_collected==second.evidence.cursor_collected&&same_window(first.evidence.left,second.evidence.left)&&same_window(first.evidence.right,second.evidence.right);}
}
context_decision classic_edit_candidate::context(const probe_snapshot& captured,const insertion_context::policy_snapshot& snapshot,operation_authority& authority) {
    if(context_ready_||!authority.is_open())return {false,refusal_reason::stale_target,{},{}};
    const auto before=probes_.inspect(probe_stage::context,authority);if(!authority.is_open())return {false,refusal_reason::stale_target,{},{}};const auto before_reason=validate(captured,before,probe_stage::context);if(before_reason!=refusal_reason::adapter_unavailable)return {false,before_reason,{},{}};
    const auto result=probes_.read_context(captured,snapshot,probe_stage::context,authority);if(!authority.is_open()||!result)return {false,refusal_reason::stale_target,{},{}};
    const auto after=probes_.inspect(probe_stage::context,authority);if(!authority.is_open())return {false,refusal_reason::stale_target,{},{}};const auto after_reason=validate(captured,after,probe_stage::context);if(after_reason!=refusal_reason::adapter_unavailable)return {false,after_reason,{},{}};
    context_ready_=true;policy_snapshot_=snapshot;context_result_=*result;context_snapshot_=captured;return {true,refusal_reason::adapter_unavailable,after,result->preparation};
}
prepare_decision classic_edit_candidate::prepare(const probe_snapshot& captured,std::u16string_view text,operation_authority& authority) {
    validate_unicode_text(text);if(!context_ready_||captured!=context_snapshot_||!authority.is_open())return {false,refusal_reason::stale_target,{}};auto fresh=probes_.inspect(probe_stage::prepare,authority);if(!authority.is_open())return {false,refusal_reason::stale_target,{}};const auto reason=validate(captured,fresh,probe_stage::prepare); if(reason!=refusal_reason::adapter_unavailable) return {false,reason,{}};
    const auto rechecked=probes_.read_context(captured,policy_snapshot_,probe_stage::prepare,authority);if(!authority.is_open()||!rechecked||!same_context_result(*rechecked,context_result_))return {false,refusal_reason::stale_target,{}};
    const auto after=probes_.inspect(probe_stage::prepare,authority);if(!authority.is_open())return {false,refusal_reason::stale_target,{}};const auto after_reason=validate(captured,after,probe_stage::prepare);if(after_reason!=refusal_reason::adapter_unavailable)return {false,after_reason,{}};
    if(!delivery_enabled&&mode_==dispatch_mode::unicode_batch) return {false,refusal_reason::unsupported_adapter,{}};
    prepared_=true;consumed_=false;targeted_attempted_=false;observation_consumed_=false;accepted_events_=0;prepared_snapshot_=after;prepared_text_.assign(text);return {true,reason,after};
}
dispatch_decision classic_edit_candidate::dispatch(const probe_snapshot& prepared,std::u16string_view text,operation_authority& authority) {
    if(!prepared_ || consumed_ || prepared!=prepared_snapshot_ || text!=prepared_text_ || !authority.is_open()) return {dispatch_decision_kind::refused,0,refusal_reason::stale_target};
    auto fresh=probes_.inspect(probe_stage::dispatch,authority);if(!authority.is_open())return {dispatch_decision_kind::refused,0,refusal_reason::stale_target};const auto reason=validate(prepared,fresh,probe_stage::dispatch); if(reason!=refusal_reason::adapter_unavailable) return {dispatch_decision_kind::refused,0,reason};
    const auto rechecked=probes_.read_context(context_snapshot_,policy_snapshot_,probe_stage::dispatch,authority);if(!authority.is_open()||!rechecked||!same_context_result(*rechecked,context_result_))return {dispatch_decision_kind::refused,0,refusal_reason::stale_target};
    const auto after=probes_.inspect(probe_stage::dispatch,authority);if(!authority.is_open())return {dispatch_decision_kind::refused,0,refusal_reason::stale_target};const auto after_reason=validate(prepared,after,probe_stage::dispatch);if(after_reason!=refusal_reason::adapter_unavailable)return {dispatch_decision_kind::refused,0,after_reason};
    if(mode_==dispatch_mode::target_addressed || (mode_==dispatch_mode::automatic_editable && !prepared.modern_editable_profile)){
        consumed_=true; // One use, even if the target call throws or its outcome is unknown.
        targeted_attempted_=authority.submit_targeted([&]{return sink_.replace_selection(prepared,text,authority);});
        return targeted_attempted_?dispatch_decision{dispatch_decision_kind::targeted_attempted,0,refusal_reason::adapter_unavailable}:dispatch_decision{dispatch_decision_kind::refused,0,refusal_reason::stale_target};
    }
    const auto events=make_unicode_input_events(text);const auto submitted=authority.submit([&]{return sink_.submit(events);});if(!submitted)return {dispatch_decision_kind::refused,0,refusal_reason::stale_target};consumed_=true;accepted_events_=*submitted;return {dispatch_decision_kind::submitted,*submitted,refusal_reason::adapter_unavailable};
}

observation_decision classic_edit_candidate::observe(const probe_snapshot& prepared,operation_authority& authority) {
    const auto full_count=prepared_text_.size()*2;
    const bool targeted=mode_==dispatch_mode::target_addressed || (mode_==dispatch_mode::automatic_editable && !prepared.modern_editable_profile);
    const bool observable=targeted?targeted_attempted_:accepted_events_==full_count;
    if(!prepared_||!consumed_||observation_consumed_||prepared!=prepared_snapshot_||!observable||!authority.is_open())return {observation_decision_kind::unconfirmed,refusal_reason::observation_unavailable};
    observation_consumed_=true;
    const auto result=probes_.observe(prepared_snapshot_,prepared_text_,authority);
    if(!authority.is_open()||!result.collected)return {observation_decision_kind::unconfirmed,refusal_reason::observation_unavailable};
    const auto& evidence=result.evidence;
    const bool exact=evidence.selection_collapsed&&evidence.exact_utf16_extent&&evidence.span_text_complete&&evidence.left_guard_complete&&evidence.right_guard_complete&&
        evidence.original_anchor_comparison==0&&evidence.origin_to_caret_comparison<0&&evidence.span_start_comparison==0&&evidence.span_end_comparison==0&&evidence.left_end_comparison==0&&evidence.right_start_comparison==0&&
        (evidence.span_read_limit==prepared_text_.size()||evidence.span_read_limit==prepared_text_.size()+1)&&evidence.span_read_limit<=maximum_utf16_units+1&&evidence.left_guard_read_limit<=64&&evidence.right_guard_read_limit<=64&&
        evidence.span.size()<=evidence.span_read_limit&&evidence.left_guard.size()<=64&&evidence.right_guard.size()<=64&&well_formed_guard_text(evidence.span)&&well_formed_guard_text(evidence.left_guard)&&well_formed_guard_text(evidence.right_guard)&&
        evidence.span==prepared_text_&&evidence.left_guard==prepared_snapshot_.left_guard&&evidence.right_guard==prepared_snapshot_.right_guard;
    return exact?observation_decision{observation_decision_kind::confirmed,refusal_reason::adapter_unavailable}:observation_decision{observation_decision_kind::unconfirmed,refusal_reason::observation_unavailable};
}

void classic_edit_candidate::release_operation() noexcept {
    targeted_attempted_=false;
    context_ready_=false;prepared_=false;consumed_=false;observation_consumed_=false;accepted_events_=0;
    context_snapshot_={};prepared_snapshot_={};policy_snapshot_={};context_result_={};std::u16string{}.swap(prepared_text_);
    probes_.release_operation();
}

windows_probe_source::windows_probe_source(std::span<const std::uint16_t> invocation_keys,
    std::optional<preview_target_binding> preview,dispatch_mode mode) : preview_(preview),mode_(mode),invocation_keys_(invocation_keys.begin(),invocation_keys.end()) {
#if defined(WHISPERDESK_INSERTION_ENGINEERING_PREVIEW)
    static_assert(sizeof(std::uintptr_t)==8);
    if(!preview_||!preview_->valid()||mode_!=dispatch_mode::unicode_batch)throw protocol_error{};
    preview_process_=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION|SYNCHRONIZE,FALSE,preview_->process_id);
    if(preview_process_==nullptr)throw protocol_error{};
    FILETIME created{},exit{},kernel{},user{};
    if(!GetProcessTimes(static_cast<HANDLE>(preview_process_),&created,&exit,&kernel,&user)||
        ((static_cast<std::uint64_t>(created.dwHighDateTime)<<32)|created.dwLowDateTime)!=preview_->creation_time||
        WaitForSingleObject(static_cast<HANDLE>(preview_process_),0)!=WAIT_TIMEOUT){
        CloseHandle(static_cast<HANDLE>(preview_process_));preview_process_=nullptr;throw protocol_error{};
    }
#else
    if(preview_)throw protocol_error{};
#endif
}

windows_probe_source::~windows_probe_source() {
    if(preview_process_!=nullptr){CloseHandle(static_cast<HANDLE>(preview_process_));preview_process_=nullptr;}
    if(context_range_!=nullptr) static_cast<IUIAutomationTextRange*>(context_range_)->Release();
    if(prepared_range_!=nullptr) static_cast<IUIAutomationTextRange*>(prepared_range_)->Release();
    if(target_process_!=nullptr) CloseHandle(static_cast<HANDLE>(target_process_));
    if(captured_element_!=nullptr) static_cast<IUIAutomationElement*>(captured_element_)->Release();
    if(automation_!=nullptr) static_cast<IUIAutomation*>(automation_)->Release();
}

namespace {
template<class T> class com_owner final {
public:
    com_owner()=default; ~com_owner(){reset();} void reset()noexcept{if(value_!=nullptr)value_->Release();value_=nullptr;} T** out(){return &value_;} T* get()const{return value_;} T* operator->()const{return value_;} T* detach()noexcept{auto* value=value_;value_=nullptr;return value;}
    com_owner(const com_owner&)=delete;com_owner& operator=(const com_owner&)=delete;
private:T* value_{};
};
bool process_evidence(DWORD pid,std::uint64_t& creation) {
    HANDLE process=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION|SYNCHRONIZE,FALSE,pid); if(process==nullptr)return false;
    FILETIME created{},exit{},kernel{},user{};const bool live=WaitForSingleObject(process,0)==WAIT_TIMEOUT&&GetProcessTimes(process,&created,&exit,&kernel,&user);
    DWORD target_session=0,current_session=0;const bool same_session=ProcessIdToSessionId(pid,&target_session)&&ProcessIdToSessionId(GetCurrentProcessId(),&current_session)&&target_session==current_session;
    ULARGE_INTEGER value{};value.LowPart=created.dwLowDateTime;value.HighPart=created.dwHighDateTime;creation=value.QuadPart;CloseHandle(process);return live&&same_session;
}
bool retained_process_evidence(HANDLE process,DWORD pid,std::uint64_t creation){FILETIME created{},exit_time{},kernel{},user{};if(process==nullptr||WaitForSingleObject(process,0)!=WAIT_TIMEOUT||GetProcessId(process)!=pid||!GetProcessTimes(process,&created,&exit_time,&kernel,&user))return false;ULARGE_INTEGER value{};value.LowPart=created.dwLowDateTime;value.HighPart=created.dwHighDateTime;return value.QuadPart==creation;}
bool integrity_rid(HANDLE process,DWORD& rid) {
    HANDLE token=nullptr;if(!OpenProcessToken(process,TOKEN_QUERY,&token))return false;DWORD size=0;GetTokenInformation(token,TokenIntegrityLevel,nullptr,0,&size);std::vector<std::uint8_t> bytes(size);
    const bool ok=size>0&&GetTokenInformation(token,TokenIntegrityLevel,bytes.data(),size,&size);if(ok){const auto label=reinterpret_cast<TOKEN_MANDATORY_LABEL*>(bytes.data());const auto count=*GetSidSubAuthorityCount(label->Label.Sid);rid=*GetSidSubAuthority(label->Label.Sid,count-1);}CloseHandle(token);return ok;
}
bool acceptable_integrity(DWORD pid) {
    HANDLE target=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,pid);if(target==nullptr)return false;DWORD own_rid=0,target_rid=0;const bool ok=integrity_rid(GetCurrentProcess(),own_rid)&&integrity_rid(target,target_rid)&&target_rid<=own_rid;CloseHandle(target);return ok;
}
bool timed_message(HWND window,UINT message,WPARAM wparam,LPARAM lparam,DWORD_PTR& result,operation_authority& authority){const auto timeout=authority.remaining_ms(250);return timeout!=0&&SendMessageTimeoutW(window,message,wparam,lparam,SMTO_BLOCK|SMTO_ABORTIFHUNG|SMTO_ERRORONEXIT,timeout,&result)!=0&&authority.is_open();}
bool bounded_range_text(IUIAutomationTextRange* selection,bounded_guard_evidence& evidence){
    com_owner<IUIAutomationTextRange> left_range,right_range;if(FAILED(selection->Clone(left_range.out()))||left_range.get()==nullptr)return false;evidence.left_clone_present=true;if(FAILED(selection->Clone(right_range.out()))||right_range.get()==nullptr)return false;evidence.right_clone_present=true;
    int moved=0;if(FAILED(left_range->MoveEndpointByUnit(TextPatternRangeEndpoint_Start,TextUnit_Character,-32,&moved)))return false;
    BSTR left_text=nullptr;if(FAILED(left_range->GetText(64,&left_text))||left_text==nullptr)return false;const UINT left_length=SysStringLen(left_text);evidence.left_truncated=left_length>=64;evidence.left.assign(reinterpret_cast<const char16_t*>(left_text),left_length);SysFreeString(left_text);
    if(FAILED(right_range->MoveEndpointByUnit(TextPatternRangeEndpoint_End,TextUnit_Character,32,&moved)))return false;
    BSTR right_text=nullptr;if(FAILED(right_range->GetText(64,&right_text))||right_text==nullptr)return false;const UINT right_length=SysStringLen(right_text);evidence.right_truncated=right_length>=64;evidence.right.assign(reinterpret_cast<const char16_t*>(right_text),right_length);SysFreeString(right_text);return complete_bounded_guard_evidence(evidence);
}
bool same_uia_element(HWND focused,IUIAutomation* automation,IUIAutomationElement* retained){if(automation==nullptr||retained==nullptr)return false;com_owner<IUIAutomationElement> fresh;if(FAILED(automation->ElementFromHandle(focused,fresh.out()))||fresh.get()==nullptr)return false;BOOL same=FALSE;return SUCCEEDED(automation->CompareElements(retained,fresh.get(),&same))&&same;}
bool editable_unprotected_element(IUIAutomationElement* element){
    if(element==nullptr)return false;VARIANT password;VariantInit(&password);const HRESULT password_hr=element->GetCurrentPropertyValueEx(UIA_IsPasswordPropertyId,TRUE,&password);const bool not_password=SUCCEEDED(password_hr)&&password.vt==VT_BOOL&&password.boolVal==VARIANT_FALSE;VariantClear(&password);if(!not_password)return false;
    com_owner<IUIAutomationValuePattern> value;if(FAILED(element->GetCurrentPatternAs(UIA_ValuePatternId,IID_PPV_ARGS(value.out())))||value.get()==nullptr)return false;BOOL read_only=TRUE;return SUCCEEDED(value->get_CurrentIsReadOnly(&read_only))&&!read_only;
}
bool uia_evidence(HWND focused,IUIAutomation*& automation,IUIAutomationElement*& retained,bool first,bool retain_anchor,IUIAutomationTextRange*& anchor,std::u16string& left,std::u16string& right,bool& composition_absent){
    if(automation==nullptr&&FAILED(CoCreateInstance(CLSID_CUIAutomation,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&automation))))return false;
    com_owner<IUIAutomationElement> element;if(FAILED(automation->ElementFromHandle(focused,element.out()))||element.get()==nullptr)return false;
    if(!first&&retained!=nullptr){BOOL same=FALSE;if(FAILED(automation->CompareElements(retained,element.get(),&same))||!same)return false;}
    VARIANT password;VariantInit(&password);const HRESULT password_hr=element->GetCurrentPropertyValueEx(UIA_IsPasswordPropertyId,TRUE,&password);const bool not_password=SUCCEEDED(password_hr)&&password.vt==VT_BOOL&&password.boolVal==VARIANT_FALSE;VariantClear(&password);if(!not_password)return false;
    com_owner<IUIAutomationValuePattern> value;if(FAILED(element->GetCurrentPatternAs(UIA_ValuePatternId,IID_PPV_ARGS(value.out())))||value.get()==nullptr)return false;BOOL read_only=TRUE;if(FAILED(value->get_CurrentIsReadOnly(&read_only))||read_only)return false;
    com_owner<IUIAutomationTextPattern> text;if(FAILED(element->GetCurrentPatternAs(UIA_TextPatternId,IID_PPV_ARGS(text.out())))||text.get()==nullptr)return false;SupportedTextSelection supported=SupportedTextSelection_None;if(FAILED(text->get_SupportedTextSelection(&supported))||supported!=SupportedTextSelection_Single)return false;
    com_owner<IUIAutomationTextRangeArray> selections;if(FAILED(text->GetSelection(selections.out()))||selections.get()==nullptr)return false;int count=0;if(FAILED(selections->get_Length(&count))||count!=1)return false;
    com_owner<IUIAutomationTextRange> selection;if(FAILED(selections->GetElement(0,selection.out()))||selection.get()==nullptr)return false;int comparison=1;if(FAILED(selection->CompareEndpoints(TextPatternRangeEndpoint_Start,selection.get(),TextPatternRangeEndpoint_End,&comparison))||comparison!=0)return false;
    if(retain_anchor){com_owner<IUIAutomationTextRange> candidate;if(FAILED(selection->Clone(candidate.out()))||candidate.get()==nullptr)return false;anchor=candidate.detach();}
    bounded_guard_evidence guard{};guard.selection_mode_single=true;if(!bounded_range_text(selection.get(),guard))return false;left=std::move(guard.left);right=std::move(guard.right);
    composition_absent=false;com_owner<IUIAutomationTextEditPattern> edit;const HRESULT edit_hr=element->GetCurrentPatternAs(UIA_TextEditPatternId,IID_PPV_ARGS(edit.out()));if(SUCCEEDED(edit_hr)&&edit.get()!=nullptr){IUIAutomationTextRange* active=nullptr;const HRESULT active_hr=edit->GetActiveComposition(&active);if(active!=nullptr)active->Release();if(active_hr==S_OK&&active==nullptr)composition_absent=true;else if(active_hr==S_OK)return false;}
    if(first){element.get()->AddRef();retained=element.get();}return true;
}
bool same_context_target(const probe_snapshot& original,const probe_snapshot& fresh){
    return fresh.same_process_identity&&fresh.same_focus_chain&&fresh.accessible_active_desktop&&fresh.acceptable_integrity&&fresh.exact_classic_edit_profile&&fresh.unicode_enabled_single_line&&fresh.protection_known_absent&&fresh.selection_collapsed&&fresh.bounded_guard_complete&&fresh.us_layout_reference_match&&fresh.composition_known_absent&&
        fresh.process_id==original.process_id&&fresh.process_creation_time==original.process_creation_time&&fresh.gui_thread_id==original.gui_thread_id&&fresh.top_window==original.top_window&&fresh.focused_window==original.focused_window&&fresh.caret==original.caret&&fresh.left_guard==original.left_guard&&fresh.right_guard==original.right_guard;
}
insertion_context::observed_text bounded_process_name(HANDLE process,operation_authority& authority){
    using namespace insertion_context;if(!authority.is_open()||process==nullptr)return {evidence_status::unavailable,{}};std::array<wchar_t,1025> path{};DWORD count=static_cast<DWORD>(path.size());
    SetLastError(ERROR_SUCCESS);if(!QueryFullProcessImageNameW(process,0,path.data(),&count)||!authority.is_open())return {evidence_status::unavailable,{}};if(count==0||count>1024)return {evidence_status::over_cap,{}};
    std::wstring_view full(path.data(),count);const auto separator=full.find_last_of(L"\\/");const auto basename=separator==std::wstring_view::npos?full:full.substr(separator+1);if(basename.empty())return {evidence_status::malformed,{}};if(basename.size()>128)return {evidence_status::over_cap,{}};
    std::u16string result;result.reserve(basename.size());for(const auto unit:basename){if(static_cast<unsigned>(unit)>0x7fU)return {evidence_status::non_ascii,{}};result.push_back(static_cast<char16_t>(unit));}return {evidence_status::complete,std::move(result)};
}
insertion_context::observed_text bounded_caption(HWND caption,const probe_snapshot& original,operation_authority& authority){
    using namespace insertion_context;if(!authority.is_open()||caption==nullptr||caption==reinterpret_cast<HWND>(original.focused_window)||!IsWindow(caption)||GetAncestor(caption,GA_ROOT)!=caption)return {evidence_status::unavailable,{}};
    DWORD pid=0;const DWORD thread=GetWindowThreadProcessId(caption,&pid);if(thread==0||pid!=original.process_id||pid==GetCurrentProcessId()||thread==GetCurrentThreadId())return {evidence_status::unavailable,{}};const LONG_PTR style=GetWindowLongPtrW(caption,GWL_STYLE);if((style&WS_CHILD)!=0||(style&WS_CAPTION)==0)return {evidence_status::unavailable,{}};
    DWORD_PTR first=0,copied=0,second=0;if(!authority.is_open()||!timed_message(caption,WM_GETTEXTLENGTH,0,0,first,authority))return {evidence_status::unavailable,{}};if(first>512)return {evidence_status::over_cap,{}};
    std::array<wchar_t,513> text{};if(!authority.is_open()||!timed_message(caption,WM_GETTEXT,text.size(),reinterpret_cast<LPARAM>(text.data()),copied,authority))return {evidence_status::unavailable,{}};if(copied>512)return {evidence_status::over_cap,{}};
    if(!authority.is_open()||!timed_message(caption,WM_GETTEXTLENGTH,0,0,second,authority))return {evidence_status::unavailable,{}};if(first!=second||first!=copied)return {evidence_status::unavailable,{}};
    const auto measured=std::char_traits<wchar_t>::length(text.data());if(measured!=copied)return {evidence_status::malformed,{}};std::u16string result;result.reserve(measured);for(std::size_t i=0;i<measured;++i)result.push_back(static_cast<char16_t>(text[i]));if(!well_formed_guard_text(result))return {evidence_status::malformed,{}};return {evidence_status::complete,std::move(result)};
}
std::optional<insertion_context::context_input> bounded_cursor_context(IUIAutomationElement* retained,operation_authority& authority){
    using namespace insertion_context;if(!authority.is_open()||retained==nullptr)return std::nullopt;com_owner<IUIAutomationTextPattern> pattern;if(FAILED(retained->GetCurrentPatternAs(UIA_TextPatternId,IID_PPV_ARGS(pattern.out())))||pattern.get()==nullptr)return std::nullopt;
    com_owner<IUIAutomationTextRangeArray> selections;if(FAILED(pattern->GetSelection(selections.out()))||selections.get()==nullptr)return std::nullopt;int count=0;if(FAILED(selections->get_Length(&count))||count!=1)return std::nullopt;com_owner<IUIAutomationTextRange> selection;if(FAILED(selections->GetElement(0,selection.out()))||selection.get()==nullptr)return std::nullopt;int collapsed=1;if(FAILED(selection->CompareEndpoints(TextPatternRangeEndpoint_Start,selection.get(),TextPatternRangeEndpoint_End,&collapsed))||collapsed!=0)return std::nullopt;
    com_owner<IUIAutomationTextRange> document;if(FAILED(pattern->get_DocumentRange(document.out()))||document.get()==nullptr)return std::nullopt;int at_start=1,at_end=1;if(FAILED(selection->CompareEndpoints(TextPatternRangeEndpoint_Start,document.get(),TextPatternRangeEndpoint_Start,&at_start))||FAILED(selection->CompareEndpoints(TextPatternRangeEndpoint_End,document.get(),TextPatternRangeEndpoint_End,&at_end)))return std::nullopt;
    if(!authority.is_open())return std::nullopt;com_owner<IUIAutomationTextRange> left;if(FAILED(selection->Clone(left.out()))||left.get()==nullptr)return std::nullopt;int left_moved=0;if(FAILED(left->MoveEndpointByUnit(TextPatternRangeEndpoint_Start,TextUnit_Character,-32,&left_moved)))return std::nullopt;BSTR left_text=nullptr;if(FAILED(left->GetText(64,&left_text))||left_text==nullptr)return std::nullopt;const UINT left_units=SysStringLen(left_text);std::u16string left_value(reinterpret_cast<const char16_t*>(left_text),left_units);SysFreeString(left_text);if(left_units>=64||!well_formed_guard_text(left_value))return std::nullopt;
    if(!authority.is_open())return std::nullopt;com_owner<IUIAutomationTextRange> right;if(FAILED(selection->Clone(right.out()))||right.get()==nullptr)return std::nullopt;int right_moved=0;if(FAILED(right->MoveEndpointByUnit(TextPatternRangeEndpoint_End,TextUnit_Character,32,&right_moved)))return std::nullopt;BSTR right_text=nullptr;if(FAILED(right->GetText(64,&right_text))||right_text==nullptr)return std::nullopt;const UINT right_units=SysStringLen(right_text);std::u16string right_value(reinterpret_cast<const char16_t*>(right_text),right_units);SysFreeString(right_text);if(right_units>=64||!well_formed_guard_text(right_value)||!authority.is_open())return std::nullopt;
    return context_input{{std::move(left_value),true,left_units!=0,at_start==0},{std::move(right_value),true,right_units!=0,at_end==0}};
}
bool read_uia_inserted_span(IUIAutomationElement* retained,IUIAutomationTextRange* original,std::u16string_view expected,operation_authority& authority,exact_span_evidence& evidence){
        if(!authority.is_open())return false;com_owner<IUIAutomationTextPattern> text;if(FAILED(retained->GetCurrentPatternAs(UIA_TextPatternId,IID_PPV_ARGS(text.out())))||text.get()==nullptr)return false;SupportedTextSelection supported=SupportedTextSelection_None;if(FAILED(text->get_SupportedTextSelection(&supported))||supported!=SupportedTextSelection_Single)return false;
        com_owner<IUIAutomationTextRangeArray> selections;if(FAILED(text->GetSelection(selections.out()))||selections.get()==nullptr)return false;int count=0;if(FAILED(selections->get_Length(&count))||count!=1)return false;com_owner<IUIAutomationTextRange> caret;if(FAILED(selections->GetElement(0,caret.out()))||caret.get()==nullptr)return false;
        int comparison=1;if(FAILED(caret->CompareEndpoints(TextPatternRangeEndpoint_Start,caret.get(),TextPatternRangeEndpoint_End,&comparison)))return false;evidence.selection_collapsed=comparison==0;if(FAILED(original->CompareEndpoints(TextPatternRangeEndpoint_Start,original,TextPatternRangeEndpoint_End,&evidence.original_anchor_comparison)))return false;if(FAILED(original->CompareEndpoints(TextPatternRangeEndpoint_Start,caret.get(),TextPatternRangeEndpoint_Start,&evidence.origin_to_caret_comparison)))return false;
        com_owner<IUIAutomationTextRange> span;if(FAILED(original->Clone(span.out()))||span.get()==nullptr||FAILED(span->MoveEndpointByRange(TextPatternRangeEndpoint_End,caret.get(),TextPatternRangeEndpoint_Start)))return false;if(FAILED(span->CompareEndpoints(TextPatternRangeEndpoint_Start,original,TextPatternRangeEndpoint_Start,&evidence.span_start_comparison))||FAILED(span->CompareEndpoints(TextPatternRangeEndpoint_End,caret.get(),TextPatternRangeEndpoint_Start,&evidence.span_end_comparison)))return false;
        evidence.span_read_limit=static_cast<std::uint32_t>(expected.size()+1);BSTR span_text=nullptr;if(FAILED(span->GetText(static_cast<int>(evidence.span_read_limit),&span_text))||span_text==nullptr)return false;const UINT span_length=SysStringLen(span_text);evidence.span.assign(reinterpret_cast<const char16_t*>(span_text),span_length);SysFreeString(span_text);evidence.span_text_complete=span_length<evidence.span_read_limit;evidence.exact_utf16_extent=span_length==expected.size();
        if(!authority.is_open())return false;com_owner<IUIAutomationTextRange> left;if(FAILED(original->Clone(left.out()))||left.get()==nullptr)return false;if(FAILED(left->MoveEndpointByUnit(TextPatternRangeEndpoint_Start,TextUnit_Character,-32,&evidence.left_movement_units)))return false;if(FAILED(left->CompareEndpoints(TextPatternRangeEndpoint_End,span.get(),TextPatternRangeEndpoint_Start,&evidence.left_end_comparison)))return false;evidence.left_guard_read_limit=64;BSTR left_text=nullptr;if(FAILED(left->GetText(64,&left_text))||left_text==nullptr)return false;const UINT left_length=SysStringLen(left_text);evidence.left_guard.assign(reinterpret_cast<const char16_t*>(left_text),left_length);SysFreeString(left_text);evidence.left_guard_complete=left_length<64&&well_formed_guard_text(evidence.left_guard);
        if(!authority.is_open())return false;com_owner<IUIAutomationTextRange> right;if(FAILED(caret->Clone(right.out()))||right.get()==nullptr||FAILED(right->MoveEndpointByUnit(TextPatternRangeEndpoint_End,TextUnit_Character,32,&evidence.right_movement_units)))return false;if(FAILED(right->CompareEndpoints(TextPatternRangeEndpoint_Start,span.get(),TextPatternRangeEndpoint_End,&evidence.right_start_comparison)))return false;evidence.right_guard_read_limit=64;BSTR right_text=nullptr;if(FAILED(right->GetText(64,&right_text))||right_text==nullptr)return false;const UINT right_length=SysStringLen(right_text);evidence.right_guard.assign(reinterpret_cast<const char16_t*>(right_text),right_length);SysFreeString(right_text);evidence.right_guard_complete=right_length<64&&well_formed_guard_text(evidence.right_guard);return authority.is_open();
}

std::optional<context_probe_result> read_uia_context(const probe_snapshot& original,const insertion_context::policy_snapshot& snapshot,operation_authority& authority,IUIAutomationElement* retained,IUIAutomationTextRange* origin,HANDLE process,HWND caption,const std::function<bool(context_read_step)>& safety,const std::function<bool()>& current_origin){
    using namespace insertion_context;
    com_owner<IUIAutomationTextPattern> pattern;com_owner<IUIAutomationTextRange> document,left,right;int left_moved=0,right_moved=0;
    context_collector_queries queries{};queries.safety=safety;
    com_owner<IUIAutomationTextPattern> guard_pattern;com_owner<IUIAutomationTextRangeArray> guard_selections;com_owner<IUIAutomationTextRange> guard_selection,guard_left,guard_right;
    queries.guard_origin=[&]{
        guard_pattern.reset();guard_selections.reset();guard_selection.reset();guard_left.reset();guard_right.reset();
        if(FAILED(retained->GetCurrentPatternAs(UIA_TextPatternId,IID_PPV_ARGS(guard_pattern.out())))||guard_pattern.get()==nullptr||FAILED(guard_pattern->GetSelection(guard_selections.out()))||guard_selections.get()==nullptr)return false;
        int count=0,collapsed=1,start=1,end=1;if(FAILED(guard_selections->get_Length(&count))||count!=1||FAILED(guard_selections->GetElement(0,guard_selection.out()))||guard_selection.get()==nullptr)return false;
        return SUCCEEDED(guard_selection->CompareEndpoints(TextPatternRangeEndpoint_Start,guard_selection.get(),TextPatternRangeEndpoint_End,&collapsed))&&collapsed==0&&SUCCEEDED(guard_selection->CompareEndpoints(TextPatternRangeEndpoint_Start,origin,TextPatternRangeEndpoint_Start,&start))&&start==0&&SUCCEEDED(guard_selection->CompareEndpoints(TextPatternRangeEndpoint_End,origin,TextPatternRangeEndpoint_End,&end))&&end==0;
    };
    queries.guard_left_move=[&]{int moved=0;return SUCCEEDED(guard_selection->Clone(guard_left.out()))&&guard_left.get()!=nullptr&&SUCCEEDED(guard_left->MoveEndpointByUnit(TextPatternRangeEndpoint_Start,TextUnit_Character,-32,&moved));};
    queries.guard_left_text=[&]()->std::optional<std::u16string>{BSTR raw=nullptr;if(FAILED(guard_left->GetText(64,&raw))||raw==nullptr)return std::nullopt;const UINT units=SysStringLen(raw);std::u16string value(reinterpret_cast<const char16_t*>(raw),units);SysFreeString(raw);if(units>=64||!well_formed_guard_text(value))return std::nullopt;return value;};
    queries.guard_right_move=[&]{int moved=0;return SUCCEEDED(guard_selection->Clone(guard_right.out()))&&guard_right.get()!=nullptr&&SUCCEEDED(guard_right->MoveEndpointByUnit(TextPatternRangeEndpoint_End,TextUnit_Character,32,&moved));};
    queries.guard_right_text=[&]()->std::optional<std::u16string>{BSTR raw=nullptr;if(FAILED(guard_right->GetText(64,&raw))||raw==nullptr)return std::nullopt;const UINT units=SysStringLen(raw);std::u16string value(reinterpret_cast<const char16_t*>(raw),units);SysFreeString(raw);if(units>=64||!well_formed_guard_text(value))return std::nullopt;return value;};
    queries.process_image=[&]{return bounded_process_name(process,authority);};
    queries.caption_length=[&]()->std::optional<std::uint32_t>{DWORD_PTR value=0;if(!timed_message(caption,WM_GETTEXTLENGTH,0,0,value,authority)||value>std::numeric_limits<std::uint32_t>::max())return std::nullopt;return static_cast<std::uint32_t>(value);};
    queries.caption_text=[&](std::uint32_t expected)->std::optional<std::u16string>{if(expected>512)return std::nullopt;std::array<wchar_t,513> text{};DWORD_PTR copied=0;if(!timed_message(caption,WM_GETTEXT,text.size(),reinterpret_cast<LPARAM>(text.data()),copied,authority)||copied>512)return std::nullopt;return std::u16string(reinterpret_cast<const char16_t*>(text.data()),static_cast<std::size_t>(copied));};
    queries.cursor_origin=[&]{
        pattern.reset();document.reset();left.reset();right.reset();
        if(FAILED(retained->GetCurrentPatternAs(UIA_TextPatternId,IID_PPV_ARGS(pattern.out())))||pattern.get()==nullptr)return false;
        return SUCCEEDED(pattern->get_DocumentRange(document.out()))&&document.get()!=nullptr&&current_origin();
    };
    queries.cursor_left_move=[&]{if(FAILED(origin->Clone(left.out()))||left.get()==nullptr)return false;return SUCCEEDED(left->MoveEndpointByUnit(TextPatternRangeEndpoint_Start,TextUnit_Character,-32,&left_moved));};
    queries.cursor_left_compare=[&]()->std::optional<context_window_evidence>{context_window_evidence value{};value.moved_units=left_moved;if(FAILED(left->CompareEndpoints(TextPatternRangeEndpoint_Start,document.get(),TextPatternRangeEndpoint_Start,&value.document_endpoint_comparison))||FAILED(left->CompareEndpoints(TextPatternRangeEndpoint_End,origin,TextPatternRangeEndpoint_Start,&value.origin_endpoint_comparison)))return std::nullopt;return value;};
    queries.cursor_left_text=[&]()->std::optional<context_side>{BSTR raw=nullptr;if(FAILED(left->GetText(64,&raw))||raw==nullptr)return std::nullopt;const UINT units=SysStringLen(raw);std::u16string text(reinterpret_cast<const char16_t*>(raw),units);SysFreeString(raw);if(units>=64||!well_formed_guard_text(text))return std::nullopt;return context_side{std::move(text),true,units!=0,false};};
    queries.cursor_right_move=[&]{if(FAILED(origin->Clone(right.out()))||right.get()==nullptr)return false;return SUCCEEDED(right->MoveEndpointByUnit(TextPatternRangeEndpoint_End,TextUnit_Character,32,&right_moved));};
    queries.cursor_right_compare=[&]()->std::optional<context_window_evidence>{context_window_evidence value{};value.moved_units=right_moved;if(FAILED(right->CompareEndpoints(TextPatternRangeEndpoint_End,document.get(),TextPatternRangeEndpoint_End,&value.document_endpoint_comparison))||FAILED(right->CompareEndpoints(TextPatternRangeEndpoint_Start,origin,TextPatternRangeEndpoint_End,&value.origin_endpoint_comparison)))return std::nullopt;return value;};
    queries.cursor_right_text=[&]()->std::optional<context_side>{BSTR raw=nullptr;if(FAILED(right->GetText(64,&raw))||raw==nullptr)return std::nullopt;const UINT units=SysStringLen(raw);std::u16string text(reinterpret_cast<const char16_t*>(raw),units);SysFreeString(raw);if(units>=64||!well_formed_guard_text(text))return std::nullopt;return context_side{std::move(text),true,units!=0,false};};
    return collect_bounded_context(original,snapshot,authority,queries);
}

}

bool windows_probe_source::matches_bound_preview(std::uint32_t pid,std::uint64_t creation,
    std::uintptr_t top_value,std::uintptr_t edit_value) const noexcept {
    if(!preview_)return true; // Ordinary profile admission is separately gated by targeted negotiation.
    if(preview_process_==nullptr||pid!=preview_->process_id||creation!=preview_->creation_time||
        top_value!=preview_->top_window||edit_value!=preview_->edit_window)return false;
    const HWND top=reinterpret_cast<HWND>(top_value),edit=reinterpret_cast<HWND>(edit_value);
    wchar_t top_class[64]{},edit_class[32]{};
    if(GetClassNameW(top,top_class,static_cast<int>(std::size(top_class)))<=0||
        GetClassNameW(edit,edit_class,static_cast<int>(std::size(edit_class)))<=0)return false;
    DWORD top_pid=0,edit_pid=0;
    const DWORD top_thread=GetWindowThreadProcessId(top,&top_pid),edit_thread=GetWindowThreadProcessId(edit,&edit_pid);
    const preview_target_facts facts{top_pid,edit_pid,top_thread,edit_thread,creation,top_value,edit_value,
        reinterpret_cast<std::uintptr_t>(GetParent(edit)),reinterpret_cast<std::uintptr_t>(GetAncestor(edit,GA_ROOT)),
        top_class,edit_class,GetDlgCtrlID(edit),
        retained_process_evidence(static_cast<HANDLE>(preview_process_),pid,creation),
        GetAncestor(top,GA_ROOT)==top&&(GetWindowLongPtrW(top,GWL_STYLE)&WS_CHILD)==0,
        (GetWindowLongPtrW(edit,GWL_STYLE)&WS_CHILD)!=0,
        IsWindowUnicode(top)!=FALSE&&IsWindowUnicode(edit)!=FALSE,IsWindowEnabled(edit)!=FALSE};
    return matches_preview_target(*preview_,facts);
}

probe_snapshot windows_probe_source::inspect(probe_stage stage,operation_authority& authority,
    std::optional<expected_target_identity> invocation_target) {
    probe_snapshot result{};
    result.same_process_identity=false; result.same_focus_chain=false; result.accessible_active_desktop=false;
    result.acceptable_integrity=false; result.exact_classic_edit_profile=false; result.unicode_enabled_single_line=false;
    result.protection_known_absent=false; result.selection_collapsed=false; result.bounded_guard_complete=false;
    result.us_layout_reference_match=false; result.composition_known_absent=false; result.invocation_keys_released=false;

    if(!authority.is_open())return result;
    if(!captured_&&captured_element_!=nullptr){static_cast<IUIAutomationElement*>(captured_element_)->Release();captured_element_=nullptr;}if(!captured_&&target_process_!=nullptr){CloseHandle(static_cast<HANDLE>(target_process_));target_process_=nullptr;}
    HDESK desktop=OpenInputDesktop(0,FALSE,DESKTOP_READOBJECTS|DESKTOP_SWITCHDESKTOP);
    if(desktop==nullptr) return result; result.accessible_active_desktop=true; CloseDesktop(desktop);
    const HWND top=GetForegroundWindow(); if(top==nullptr) return result;
    DWORD pid=0; const DWORD thread=GetWindowThreadProcessId(top,&pid);
    if(thread==0 || pid==0 || pid==GetCurrentProcessId() || thread==GetCurrentThreadId()) return result;
    GUITHREADINFO gui{sizeof(gui)}; if(!GetGUIThreadInfo(thread,&gui) || gui.hwndFocus==nullptr) return result;
    DWORD focused_pid=0;const DWORD focused_thread=GetWindowThreadProcessId(gui.hwndFocus,&focused_pid);if(focused_thread!=thread||focused_pid!=pid)return result;
    // Refuse a switched control before reading any selection, UIA pattern or text.
    if(invocation_target && (!invocation_target->valid() || invocation_target->top_window!=reinterpret_cast<std::uintptr_t>(top) ||
        invocation_target->focused_window!=reinterpret_cast<std::uintptr_t>(gui.hwndFocus) ||
        invocation_target->process_id!=pid || invocation_target->gui_thread_id!=thread))return result;
    std::uint64_t creation=0;if(!process_evidence(pid,creation))return result;
    if(invocation_target && invocation_target->process_creation_time!=creation)return result;
    if(!acceptable_integrity(pid))return result;
    if(!captured_){target_process_=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION|SYNCHRONIZE,FALSE,pid);if(target_process_==nullptr)return result;}if(!retained_process_evidence(static_cast<HANDLE>(target_process_),pid,creation))return result;
    if(!matches_bound_preview(pid,creation,reinterpret_cast<std::uintptr_t>(top),reinterpret_cast<std::uintptr_t>(gui.hwndFocus)))return result;
    wchar_t class_name[32]{}; if(GetClassNameW(gui.hwndFocus,class_name,static_cast<int>(std::size(class_name)))<=0 || std::wstring_view(class_name)!=L"Edit") return result;
    const LONG_PTR style=GetWindowLongPtrW(gui.hwndFocus,GWL_STYLE); const LONG_PTR rejected=ES_MULTILINE|ES_READONLY|ES_PASSWORD|ES_NUMBER|ES_UPPERCASE|ES_LOWERCASE;
    if((style&rejected)!=0 || !IsWindowUnicode(gui.hwndFocus) || !IsWindowEnabled(gui.hwndFocus)) return result;
    DWORD start=0,end=0; DWORD_PTR message_result=0; if(!timed_message(gui.hwndFocus,EM_GETSEL,reinterpret_cast<WPARAM>(&start),reinterpret_cast<LPARAM>(&end),message_result,authority) || start!=end) return result;
    DWORD_PTR password=1; if(!timed_message(gui.hwndFocus,EM_GETPASSWORDCHAR,0,0,password,authority) || password!=0) return result;
    wchar_t klid[KL_NAMELENGTH]{}; const HKL reference=GetKeyboardLayout(0); if(reference==nullptr || !GetKeyboardLayoutNameW(klid) || std::wstring_view(klid)!=L"00000409" || GetKeyboardLayout(thread)!=reference || ImmIsIME(reference)) return result;
    auto* automation=static_cast<IUIAutomation*>(automation_);auto* retained=static_cast<IUIAutomationElement*>(captured_element_);IUIAutomationTextRange* candidate_anchor=nullptr;bool uia_composition_absent=false;LONG composition=-1;std::u16string left,right;
    const target_identity_snapshot expected{pid,creation,thread,reinterpret_cast<std::uintptr_t>(top),reinterpret_cast<std::uintptr_t>(gui.hwndFocus),start,true};
    const identity_query initial=[&](target_identity_snapshot& value){value=expected;return true;};
    const guard_query guards=[&](std::u16string& guard_left,std::u16string& guard_right){if(!uia_evidence(gui.hwndFocus,automation,retained,!captured_,stage==probe_stage::capture||stage==probe_stage::prepare,candidate_anchor,guard_left,guard_right,uia_composition_absent))return false;automation_=automation;captured_element_=retained;HIMC context=ImmGetContext(gui.hwndFocus);if(context==nullptr)return false;composition=ImmGetCompositionStringW(context,GCS_COMPSTR,nullptr,0);ImmReleaseContext(gui.hwndFocus,context);return composition==0;};
    const identity_query final=[&](target_identity_snapshot& value){GUITHREADINFO after{sizeof(after)};DWORD after_start=0,after_end=0,after_pid=0;DWORD_PTR after_message=0;const DWORD after_thread=GetWindowThreadProcessId(gui.hwndFocus,&after_pid);std::uint64_t after_creation=0;if(GetForegroundWindow()!=top||after_thread!=thread||after_pid!=pid||!GetGUIThreadInfo(thread,&after)||after.hwndFocus!=gui.hwndFocus||!process_evidence(after_pid,after_creation)||after_creation!=creation||!retained_process_evidence(static_cast<HANDLE>(target_process_),after_pid,after_creation)||!same_uia_element(gui.hwndFocus,automation,retained)||!timed_message(gui.hwndFocus,EM_GETSEL,reinterpret_cast<WPARAM>(&after_start),reinterpret_cast<LPARAM>(&after_end),after_message,authority)||after_start!=start||after_end!=end)return false;value={after_pid,after_creation,after_thread,reinterpret_cast<std::uintptr_t>(top),reinterpret_cast<std::uintptr_t>(after.hwndFocus),after_start,true};return true;};
    if(!collect_strict_guard(authority,initial,guards,final,left,right)){if(candidate_anchor!=nullptr)candidate_anchor->Release();return result;}
    if(stage==probe_stage::capture){if(context_range_!=nullptr)static_cast<IUIAutomationTextRange*>(context_range_)->Release();context_range_=candidate_anchor;candidate_anchor=nullptr;}
    else if(stage==probe_stage::prepare){if(prepared_range_!=nullptr)static_cast<IUIAutomationTextRange*>(prepared_range_)->Release();prepared_range_=candidate_anchor;candidate_anchor=nullptr;}
    if(candidate_anchor!=nullptr)candidate_anchor->Release();
    if(!matches_bound_preview(pid,creation,reinterpret_cast<std::uintptr_t>(top),reinterpret_cast<std::uintptr_t>(gui.hwndFocus)))return result;
    result.acceptable_integrity=true; result.same_process_identity=true; result.same_focus_chain=true;
    result.exact_classic_edit_profile=preview_.has_value()||mode_==dispatch_mode::target_addressed;
    result.unicode_enabled_single_line=true; result.protection_known_absent=true;
    result.selection_collapsed=true; result.bounded_guard_complete=true; result.us_layout_reference_match=true; result.composition_known_absent=(composition==0)||(uia_composition_absent&&composition==0);
    result.process_id=pid; result.process_creation_time=creation; result.gui_thread_id=thread; result.top_window=reinterpret_cast<std::uintptr_t>(top); result.focused_window=reinterpret_cast<std::uintptr_t>(gui.hwndFocus); result.caret=start;result.left_guard=std::move(left);result.right_guard=std::move(right);
    if(stage==probe_stage::dispatch){constexpr std::array<std::uint16_t,8> modifiers={VK_LCONTROL,VK_RCONTROL,VK_LMENU,VK_RMENU,VK_LSHIFT,VK_RSHIFT,VK_LWIN,VK_RWIN};const auto released=[](std::uint16_t key){return (GetAsyncKeyState(key)&0x8000)==0;};result.invocation_keys_released=std::ranges::all_of(modifiers,released)&&std::ranges::all_of(invocation_keys_,released);}
    if(!captured_){capture_=result;captured_=true;} return result;
}

std::optional<context_probe_result> windows_probe_source::read_context(
    const probe_snapshot& original,const insertion_context::policy_snapshot& snapshot,
    probe_stage stage,operation_authority& authority) {
    using namespace insertion_context;
    if((stage!=probe_stage::context&&stage!=probe_stage::prepare&&stage!=probe_stage::dispatch)||context_range_==nullptr||automation_==nullptr||captured_element_==nullptr||target_process_==nullptr)return std::nullopt;
    auto* retained=static_cast<IUIAutomationElement*>(captured_element_);auto* origin=static_cast<IUIAutomationTextRange*>(context_range_);const HWND caption=reinterpret_cast<HWND>(original.top_window);
    auto* automation=static_cast<IUIAutomation*>(automation_);
    const auto current_origin=[&](){
        com_owner<IUIAutomationTextPattern> current_pattern;if(FAILED(retained->GetCurrentPatternAs(UIA_TextPatternId,IID_PPV_ARGS(current_pattern.out())))||current_pattern.get()==nullptr)return false;
        SupportedTextSelection supported=SupportedTextSelection_None;if(FAILED(current_pattern->get_SupportedTextSelection(&supported))||supported!=SupportedTextSelection_Single)return false;
        com_owner<IUIAutomationTextRangeArray> selections;if(FAILED(current_pattern->GetSelection(selections.out()))||selections.get()==nullptr)return false;int count=0;if(FAILED(selections->get_Length(&count))||count!=1)return false;
        com_owner<IUIAutomationTextRange> selection;if(FAILED(selections->GetElement(0,selection.out()))||selection.get()==nullptr)return false;int start=1,end=1,collapsed=1;
        return SUCCEEDED(selection->CompareEndpoints(TextPatternRangeEndpoint_Start,selection.get(),TextPatternRangeEndpoint_End,&collapsed))&&collapsed==0&&
            SUCCEEDED(selection->CompareEndpoints(TextPatternRangeEndpoint_Start,origin,TextPatternRangeEndpoint_Start,&start))&&start==0&&
            SUCCEEDED(selection->CompareEndpoints(TextPatternRangeEndpoint_End,origin,TextPatternRangeEndpoint_End,&end))&&end==0;
    };
    const auto target_protection=[&](bool provider_first){
        const HWND focused=reinterpret_cast<HWND>(original.focused_window);if(provider_first&&(!same_uia_element(focused,automation,retained)||!editable_unprotected_element(retained)||!authority.is_open()))return false;
        if(!authority.is_open())return false;HDESK desktop=OpenInputDesktop(0,FALSE,DESKTOP_READOBJECTS|DESKTOP_SWITCHDESKTOP);if(desktop==nullptr)return false;CloseDesktop(desktop);
        const HWND top=GetForegroundWindow();if(!authority.is_open()||top!=reinterpret_cast<HWND>(original.top_window))return false;DWORD pid=0;const DWORD thread=GetWindowThreadProcessId(top,&pid);GUITHREADINFO gui{sizeof(gui)};if(thread!=original.gui_thread_id||pid!=original.process_id||!GetGUIThreadInfo(thread,&gui)||gui.hwndFocus!=focused)return false;
        std::uint64_t creation=0;if(!process_evidence(pid,creation)||creation!=original.process_creation_time||!retained_process_evidence(static_cast<HANDLE>(target_process_),pid,creation)||!acceptable_integrity(pid))return false;
        if(!matches_bound_preview(pid,creation,original.top_window,original.focused_window))return false;
        wchar_t class_name[32]{};const LONG_PTR rejected=ES_MULTILINE|ES_READONLY|ES_PASSWORD|ES_NUMBER|ES_UPPERCASE|ES_LOWERCASE;if(GetClassNameW(focused,class_name,static_cast<int>(std::size(class_name)))<=0||std::wstring_view(class_name)!=L"Edit")return false;const LONG_PTR style=GetWindowLongPtrW(focused,GWL_STYLE);if((style&rejected)!=0||!IsWindowUnicode(focused)||!IsWindowEnabled(focused))return false;
        DWORD start=0,end=0;DWORD_PTR selection_result=0,password=1;if(!timed_message(focused,EM_GETSEL,reinterpret_cast<WPARAM>(&start),reinterpret_cast<LPARAM>(&end),selection_result,authority)||start!=end||start!=original.caret||!timed_message(focused,EM_GETPASSWORDCHAR,0,0,password,authority)||password!=0)return false;
        return provider_first||((same_uia_element(focused,automation,retained)&&editable_unprotected_element(retained)&&authority.is_open()));
    };
    context_safety_queries safety_queries{};
    safety_queries.initial_target_protection=[&]{return target_protection(false);};
    safety_queries.provider_origin=current_origin;
    safety_queries.remaining_non_provider_safety=[&]{
        const DWORD thread=original.gui_thread_id;
        wchar_t klid[KL_NAMELENGTH]{};const HKL reference=GetKeyboardLayout(0);if(reference==nullptr||!GetKeyboardLayoutNameW(klid)||std::wstring_view(klid)!=L"00000409"||GetKeyboardLayout(thread)!=reference||ImmIsIME(reference))return false;
        const HWND focused=reinterpret_cast<HWND>(original.focused_window);HIMC context=ImmGetContext(focused);if(context==nullptr)return false;const LONG composition=ImmGetCompositionStringW(context,GCS_COMPSTR,nullptr,0);ImmReleaseContext(focused,context);if(composition!=0)return false;
        DWORD caption_pid=0;const DWORD caption_thread=GetWindowThreadProcessId(caption,&caption_pid);const LONG_PTR caption_style=GetWindowLongPtrW(caption,GWL_STYLE);
        return authority.is_open()&&caption!=nullptr&&IsWindow(caption)&&GetAncestor(caption,GA_ROOT)==caption&&caption_pid==original.process_id&&caption_thread==original.gui_thread_id&&caption_pid!=GetCurrentProcessId()&&caption_thread!=GetCurrentThreadId()&&(caption_style&WS_CHILD)==0&&(caption_style&WS_CAPTION)!=0;
    };
    safety_queries.provider_composition=[&]{
        com_owner<IUIAutomationTextEditPattern> edit;const HRESULT pattern_result=retained->GetCurrentPatternAs(UIA_TextEditPatternId,IID_PPV_ARGS(edit.out()));if(FAILED(pattern_result)||edit.get()==nullptr)return context_composition_state::unavailable;
        IUIAutomationTextRange* active=nullptr;const HRESULT active_result=edit->GetActiveComposition(&active);const bool present=active!=nullptr;if(active!=nullptr)active->Release();if(active_result!=S_OK)return context_composition_state::unavailable;return present?context_composition_state::active:context_composition_state::inactive;
    };
    safety_queries.final_target_protection=[&]{return target_protection(true);};
    const auto safety=[&](context_read_step){return validate_context_read_safety(authority,safety_queries);};
    return read_uia_context(original,snapshot,authority,retained,origin,static_cast<HANDLE>(target_process_),caption,safety,current_origin);
}

void windows_probe_source::release_operation() noexcept {
    if(prepared_range_!=nullptr){static_cast<IUIAutomationTextRange*>(prepared_range_)->Release();prepared_range_=nullptr;}
    if(context_range_!=nullptr){static_cast<IUIAutomationTextRange*>(context_range_)->Release();context_range_=nullptr;}
    if(target_process_!=nullptr){CloseHandle(static_cast<HANDLE>(target_process_));target_process_=nullptr;}
    if(captured_element_!=nullptr){static_cast<IUIAutomationElement*>(captured_element_)->Release();captured_element_=nullptr;}
    if(automation_!=nullptr){static_cast<IUIAutomation*>(automation_)->Release();automation_=nullptr;}
    captured_=false;capture_={};
}

observation_probe_result windows_probe_source::observe(const probe_snapshot& prepared,std::u16string_view expected,operation_authority& authority) {
    observation_probe_result result{};validate_unicode_text(expected);if(prepared_range_==nullptr||automation_==nullptr||captured_element_==nullptr||target_process_==nullptr)return result;
    if(expected.size()>std::numeric_limits<DWORD>::max()-prepared.caret)return result;const DWORD expected_caret=prepared.caret+static_cast<DWORD>(expected.size());
    auto* automation=static_cast<IUIAutomation*>(automation_);auto* retained=static_cast<IUIAutomationElement*>(captured_element_);auto* original=static_cast<IUIAutomationTextRange*>(prepared_range_);const HWND top=reinterpret_cast<HWND>(prepared.top_window);const HWND focused=reinterpret_cast<HWND>(prepared.focused_window);
    const identity_query safety=[&](target_identity_snapshot& value){
        if(!authority.is_open())return false;HDESK desktop=OpenInputDesktop(0,FALSE,DESKTOP_READOBJECTS|DESKTOP_SWITCHDESKTOP);if(desktop==nullptr)return false;CloseDesktop(desktop);
        if(GetForegroundWindow()!=top)return false;DWORD pid=0;const DWORD thread=GetWindowThreadProcessId(top,&pid);if(thread!=prepared.gui_thread_id||pid!=prepared.process_id)return false;GUITHREADINFO gui{sizeof(gui)};if(!GetGUIThreadInfo(thread,&gui)||gui.hwndFocus!=focused)return false;
        DWORD focused_pid=0;if(GetWindowThreadProcessId(focused,&focused_pid)!=thread||focused_pid!=pid)return false;std::uint64_t creation=0;if(!process_evidence(pid,creation)||creation!=prepared.process_creation_time||!retained_process_evidence(static_cast<HANDLE>(target_process_),pid,creation)||!acceptable_integrity(pid))return false;
        if(!matches_bound_preview(pid,creation,prepared.top_window,prepared.focused_window))return false;
        wchar_t class_name[32]{};if(GetClassNameW(focused,class_name,static_cast<int>(std::size(class_name)))<=0||std::wstring_view(class_name)!=L"Edit")return false;const LONG_PTR style=GetWindowLongPtrW(focused,GWL_STYLE);const LONG_PTR rejected=ES_MULTILINE|ES_READONLY|ES_PASSWORD|ES_NUMBER|ES_UPPERCASE|ES_LOWERCASE;if((style&rejected)!=0||!IsWindowUnicode(focused)||!IsWindowEnabled(focused))return false;
        DWORD start=0,end=0;DWORD_PTR message_result=0,password=1;if(!timed_message(focused,EM_GETSEL,reinterpret_cast<WPARAM>(&start),reinterpret_cast<LPARAM>(&end),message_result,authority)||start!=end||start!=expected_caret||!timed_message(focused,EM_GETPASSWORDCHAR,0,0,password,authority)||password!=0)return false;
        if(!same_uia_element(focused,automation,retained)||!editable_unprotected_element(retained)||!authority.is_open())return false;value={pid,creation,thread,reinterpret_cast<std::uintptr_t>(top),reinterpret_cast<std::uintptr_t>(focused),start,true};return true;
    };
    const observation_read_query read=[&](exact_span_evidence& evidence){return read_uia_inserted_span(retained,original,expected,authority,evidence);};
    result.collected=collect_strict_observation(authority,safety,read,safety,result.evidence);return result;
}

namespace {
bool property_bool(IUIAutomationElement* element, PROPERTYID property, bool expected) {
    VARIANT value;VariantInit(&value);
    const auto hr=element->GetCurrentPropertyValueEx(property,TRUE,&value);
    const bool match=SUCCEEDED(hr)&&value.vt==VT_BOOL&&value.boolVal==(expected?VARIANT_TRUE:VARIANT_FALSE);
    VariantClear(&value);return match;
}
bool runtime_identity(IUIAutomationElement* element,std::vector<std::int32_t>& identity) {
    SAFEARRAY* value=nullptr;
    if(FAILED(element->GetRuntimeId(&value))||value==nullptr)return false;
    LONG first=0,last=-1;VARTYPE type=VT_EMPTY;
    bool valid=SafeArrayGetDim(value)==1&&SUCCEEDED(SafeArrayGetVartype(value,&type))&&type==VT_I4&&
        SUCCEEDED(SafeArrayGetLBound(value,1,&first))&&SUCCEEDED(SafeArrayGetUBound(value,1,&last))&&
        last>=first&&static_cast<std::int64_t>(last)-first<128;
    std::vector<std::int32_t> candidate;
    if(valid)for(LONG index=first;;++index){LONG part=0;if(FAILED(SafeArrayGetElement(value,&index,&part))){valid=false;break;}candidate.push_back(part);if(index==last)break;}
    SafeArrayDestroy(value);if(valid)identity=std::move(candidate);return valid;
}
bool collapsed_selection(IUIAutomationElement* element,IUIAutomationTextRange** output) {
    com_owner<IUIAutomationTextPattern> text;
    if(FAILED(element->GetCurrentPatternAs(UIA_TextPatternId,IID_PPV_ARGS(text.out())))||text.get()==nullptr)return false;
    SupportedTextSelection mode=SupportedTextSelection_None;
    if(FAILED(text->get_SupportedTextSelection(&mode))||mode!=SupportedTextSelection_Single)return false;
    com_owner<IUIAutomationTextRangeArray> selections;int count=0;
    if(FAILED(text->GetSelection(selections.out()))||selections.get()==nullptr||FAILED(selections->get_Length(&count))||count!=1)return false;
    com_owner<IUIAutomationTextRange> range;int comparison=1;
    if(FAILED(selections->GetElement(0,range.out()))||range.get()==nullptr||
        FAILED(range->CompareEndpoints(TextPatternRangeEndpoint_Start,range.get(),TextPatternRangeEndpoint_End,&comparison))||comparison!=0)return false;
    *output=range.detach();return true;
}
bool same_range(IUIAutomationTextRange* first,IUIAutomationTextRange* second) {
    int start=1,end=1;
    return first!=nullptr&&second!=nullptr&&
        SUCCEEDED(first->CompareEndpoints(TextPatternRangeEndpoint_Start,second,TextPatternRangeEndpoint_Start,&start))&&start==0&&
        SUCCEEDED(first->CompareEndpoints(TextPatternRangeEndpoint_End,second,TextPatternRangeEndpoint_End,&end))&&end==0;
}
bool modern_writable(IUIAutomationElement* element,IUIAutomationTextRange* selection) {
    if(!property_bool(element,UIA_IsPasswordPropertyId,false)||!property_bool(element,UIA_IsEnabledPropertyId,true)||
        !property_bool(element,UIA_HasKeyboardFocusPropertyId,true))return false;
    CONTROLTYPEID type=0;if(FAILED(element->get_CurrentControlType(&type))||(type!=UIA_EditControlTypeId&&type!=UIA_DocumentControlTypeId))return false;
    com_owner<IUIAutomationValuePattern> value;
    const auto value_hr=element->GetCurrentPatternAs(UIA_ValuePatternId,IID_PPV_ARGS(value.out()));
    bool value_writable=false;
    if(SUCCEEDED(value_hr)&&value.get()!=nullptr){
        BOOL read_only=TRUE;if(FAILED(value->get_CurrentIsReadOnly(&read_only))||read_only)return false;
        value_writable=true;
    }
    // Text documents do not necessarily expose ValuePattern. Unsupported/mixed
    // attribute values are not writable evidence.
    VARIANT attribute;VariantInit(&attribute);
    const auto hr=selection->GetAttributeValue(UIA_IsReadOnlyAttributeId,&attribute);
    const bool known=SUCCEEDED(hr)&&attribute.vt==VT_BOOL;
    const bool writable=known&&attribute.boolVal==VARIANT_FALSE;
    // An explicitly read-only range vetoes a writable container ValuePattern.
    const bool accepted=known?writable:value_writable;
    VariantClear(&attribute);return accepted;
}
bool element_belongs_to_window(IUIAutomation* automation,IUIAutomationElement* element,HWND window,operation_authority& authority) {
    com_owner<IUIAutomationElement> top;
    com_owner<IUIAutomationTreeWalker> walker;
    if(FAILED(automation->ElementFromHandle(window,top.out()))||top.get()==nullptr||
        FAILED(automation->get_RawViewWalker(walker.out()))||walker.get()==nullptr)return false;
    com_owner<IUIAutomationElement> current;element->AddRef();*current.out()=element;
    for(unsigned depth=0;depth<64&&authority.is_open();++depth){
        BOOL same=FALSE;if(FAILED(automation->CompareElements(current.get(),top.get(),&same)))return false;if(same)return true;
        com_owner<IUIAutomationElement> parent;
        if(FAILED(walker->GetParentElement(current.get(),parent.out()))||parent.get()==nullptr)return false;
        current.reset();*current.out()=parent.detach();
    }
    return false;
}
bool modern_composition_absent(IUIAutomationElement* element,HWND focused,DWORD thread) {
    const HKL layout=GetKeyboardLayout(thread);
    if(layout==nullptr||ImmIsIME(layout)||(GetAsyncKeyState(VK_PROCESSKEY)&0x8000)!=0)return false;
    com_owner<IUIAutomationTextEditPattern> edit;
    const auto hr=element->GetCurrentPatternAs(UIA_TextEditPatternId,IID_PPV_ARGS(edit.out()));
    if(SUCCEEDED(hr)&&edit.get()!=nullptr){
        com_owner<IUIAutomationTextRange> active;
        if(FAILED(edit->GetActiveComposition(active.out()))||active.get()!=nullptr)return false;
    }
    HIMC context=ImmGetContext(focused);
    if(context!=nullptr){const LONG length=ImmGetCompositionStringW(context,GCS_COMPSTR,nullptr,0);ImmReleaseContext(focused,context);if(length!=0)return false;}
    return true;
}
probe_snapshot refused_modern_snapshot() {
    probe_snapshot result{};result.same_process_identity=false;result.same_focus_chain=false;
    result.accessible_active_desktop=false;result.acceptable_integrity=false;
    result.exact_classic_edit_profile=false;result.unicode_enabled_single_line=false;
    result.protection_known_absent=false;result.selection_collapsed=false;
    result.bounded_guard_complete=false;result.us_layout_reference_match=false;
    result.composition_known_absent=false;result.invocation_keys_released=false;return result;
}
}

uia_editable_probe_source::~uia_editable_probe_source(){release_operation();}

bool uia_editable_probe_source::validate_target(operation_authority& authority,bool require_original_caret) {
    if(!captured_||!authority.is_open())return false;
    HDESK desktop=OpenInputDesktop(0,FALSE,DESKTOP_READOBJECTS|DESKTOP_SWITCHDESKTOP);
    if(desktop==nullptr)return false;CloseDesktop(desktop);
    const auto top=reinterpret_cast<HWND>(capture_.top_window);
    const auto focused=reinterpret_cast<HWND>(capture_.focused_window);
    if(GetForegroundWindow()!=top)return false;
    DWORD pid=0;const DWORD thread=GetWindowThreadProcessId(top,&pid);GUITHREADINFO gui{sizeof(gui)};
    if(pid!=capture_.process_id||thread!=capture_.gui_thread_id||!GetGUIThreadInfo(thread,&gui)||gui.hwndFocus!=focused)return false;
    if(!retained_process_evidence(static_cast<HANDLE>(top_process_),pid,capture_.process_creation_time)||!acceptable_integrity(pid)||
        !retained_process_evidence(static_cast<HANDLE>(provider_process_),capture_.provider_process_id,capture_.provider_creation_time)||
        !acceptable_integrity(capture_.provider_process_id))return false;
    auto* automation=static_cast<IUIAutomation*>(automation_);auto* retained=static_cast<IUIAutomationElement*>(element_);
    com_owner<IUIAutomationElement> current;BOOL same=FALSE;
    if(FAILED(automation->GetFocusedElement(current.out()))||current.get()==nullptr||
        FAILED(automation->CompareElements(retained,current.get(),&same))||!same)return false;
    std::vector<std::int32_t> runtime;int provider=0;
    if(!runtime_identity(current.get(),runtime)||runtime!=capture_.element_runtime_id||
        FAILED(current->get_CurrentProcessId(&provider))||static_cast<std::uint32_t>(provider)!=capture_.provider_process_id)return false;
    com_owner<IUIAutomationTextRange> selection;
    if(!collapsed_selection(current.get(),selection.out())||!modern_writable(current.get(),selection.get())||
        !modern_composition_absent(current.get(),focused,thread))return false;
    if(require_original_caret&&!same_range(selection.get(),static_cast<IUIAutomationTextRange*>(anchor_)))return false;
    return authority.is_open()&&GetForegroundWindow()==top;
}

probe_snapshot uia_editable_probe_source::inspect(probe_stage stage,operation_authority& authority,
    std::optional<expected_target_identity> expected) {
    const auto refused=refused_modern_snapshot();
    if(!authority.is_open())return refused;
    if(!captured_){
        if(stage!=probe_stage::capture)return refused;
        release_operation();
        HDESK desktop=OpenInputDesktop(0,FALSE,DESKTOP_READOBJECTS|DESKTOP_SWITCHDESKTOP);
        if(desktop==nullptr)return refused;CloseDesktop(desktop);
        const HWND top=GetForegroundWindow();DWORD pid=0;const DWORD thread=GetWindowThreadProcessId(top,&pid);
        GUITHREADINFO gui{sizeof(gui)};std::uint64_t creation=0;
        if(top==nullptr||pid==0||pid==GetCurrentProcessId()||thread==0||!GetGUIThreadInfo(thread,&gui)||gui.hwndFocus==nullptr||
            !process_evidence(pid,creation)||!acceptable_integrity(pid))return refused;
        if(expected&&(!expected->valid()||expected->top_window!=reinterpret_cast<std::uintptr_t>(top)||
            expected->focused_window!=reinterpret_cast<std::uintptr_t>(gui.hwndFocus)||expected->process_id!=pid||
            expected->process_creation_time!=creation||expected->gui_thread_id!=thread))return refused;
        auto* automation=static_cast<IUIAutomation*>(nullptr);
        if(FAILED(CoCreateInstance(CLSID_CUIAutomation,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&automation))))return refused;
        automation_=automation;com_owner<IUIAutomationElement> element;
        if(FAILED(automation->GetFocusedElement(element.out()))||element.get()==nullptr)return refused;
        int provider=0;std::uint64_t provider_creation=0;std::vector<std::int32_t> runtime;
        if(FAILED(element->get_CurrentProcessId(&provider))||provider<=0||static_cast<DWORD>(provider)==GetCurrentProcessId()||
            !process_evidence(static_cast<DWORD>(provider),provider_creation)||!acceptable_integrity(static_cast<DWORD>(provider))||
            !runtime_identity(element.get(),runtime)||!element_belongs_to_window(automation,element.get(),top,authority))return refused;
        com_owner<IUIAutomationTextRange> selection;
        if(!collapsed_selection(element.get(),selection.out())||!modern_writable(element.get(),selection.get()))return refused;
        top_process_=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION|SYNCHRONIZE,FALSE,pid);
        provider_process_=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION|SYNCHRONIZE,FALSE,static_cast<DWORD>(provider));
        if(top_process_==nullptr||provider_process_==nullptr)return refused;
        capture_={};capture_.exact_classic_edit_profile=false;capture_.unicode_enabled_single_line=false;
        capture_.modern_editable_profile=true;capture_.process_id=pid;capture_.process_creation_time=creation;
        capture_.gui_thread_id=thread;capture_.top_window=reinterpret_cast<std::uintptr_t>(top);
        capture_.focused_window=reinterpret_cast<std::uintptr_t>(gui.hwndFocus);
        capture_.provider_process_id=static_cast<std::uint32_t>(provider);capture_.provider_creation_time=provider_creation;
        capture_.element_runtime_id=std::move(runtime);element_=element.detach();anchor_=selection.detach();captured_=true;
    }
    if(!validate_target(authority,true))return refused;
    bounded_guard_evidence guards{};guards.selection_mode_single=true;
    if(!bounded_range_text(static_cast<IUIAutomationTextRange*>(anchor_),guards)||!validate_target(authority,true))return refused;
    auto result=capture_;result.left_guard=std::move(guards.left);result.right_guard=std::move(guards.right);
    if(stage==probe_stage::capture){capture_.left_guard=result.left_guard;capture_.right_guard=result.right_guard;}
    result.invocation_keys_released=true;
    if(stage==probe_stage::dispatch){
        constexpr std::array<std::uint16_t,8> modifiers={VK_LCONTROL,VK_RCONTROL,VK_LMENU,VK_RMENU,VK_LSHIFT,VK_RSHIFT,VK_LWIN,VK_RWIN};
        const auto released=[](std::uint16_t key){return (GetAsyncKeyState(key)&0x8000)==0;};
        result.invocation_keys_released=std::ranges::all_of(modifiers,released)&&std::ranges::all_of(invocation_keys_,released);
    }
    return result;
}

std::optional<context_probe_result> uia_editable_probe_source::read_context(const probe_snapshot& original,
    const insertion_context::policy_snapshot& policy,probe_stage stage,operation_authority& authority) {
    if((stage!=probe_stage::context&&stage!=probe_stage::prepare&&stage!=probe_stage::dispatch)||
        !captured_||original!=capture_||!validate_target(authority,true))return std::nullopt;
    const auto safety=[&](context_read_step){return validate_target(authority,true);};
    const auto origin=[&]{return validate_target(authority,true);};
    return read_uia_context(original,policy,authority,static_cast<IUIAutomationElement*>(element_),
        static_cast<IUIAutomationTextRange*>(anchor_),static_cast<HANDLE>(top_process_),
        reinterpret_cast<HWND>(capture_.top_window),safety,origin);
}

observation_probe_result uia_editable_probe_source::observe(const probe_snapshot& prepared,
    std::u16string_view expected,operation_authority& authority) {
    observation_probe_result result{};validate_unicode_text(expected);
    if(!captured_||prepared!=capture_)return result;
    const identity_query safety=[&](target_identity_snapshot& value){
        if(!validate_target(authority,false))return false;
        value={capture_.process_id,capture_.process_creation_time,capture_.gui_thread_id,
            capture_.top_window,capture_.focused_window,0,true};return true;
    };
    const observation_read_query read=[&](exact_span_evidence& evidence){
        return read_uia_inserted_span(static_cast<IUIAutomationElement*>(element_),
            static_cast<IUIAutomationTextRange*>(anchor_),expected,authority,evidence);
    };
    result.collected=collect_strict_observation(authority,safety,read,safety,result.evidence);return result;
}

void uia_editable_probe_source::release_operation() noexcept {
    if(anchor_!=nullptr){static_cast<IUIAutomationTextRange*>(anchor_)->Release();anchor_=nullptr;}
    if(element_!=nullptr){static_cast<IUIAutomationElement*>(element_)->Release();element_=nullptr;}
    if(automation_!=nullptr){static_cast<IUIAutomation*>(automation_)->Release();automation_=nullptr;}
    if(top_process_!=nullptr){CloseHandle(static_cast<HANDLE>(top_process_));top_process_=nullptr;}
    if(provider_process_!=nullptr){CloseHandle(static_cast<HANDLE>(provider_process_));provider_process_=nullptr;}
    captured_=false;capture_={};
}

probe_snapshot automatic_editable_probe_source::inspect(probe_stage stage,operation_authority& authority,
    std::optional<expected_target_identity> expected) {
    if(selected_==nullptr){
        if(stage!=probe_stage::capture)return refused_modern_snapshot();
        DWORD pid=0;const DWORD thread=GetWindowThreadProcessId(GetForegroundWindow(),&pid);
        GUITHREADINFO gui{sizeof(gui)};wchar_t name[32]{};
        const bool classic=thread!=0&&GetGUIThreadInfo(thread,&gui)&&gui.hwndFocus!=nullptr&&
            GetClassNameW(gui.hwndFocus,name,static_cast<int>(std::size(name)))>0&&std::wstring_view(name)==L"Edit"&&
            (GetWindowLongPtrW(gui.hwndFocus,GWL_STYLE)&ES_MULTILINE)==0;
        selected_=classic?static_cast<probe_source*>(&classic_):static_cast<probe_source*>(&modern_);
    }
    return selected_->inspect(stage,authority,expected);
}
std::optional<context_probe_result> automatic_editable_probe_source::read_context(const probe_snapshot& original,
    const insertion_context::policy_snapshot& policy,probe_stage stage,operation_authority& authority) {
    return selected_==nullptr?std::nullopt:selected_->read_context(original,policy,stage,authority);
}
observation_probe_result automatic_editable_probe_source::observe(const probe_snapshot& prepared,
    std::u16string_view expected,operation_authority& authority) {
    return selected_==nullptr?observation_probe_result{}:selected_->observe(prepared,expected,authority);
}
void automatic_editable_probe_source::release_operation() noexcept {
    classic_.release_operation();modern_.release_operation();selected_=nullptr;
}

std::uint32_t windows_input_sink::submit(std::span<const unicode_input_event> events) { return submit_unicode_events(events); }

bool windows_input_sink::replace_selection(const probe_snapshot& target,std::u16string_view text,operation_authority& authority) {
    validate_unicode_text(text);
    const std::wstring terminated(text.begin(),text.end());
    const HWND edit=reinterpret_cast<HWND>(target.focused_window);
    const HWND top=reinterpret_cast<HWND>(target.top_window);
    DWORD pid=0;const DWORD thread=GetWindowThreadProcessId(edit,&pid);
    GUITHREADINFO gui{sizeof(gui)};std::uint64_t creation=0;
    if(GetForegroundWindow()!=top||pid!=target.process_id||thread!=target.gui_thread_id||
        !GetGUIThreadInfo(thread,&gui)||gui.hwndFocus!=edit||!process_evidence(pid,creation)||creation!=target.process_creation_time)return false;
    const auto remaining=authority.remaining_ms(125);
    if(remaining<=25)return false;
    DWORD_PTR result=0;
    // Never infer delivery from this API's return: timeout can mean the edit occurred.
    (void)SendMessageTimeoutW(edit,EM_REPLACESEL,TRUE,reinterpret_cast<LPARAM>(terminated.c_str()),
        SMTO_BLOCK|SMTO_ABORTIFHUNG|SMTO_ERRORONEXIT,remaining-25,&result);
    return true;
}

}
