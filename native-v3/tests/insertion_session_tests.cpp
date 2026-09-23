#include "../src/WhisperDesk.Insertion/insertion_session.hpp"
#include "../src/WhisperDesk.Insertion/classic_edit.hpp"
#include <cassert>

namespace {
std::chrono::steady_clock::time_point scripted_now{};
std::chrono::steady_clock::time_point read_scripted_now() { return scripted_now; }
class scripted_probe final : public whisperdesk::insertion::probe_source {
public:
    whisperdesk::insertion::probe_snapshot next{};
    whisperdesk::insertion::observation_probe_result next_observation{};
    std::optional<whisperdesk::insertion::context_probe_result> next_context{};
    std::function<void(whisperdesk::insertion::probe_stage)> barrier{};
    std::uint32_t calls{},context_calls{},observation_calls{},release_calls{};
    whisperdesk::insertion::probe_snapshot inspect(whisperdesk::insertion::probe_stage stage,whisperdesk::insertion::operation_authority& authority, std::optional<whisperdesk::insertion::expected_target_identity> expected = std::nullopt) override { ++calls;if(barrier)barrier(stage);(void)authority;(void)expected;return next; }
    std::optional<whisperdesk::insertion::context_probe_result> read_context(const whisperdesk::insertion::probe_snapshot&,const whisperdesk::insertion_context::policy_snapshot& snapshot,whisperdesk::insertion::probe_stage stage,whisperdesk::insertion::operation_authority& authority) override {++context_calls;if(barrier)barrier(stage);if(!authority.is_open())return std::nullopt;if(next_context)return next_context;return whisperdesk::insertion::context_probe_result{whisperdesk::insertion_context::derive_preparation({{{},true,false,true},{{},true,false,true}},snapshot,{{whisperdesk::insertion_context::evidence_status::complete,u"notepad.exe"},{whisperdesk::insertion_context::evidence_status::complete,{}}}),{}};}
    whisperdesk::insertion::observation_probe_result observe(const whisperdesk::insertion::probe_snapshot&,std::u16string_view,whisperdesk::insertion::operation_authority& authority) override {++observation_calls;if(barrier)barrier(whisperdesk::insertion::probe_stage::observe);(void)authority;return next_observation;}
    void release_operation() noexcept override {++release_calls;next_context.reset();next_observation={};}
};
class counting_input_sink final : public whisperdesk::insertion::input_sink {
public:
    std::uint32_t calls{};
    std::uint32_t targeted_calls{};
    bool target_invoked{true};
    std::function<void()> target_barrier{};
    whisperdesk::insertion::probe_snapshot target{};
    std::u16string target_text{};
    std::optional<std::uint32_t> forced{};
    std::uint32_t submit(std::span<const whisperdesk::insertion::unicode_input_event> events) override { ++calls; return forced.value_or(static_cast<std::uint32_t>(events.size())); }
    bool replace_selection(const whisperdesk::insertion::probe_snapshot& value,std::u16string_view text,whisperdesk::insertion::operation_authority&) override {
        ++targeted_calls;target=value;target_text.assign(text);if(target_barrier)target_barrier();return target_invoked;
    }
};
class scripted_control_transport final:public whisperdesk::insertion::native_control_transport {
public:
    std::vector<std::uint8_t> bytes{};bool disconnected{};std::atomic_bool interrupted=false;std::atomic_uint32_t waits=0;std::size_t offset{};
    std::uint32_t available() override{if(disconnected)throw whisperdesk::insertion::protocol_error{};return static_cast<std::uint32_t>(bytes.size()-offset);}
    std::uint32_t read(std::span<std::uint8_t> out) override{if(disconnected||offset>=bytes.size())throw whisperdesk::insertion::protocol_error{};const auto remaining=bytes.size()-offset;const auto count=out.size()<remaining?out.size():remaining;std::ranges::copy_n(bytes.begin()+static_cast<std::ptrdiff_t>(offset),count,out.begin());offset+=count;return static_cast<std::uint32_t>(count);}
    void wait_tick() override{++waits;std::this_thread::yield();}
    void interrupt() noexcept override{interrupted=true;}
};
whisperdesk::insertion::observation_probe_result exact_observation(const whisperdesk::insertion::probe_snapshot& prepared,std::u16string_view text,int signed_order=-37){
    whisperdesk::insertion::exact_span_evidence evidence{};evidence.selection_collapsed=true;evidence.exact_utf16_extent=true;evidence.span_text_complete=true;evidence.left_guard_complete=true;evidence.right_guard_complete=true;evidence.original_anchor_comparison=0;evidence.origin_to_caret_comparison=signed_order;evidence.span_start_comparison=0;evidence.span_end_comparison=0;evidence.left_end_comparison=0;evidence.right_start_comparison=0;evidence.left_movement_units=-32;evidence.right_movement_units=32;evidence.span_read_limit=static_cast<std::uint32_t>(text.size());evidence.left_guard_read_limit=64;evidence.right_guard_read_limit=64;evidence.span.assign(text);evidence.left_guard=prepared.left_guard;evidence.right_guard=prepared.right_guard;return {true,std::move(evidence)};
}
whisperdesk::insertion_context::policy_snapshot default_policy(){return {1,true,{}};}
void bind_original_guard(whisperdesk::insertion::context_collector_queries& queries,const whisperdesk::insertion::probe_snapshot& original){
    queries.guard_origin=[](){return true;};queries.guard_left_move=[](){return true;};queries.guard_left_text=[&]()->std::optional<std::u16string>{return original.left_guard;};queries.guard_right_move=[](){return true;};queries.guard_right_text=[&]()->std::optional<std::u16string>{return original.right_guard;};
}
std::vector<std::uint8_t> context_body(const whisperdesk::insertion::uuid& target,const whisperdesk::insertion::uuid& snapshot){
    std::vector<std::uint8_t> body(37);whisperdesk::insertion::write_uuid(body,target);whisperdesk::insertion::write_uuid(std::span(body).subspan(16),snapshot);whisperdesk::insertion::write_u16(std::span(body).subspan(32),whisperdesk::insertion::rules_revision);body[34]=1;whisperdesk::insertion::write_u16(std::span(body).subspan(35),0);return body;
}
}

int main() {
    using namespace whisperdesk::insertion;
    // Automatic delivery chooses one adapter from capture evidence. Modern
    // fields use one Unicode batch; classic fields keep the addressed edit API.
    for(const bool modern:{false,true})for(const bool partial:{false,true}) {
        scripted_probe probe{};counting_input_sink sink{};
        probe.next.modern_editable_profile=modern;
        probe.next.exact_classic_edit_profile=!modern;probe.next.unicode_enabled_single_line=!modern;
        if(modern){probe.next.provider_process_id=22;probe.next.provider_creation_time=33;probe.next.element_runtime_id={4,5,6};}
        if(partial)sink.forced=1;
        classic_edit_candidate candidate(probe,sink,dispatch_mode::automatic_editable);
        operation_authority authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);
        const auto captured=candidate.capture(authority,expected_target_identity{1,1,1,1,1});assert(captured.accepted);
        assert(candidate.context(captured.snapshot,default_policy(),authority).accepted);
        const auto prepared=candidate.prepare(captured.snapshot,u"hello",authority);assert(prepared.accepted);
        const auto receipt=candidate.dispatch(prepared.snapshot,u"hello",authority);
        assert(receipt.kind==(modern?dispatch_decision_kind::submitted:dispatch_decision_kind::targeted_attempted));
        assert(sink.calls==(modern?1U:0U)&&sink.targeted_calls==(modern?0U:1U));
        probe.next_observation=exact_observation(prepared.snapshot,u"hello");
        assert((candidate.observe(prepared.snapshot,authority).kind==observation_decision_kind::confirmed)==(!modern||!partial));
        assert(candidate.dispatch(prepared.snapshot,u"hello",authority).kind==dispatch_decision_kind::refused);
        assert(sink.calls==(modern?1U:0U)&&sink.targeted_calls==(modern?0U:1U));
    }
    // Switching browser fields can preserve the same HWND and process. Provider
    // identity, caret/context, editability and modifier checks still must hold.
    for(int changed=0;changed<10;++changed) {
        scripted_probe probe{};counting_input_sink sink{};
        probe.next.modern_editable_profile=true;probe.next.exact_classic_edit_profile=false;
        probe.next.unicode_enabled_single_line=false;probe.next.provider_process_id=2;
        probe.next.provider_creation_time=3;probe.next.element_runtime_id={4,5};
        classic_edit_candidate candidate(probe,sink,dispatch_mode::automatic_editable);
        operation_authority authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);
        const auto captured=candidate.capture(authority);assert(captured.accepted);
        assert(candidate.context(captured.snapshot,default_policy(),authority).accepted);
        const auto prepared=candidate.prepare(captured.snapshot,u"hello",authority);assert(prepared.accepted);
        switch(changed){
            case 0:probe.next.element_runtime_id={4,6};break;
            case 1:++probe.next.provider_process_id;break;
            case 2:++probe.next.provider_creation_time;break;
            case 3:probe.next.modern_editable_profile=false;break;
            case 4:probe.next.protection_known_absent=false;break;
            case 5:probe.next.selection_collapsed=false;break;
            case 6:probe.next.left_guard=u"edited";break;
            case 7:probe.next.invocation_keys_released=false;break;
            case 8:probe.next.composition_known_absent=false;break;
            case 9:authority.close();break;
        }
        assert(candidate.dispatch(prepared.snapshot,u"hello",authority).kind==dispatch_decision_kind::refused);
        assert(sink.calls==0&&sink.targeted_calls==0);
    }
    for(const auto mode:{dispatch_mode::unicode_batch,dispatch_mode::target_addressed}) {
        scripted_probe probe{};counting_input_sink sink{};probe.next.modern_editable_profile=true;
        classic_edit_candidate candidate(probe,sink,mode);
        operation_authority authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);
        assert(!candidate.capture(authority).accepted&&sink.calls==0&&sink.targeted_calls==0);
    }
    // Invocation identity must match independently probed evidence in every field.
    for(int changed=0;changed<8;++changed) {
        scripted_probe probe{};counting_input_sink sink{};
        classic_edit_candidate candidate(probe,sink,dispatch_mode::target_addressed);
        operation_authority authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);
        expected_target_identity expected{1,1,1,1,1};
        if(changed==1)++probe.next.top_window;
        if(changed==2)++probe.next.focused_window;
        if(changed==3)++probe.next.process_id;
        if(changed==4)++probe.next.process_creation_time;
        if(changed==5)++probe.next.gui_thread_id;
        if(changed==6)expected.process_id=0;
        if(changed==7)probe.next.protection_known_absent=false;
        const auto result=candidate.capture(authority,expected);
        assert(result.accepted==(changed==0));
        assert(sink.calls==0&&sink.targeted_calls==0);
        if(changed>0&&changed<7)assert(result.reason==refusal_reason::stale_target);
        if(changed==7)assert(result.reason==refusal_reason::protected_target);
    }
    {
        scripted_probe probe{};counting_input_sink sink{};
        classic_edit_candidate keyboard_candidate(probe,sink);
        operation_authority authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);
        assert(!keyboard_candidate.capture(authority,expected_target_identity{1,1,1,1,1}).accepted);
    }
    // A targeted API receipt has no keyboard events. Confirmation still requires the original evidence.
    for(const bool confirmed:{false,true}) {
        scripted_probe target_probe{};counting_input_sink target_sink{};
        classic_edit_candidate target_candidate(target_probe,target_sink,dispatch_mode::target_addressed);
        operation_authority target_authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);
        target_probe.next.caret=4;target_probe.next.left_guard=u"left";target_probe.next.right_guard=u"right";
        const auto captured=target_candidate.capture(target_authority);
        assert(target_candidate.context(captured.snapshot,default_policy(),target_authority).accepted);
        const auto prepared_target=target_candidate.prepare(captured.snapshot,u"A\U0001f642",target_authority);
        assert(prepared_target.accepted);
        target_sink.target_barrier=[&]{assert(target_candidate.dispatch(prepared_target.snapshot,u"A\U0001f642",target_authority).kind==dispatch_decision_kind::refused);};
        const auto receipt=target_candidate.dispatch(prepared_target.snapshot,u"A\U0001f642",target_authority);
        assert(receipt.kind==dispatch_decision_kind::targeted_attempted&&receipt.accepted_events==0);
        assert(target_sink.calls==0&&target_sink.targeted_calls==1&&target_sink.target==prepared_target.snapshot&&target_sink.target_text==u"A\U0001f642");
        target_probe.next_observation=exact_observation(prepared_target.snapshot,u"A\U0001f642");
        if(!confirmed)target_probe.next_observation.evidence.right_guard=u"changed";
        assert((target_candidate.observe(prepared_target.snapshot,target_authority).kind==observation_decision_kind::confirmed)==confirmed);
        assert(target_probe.observation_calls==1&&target_sink.targeted_calls==1);
        assert(target_candidate.dispatch(prepared_target.snapshot,u"A\U0001f642",target_authority).kind==dispatch_decision_kind::refused);
        target_candidate.release_operation();
    }
    // Pre-call refusal and expiry after invocation are distinct, and neither permits a retry.
    for(const bool invoked:{false,true}) {
        scripted_probe target_probe{};counting_input_sink target_sink{};target_sink.target_invoked=invoked;
        classic_edit_candidate target_candidate(target_probe,target_sink,dispatch_mode::target_addressed);
        operation_authority target_authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);
        const auto captured=target_candidate.capture(target_authority);
        assert(target_candidate.context(captured.snapshot,default_policy(),target_authority).accepted);
        const auto prepared_target=target_candidate.prepare(captured.snapshot,u"timeout",target_authority);
        if(invoked)target_sink.target_barrier=[&]{target_authority.close();};
        const auto receipt=target_candidate.dispatch(prepared_target.snapshot,u"timeout",target_authority);
        assert(receipt.kind==(invoked?dispatch_decision_kind::targeted_attempted:dispatch_decision_kind::refused));
        assert(receipt.accepted_events==0&&target_sink.calls==0&&target_sink.targeted_calls==1);
        assert(target_candidate.observe(prepared_target.snapshot,target_authority).kind==observation_decision_kind::unconfirmed&&target_probe.observation_calls==0);
        assert(target_candidate.dispatch(prepared_target.snapshot,u"timeout",target_authority).kind==dispatch_decision_kind::refused&&target_sink.targeted_calls==1);
    }
    for(const bool invoked:{false,true}) {
        session target_session(random_uuid());const auto operation=random_uuid();
        const auto captured=target_session.capture(operation,1);const auto evidence=target_session.context(operation,1,captured);
        const auto prepared_target=target_session.prepare(operation,1,evidence,u"target");
        target_session.admit_dispatch(operation,1,prepared_target,u"target");
        unsigned invocations=0;
        assert(target_session.consume_targeted_dispatch(operation,1,prepared_target,u"target",[&]{
            ++invocations;
            assert(throws_protocol([&]{target_session.admit_dispatch(operation,1,prepared_target,u"target");}));
            return invoked;
        })==invoked);
        assert(invocations==1);
        assert(throws_protocol([&]{target_session.consume_targeted_dispatch(operation,1,prepared_target,u"target",[]{return true;});}));
        if(invoked){target_session.admit_observe(operation,1,prepared_target);target_session.complete_observe(operation,1);}
        else assert(throws_protocol([&]{target_session.admit_observe(operation,1,prepared_target);}));
    }
    assert(validate_unicode(u"A\U0001f642").event_count == 6);
    {
        session cancelled_target(random_uuid());const auto operation=random_uuid();
        const auto captured=cancelled_target.capture(operation,1);const auto evidence=cancelled_target.context(operation,1,captured);
        const auto prepared_target=cancelled_target.prepare(operation,1,evidence,u"old");
        cancelled_target.admit_dispatch(operation,1,prepared_target,u"old");
        assert(cancelled_target.consume_targeted_dispatch(operation,1,prepared_target,u"old",[&]{cancelled_target.close(operation,1);return true;}));
        const auto next=random_uuid();const auto next_capture=cancelled_target.capture(next,2);const auto next_evidence=cancelled_target.context(next,2,next_capture);
        const auto next_prepared=cancelled_target.prepare(next,2,next_evidence,u"new");
        assert(cancelled_target.consume_dispatch(next,2,next_prepared,u"new",[]{return 0u;})==0);
        assert(throws_protocol([&]{cancelled_target.admit_observe(next,2,next_prepared);}));
    }
    assert(throws_protocol([] { (void)validate_unicode(u""); }));
    assert(throws_protocol([] { (void)validate_unicode(std::u16string(1, static_cast<char16_t>(0xd800))); }));
    assert(throws_protocol([] { (void)validate_unicode(u"line\n"); }));
    bounded_guard_evidence guards{true,true,true,false,false,u"",u"\U0001f642"};
    assert(complete_bounded_guard_evidence(guards));
    guards.left_clone_present=false;assert(!complete_bounded_guard_evidence(guards));guards.left_clone_present=true;
    guards.right_clone_present=false;assert(!complete_bounded_guard_evidence(guards));guards.right_clone_present=true;
    guards.selection_mode_single=false;assert(!complete_bounded_guard_evidence(guards));guards.selection_mode_single=true;
    guards.left=std::u16string(1,static_cast<char16_t>(0xd800));assert(!complete_bounded_guard_evidence(guards));
    guards.left=std::u16string(1,static_cast<char16_t>(0xdc00));assert(!complete_bounded_guard_evidence(guards));
    guards.left.clear();guards.right_truncated=true;assert(!complete_bounded_guard_evidence(guards));guards.right_truncated=false;
    operation_authority identity_authority(uuid::parse("90909090-abab-4cde-8f01-23456789abcd"),1,std::chrono::steady_clock::now()+std::chrono::seconds(5));
    target_identity_snapshot identity{11,22,33,44,55,66,true};std::uint32_t identity_reads=0,guard_reads=0;std::u16string strict_left,strict_right;
    identity_query initial_identity=[&](target_identity_snapshot& value){++identity_reads;value=identity;return false;};guard_query scripted_guards=[&](std::u16string& left,std::u16string& right){++guard_reads;left=u"left";right=u"right";return true;};identity_query final_identity=[&](target_identity_snapshot& value){++identity_reads;value=identity;return true;};
    assert(!collect_strict_guard(identity_authority,initial_identity,scripted_guards,final_identity,strict_left,strict_right)&&guard_reads==0&&identity_reads==1);
    initial_identity=[&](target_identity_snapshot& value){++identity_reads;value=identity;return true;};identity_reads=guard_reads=0;auto changed_identity=identity;changed_identity.process_creation_time++;final_identity=[&](target_identity_snapshot& value){++identity_reads;value=changed_identity;return true;};assert(!collect_strict_guard(identity_authority,initial_identity,scripted_guards,final_identity,strict_left,strict_right)&&guard_reads==1);
    changed_identity=identity;changed_identity.process_id++;final_identity=[&](target_identity_snapshot& value){value=changed_identity;return true;};assert(!collect_strict_guard(identity_authority,initial_identity,scripted_guards,final_identity,strict_left,strict_right));
    changed_identity=identity;changed_identity.retained_element_same=false;final_identity=[&](target_identity_snapshot& value){value=changed_identity;return true;};assert(!collect_strict_guard(identity_authority,initial_identity,scripted_guards,final_identity,strict_left,strict_right));
    final_identity=[&](target_identity_snapshot& value){value=identity;return true;};assert(collect_strict_guard(identity_authority,initial_identity,scripted_guards,final_identity,strict_left,strict_right)&&strict_left==u"left"&&strict_right==u"right");
    exact_span_evidence observed_evidence{};std::uint32_t observation_reads=0;identity_reads=0;
    observation_read_query observation_read=[&](exact_span_evidence& value){++observation_reads;value=exact_observation({},u"ok").evidence;return true;};
    initial_identity=[&](target_identity_snapshot& value){++identity_reads;value=identity;return false;};
    assert(!collect_strict_observation(identity_authority,initial_identity,observation_read,final_identity,observed_evidence)&&observation_reads==0&&identity_reads==1);
    initial_identity=[&](target_identity_snapshot& value){++identity_reads;value=identity;return true;};changed_identity=identity;changed_identity.process_creation_time++;final_identity=[&](target_identity_snapshot& value){++identity_reads;value=changed_identity;return true;};observation_reads=identity_reads=0;
    assert(!collect_strict_observation(identity_authority,initial_identity,observation_read,final_identity,observed_evidence)&&observation_reads==1&&identity_reads==2);
    final_identity=[&](target_identity_snapshot& value){++identity_reads;value=identity;return true;};observation_reads=identity_reads=0;
    assert(collect_strict_observation(identity_authority,initial_identity,observation_read,final_identity,observed_evidence)&&observation_reads==1&&identity_reads==2);

    operation_authority caption_boundary_authority(random_uuid(),1,std::chrono::steady_clock::now()+std::chrono::seconds(5));
    probe_snapshot context_original{};context_original.left_guard=u"stable-left";context_original.right_guard=u"stable-right";
    context_collector_queries caption_boundary{};std::uint32_t caption_lengths=0,caption_texts=0;
    bind_original_guard(caption_boundary,context_original);
    caption_boundary.safety=[](context_read_step step){return step!=context_read_step::caption_text;};
    caption_boundary.process_image=[](){return whisperdesk::insertion_context::observed_text{whisperdesk::insertion_context::evidence_status::complete,u"mystery.exe"};};
    caption_boundary.caption_length=[&]()->std::optional<std::uint32_t>{++caption_lengths;return 4;};
    caption_boundary.caption_text=[&](std::uint32_t)->std::optional<std::u16string>{++caption_texts;return u"safe";};
    assert(!collect_bounded_context(context_original,default_policy(),caption_boundary_authority,caption_boundary)&&caption_lengths==1&&caption_texts==0);

    operation_authority cancelled_boundary_authority(random_uuid(),1,std::chrono::steady_clock::now()+std::chrono::seconds(5));
    context_collector_queries cancelled_boundary=caption_boundary;caption_lengths=caption_texts=0;
    cancelled_boundary.safety=[&](context_read_step step){if(step==context_read_step::caption_text)cancelled_boundary_authority.close();return true;};
    assert(!collect_bounded_context(context_original,default_policy(),cancelled_boundary_authority,cancelled_boundary)&&caption_lengths==1&&caption_texts==0);

    operation_authority changed_process_authority(random_uuid(),1,std::chrono::steady_clock::now()+std::chrono::seconds(5));
    context_collector_queries changed_process=caption_boundary;std::uint32_t process_reads=0;bool same_process=true;
    changed_process.safety=[&](context_read_step step){if(step==context_read_step::process_image)same_process=false;return same_process;};changed_process.process_image=[&](){++process_reads;return whisperdesk::insertion_context::observed_text{whisperdesk::insertion_context::evidence_status::complete,u"mystery.exe"};};
    assert(!collect_bounded_context(context_original,default_policy(),changed_process_authority,changed_process)&&process_reads==0);

    operation_authority cursor_boundary_authority(random_uuid(),1,std::chrono::steady_clock::now()+std::chrono::seconds(5));
    context_collector_queries cursor_boundary{};std::uint32_t left_text_reads=0,right_moves=0;
    bind_original_guard(cursor_boundary,context_original);
    cursor_boundary.safety=[](context_read_step step){return step!=context_read_step::cursor_left_text;};
    cursor_boundary.process_image=[](){return whisperdesk::insertion_context::observed_text{whisperdesk::insertion_context::evidence_status::complete,u"notepad.exe"};};
    cursor_boundary.caption_length=[]()->std::optional<std::uint32_t>{return 0;};cursor_boundary.caption_text=[](std::uint32_t)->std::optional<std::u16string>{return std::u16string{};};
    cursor_boundary.cursor_origin=[](){return true;};cursor_boundary.cursor_left_move=[](){return true;};cursor_boundary.cursor_left_compare=[]()->std::optional<context_window_evidence>{return context_window_evidence{};};cursor_boundary.cursor_left_text=[&]()->std::optional<whisperdesk::insertion_context::context_side>{++left_text_reads;return whisperdesk::insertion_context::context_side{};};cursor_boundary.cursor_right_move=[&](){++right_moves;return true;};cursor_boundary.cursor_right_compare=[]()->std::optional<context_window_evidence>{return context_window_evidence{};};cursor_boundary.cursor_right_text=[]()->std::optional<whisperdesk::insertion_context::context_side>{return whisperdesk::insertion_context::context_side{};};
    assert(!collect_bounded_context(context_original,default_policy(),cursor_boundary_authority,cursor_boundary)&&left_text_reads==0&&right_moves==0);

    operation_authority endpoint_authority(random_uuid(),1,std::chrono::steady_clock::now()+std::chrono::seconds(5));
    context_collector_queries endpoint_queries{};bind_original_guard(endpoint_queries,context_original);endpoint_queries.safety=[](context_read_step){return true;};endpoint_queries.process_image=cursor_boundary.process_image;endpoint_queries.caption_length=cursor_boundary.caption_length;endpoint_queries.caption_text=cursor_boundary.caption_text;endpoint_queries.cursor_origin=[](){return true;};endpoint_queries.cursor_left_move=[](){return true;};endpoint_queries.cursor_right_move=[](){return true;};
    endpoint_queries.cursor_left_compare=[]()->std::optional<context_window_evidence>{return context_window_evidence{{},-3,0,0};};endpoint_queries.cursor_left_text=[]()->std::optional<whisperdesk::insertion_context::context_side>{return whisperdesk::insertion_context::context_side{u"   ",true,true,true};};
    endpoint_queries.cursor_right_compare=[]()->std::optional<context_window_evidence>{return context_window_evidence{{},1,-1,0};};endpoint_queries.cursor_right_text=[]()->std::optional<whisperdesk::insertion_context::context_side>{return whisperdesk::insertion_context::context_side{u")",true,true,false};};
    const auto endpoint_result=collect_bounded_context(context_original,default_policy(),endpoint_authority,endpoint_queries);assert(endpoint_result&&endpoint_result->evidence.cursor_collected&&endpoint_result->preparation.facts.sentence==whisperdesk::insertion_context::sentence_boundary::start&&endpoint_result->preparation.facts.leading==whisperdesk::insertion_context::separator_boundary::suppress&&endpoint_result->preparation.facts.trailing==whisperdesk::insertion_context::separator_boundary::suppress);
    operation_authority clipped_authority(random_uuid(),1,std::chrono::steady_clock::now()+std::chrono::seconds(5));endpoint_queries.cursor_left_compare=[]()->std::optional<context_window_evidence>{return context_window_evidence{{},-32,1,0};};
    const auto clipped_result=collect_bounded_context(context_original,default_policy(),clipped_authority,endpoint_queries);assert(clipped_result&&clipped_result->preparation.facts.sentence==whisperdesk::insertion_context::sentence_boundary::unknown);

    operation_authority cancelled_guard_authority(random_uuid(),1,std::chrono::steady_clock::now()+std::chrono::seconds(5));context_collector_queries cancelled_guard{};std::uint32_t cancelled_guard_text=0;cancelled_guard.safety=[](context_read_step){return true;};cancelled_guard.guard_origin=[](){return true;};cancelled_guard.guard_left_move=[&](){cancelled_guard_authority.close();return true;};cancelled_guard.guard_left_text=[&]()->std::optional<std::u16string>{++cancelled_guard_text;return context_original.left_guard;};cancelled_guard.guard_right_move=[](){return true;};cancelled_guard.guard_right_text=[&]()->std::optional<std::u16string>{return context_original.right_guard;};
    assert(!collect_bounded_context(context_original,default_policy(),cancelled_guard_authority,cancelled_guard)&&cancelled_guard_text==0);

    scripted_now=std::chrono::steady_clock::time_point{};operation_authority expired_guard_authority(random_uuid(),1,scripted_now+std::chrono::milliseconds(1),read_scripted_now);context_collector_queries expired_guard{};std::uint32_t expired_guard_text=0;expired_guard.safety=[](context_read_step){return true;};expired_guard.guard_origin=[](){return true;};expired_guard.guard_left_move=[](){scripted_now+=std::chrono::milliseconds(2);return true;};expired_guard.guard_left_text=[&]()->std::optional<std::u16string>{++expired_guard_text;return context_original.left_guard;};expired_guard.guard_right_move=[](){return true;};expired_guard.guard_right_text=[&]()->std::optional<std::u16string>{return context_original.right_guard;};
    assert(!collect_bounded_context(context_original,default_policy(),expired_guard_authority,expired_guard)&&expired_guard_text==0);

    for(const bool protection_change:{true,false}){operation_authority changed_guard_authority(random_uuid(),1,std::chrono::steady_clock::now()+std::chrono::seconds(5));context_collector_queries changed_guard{};bool protection_absent=true,identity_same=true;std::uint32_t changed_guard_text=0;changed_guard.safety=[&](context_read_step){return protection_absent&&identity_same;};changed_guard.guard_origin=[](){return true;};changed_guard.guard_left_move=[&](){if(protection_change)protection_absent=false;else identity_same=false;return true;};changed_guard.guard_left_text=[&]()->std::optional<std::u16string>{++changed_guard_text;return context_original.left_guard;};changed_guard.guard_right_move=[](){return true;};changed_guard.guard_right_text=[&]()->std::optional<std::u16string>{return context_original.right_guard;};assert(!collect_bounded_context(context_original,default_policy(),changed_guard_authority,changed_guard)&&changed_guard_text==0);}

    operation_authority compare_boundary_authority(random_uuid(),1,std::chrono::steady_clock::now()+std::chrono::seconds(5));auto compare_boundary=endpoint_queries;bool compare_identity=true;std::uint32_t compare_text_reads=0;compare_boundary.safety=[&](context_read_step){return compare_identity;};compare_boundary.cursor_left_compare=[&]()->std::optional<context_window_evidence>{compare_identity=false;return context_window_evidence{{},-3,0,0};};compare_boundary.cursor_left_text=[&]()->std::optional<whisperdesk::insertion_context::context_side>{++compare_text_reads;return whisperdesk::insertion_context::context_side{u"safe",true,true,false};};
    assert(!collect_bounded_context(context_original,default_policy(),compare_boundary_authority,compare_boundary)&&compare_text_reads==0);

    for(const bool protection_change:{true,false}){
        operation_authority provider_change_authority(random_uuid(),1,std::chrono::steady_clock::now()+std::chrono::seconds(5));context_collector_queries provider_change{};bind_original_guard(provider_change,context_original);
        bool protection_absent=true,focus_same=true,provider_called=false,final_validation_called=false;std::uint32_t raw_text_reads=0;
        context_safety_queries provider_change_safety{};
        provider_change_safety.initial_target_protection=[&](){return protection_absent&&focus_same;};
        provider_change_safety.provider_origin=[](){return true;};
        provider_change_safety.remaining_non_provider_safety=[](){return true;};
        provider_change_safety.provider_composition=[&](){provider_called=true;if(protection_change)protection_absent=false;else focus_same=false;return context_composition_state::inactive;};
        provider_change_safety.final_target_protection=[&](){final_validation_called=true;return protection_absent&&focus_same;};
        provider_change.safety=[&](context_read_step step){return step!=context_read_step::guard_left_text||validate_context_read_safety(provider_change_authority,provider_change_safety);};
        provider_change.guard_left_text=[&]()->std::optional<std::u16string>{++raw_text_reads;return context_original.left_guard;};
        assert(!collect_bounded_context(context_original,default_policy(),provider_change_authority,provider_change)&&provider_called&&final_validation_called&&raw_text_reads==0);
    }

    operation_authority active_composition_authority(random_uuid(),1,std::chrono::steady_clock::now()+std::chrono::seconds(5));context_collector_queries active_composition{};bind_original_guard(active_composition,context_original);bool imm_empty_checked=false,final_after_composition=false;std::uint32_t composition_text_reads=0;
    context_safety_queries active_composition_safety{};active_composition_safety.initial_target_protection=[](){return true;};active_composition_safety.provider_origin=[](){return true;};active_composition_safety.remaining_non_provider_safety=[&](){imm_empty_checked=true;return true;};active_composition_safety.provider_composition=[](){return context_composition_state::active;};active_composition_safety.final_target_protection=[&](){final_after_composition=true;return true;};
    active_composition.safety=[&](context_read_step step){return step!=context_read_step::guard_left_text||validate_context_read_safety(active_composition_authority,active_composition_safety);};active_composition.guard_left_text=[&]()->std::optional<std::u16string>{++composition_text_reads;return context_original.left_guard;};
    assert(!collect_bounded_context(context_original,default_policy(),active_composition_authority,active_composition)&&imm_empty_checked&&!final_after_composition&&composition_text_reads==0);

    for(const auto composition_state:{context_composition_state::unavailable,context_composition_state::inactive}){
        operation_authority permitted_composition_authority(random_uuid(),1,std::chrono::steady_clock::now()+std::chrono::seconds(5));bool final_validation_called=false;context_safety_queries permitted_composition{};
        permitted_composition.initial_target_protection=[](){return true;};permitted_composition.provider_origin=[](){return true;};permitted_composition.remaining_non_provider_safety=[](){return true;};permitted_composition.provider_composition=[=](){return composition_state;};permitted_composition.final_target_protection=[&](){final_validation_called=true;return true;};
        assert(validate_context_read_safety(permitted_composition_authority,permitted_composition)&&final_validation_called);
    }

    session state(uuid::parse("ffeeddcc-bbaa-9988-7766-554433221100"));
    const auto op = uuid::parse("00112233-4455-6677-8899-aabbccddeeff");
    const auto target = state.capture(op, 1);
    const auto evidence = state.context(op, 1, target);
    const auto prepared = state.prepare(op, 1, evidence, u"ok");
    int calls = 0;
    assert(state.consume_dispatch(op, 1, prepared, u"ok", [&] { ++calls; return 4u; }) == 4);
    assert(throws_protocol([&] { (void)state.consume_dispatch(op, 1, prepared, u"ok", [&] { ++calls; return 4u; }); }));
    assert(calls == 1);
    state.admit_observe(op,1,prepared);state.complete_observe(op,1);
    assert(throws_protocol([&] { (void)state.capture(op, 1); }));

    session partial_state(uuid::parse("12345678-90ab-4cde-8f01-23456789abcd"));const auto partial_operation=uuid::parse("22345678-90ab-4cde-8f01-23456789abcd");const auto partial_target=partial_state.capture(partial_operation,1);const auto partial_evidence=partial_state.context(partial_operation,1,partial_target);const auto partial_prepared=partial_state.prepare(partial_operation,1,partial_evidence,u"partial");assert(partial_state.consume_dispatch(partial_operation,1,partial_prepared,u"partial",[]{return 2u;})==2);assert(throws_protocol([&]{partial_state.admit_observe(partial_operation,1,partial_prepared);}));

    scripted_now = std::chrono::steady_clock::time_point{};
    session leased(uuid::parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee"), read_scripted_now);
    const auto leased_operation = uuid::parse("11111111-2222-4333-8444-555555555555");
    const auto leased_target = leased.capture(leased_operation, 1);
    scripted_now += std::chrono::minutes(30);
    assert(throws_protocol([&] { (void)leased.context(leased_operation, 1, leased_target); }));

    scripted_now = std::chrono::steady_clock::time_point{};
    session reusable(uuid::parse("99999999-8888-4777-8666-555555555555"), read_scripted_now);
    const auto first_operation = uuid::parse("aaaaaaaa-1111-4222-8333-bbbbbbbbbbbb");
    (void)reusable.capture(first_operation, 1);
    reusable.close(first_operation, 1);
    const auto second_operation = uuid::parse("cccccccc-4444-4555-8666-dddddddddddd");
    assert(!reusable.capture(second_operation, 2).empty());
    assert(throws_protocol([&] { (void)reusable.capture(uuid::parse("eeeeeeee-7777-4888-8999-ffffffffffff"), 2); }));

    session phase_guard(uuid::parse("31313131-4242-4535-8646-575757575757"),read_scripted_now);
    const auto phase_operation=uuid::parse("32323232-4343-4646-8757-686868686868");
    auto phase_authority=phase_guard.admit_capture(phase_operation,1,scripted_now+std::chrono::seconds(1));
    const auto phase_target=phase_guard.complete_capture(phase_operation,1);
    context_request_payload wrong_context{random_uuid(),random_uuid(),default_policy()};
    assert(throws_protocol([&]{phase_guard.admit_context(phase_operation,1,wrong_context,scripted_now+std::chrono::seconds(1),scripted_now);}));
    context_request_payload phase_context{phase_target,random_uuid(),default_policy()};
    phase_guard.admit_context(phase_operation,1,phase_context,scripted_now+std::chrono::seconds(1),scripted_now);
    assert(throws_protocol([&]{phase_guard.admit_context(phase_operation,1,phase_context,scripted_now+std::chrono::seconds(1),scripted_now);}));
    const whisperdesk::insertion_context::preparation_result phase_result{{whisperdesk::insertion_context::sentence_boundary::start,whisperdesk::insertion_context::separator_boundary::suppress,whisperdesk::insertion_context::separator_boundary::suppress},{whisperdesk::insertion_context::cleanup_category::generic,whisperdesk::insertion_context::cleanup_mode::dictation,whisperdesk::insertion_context::exact_text_reason::none,0}};
    const auto phase_evidence=phase_guard.complete_context(phase_operation,1,phase_result);
    assert(throws_protocol([&]{phase_guard.admit_context(phase_operation,1,phase_context,scripted_now+std::chrono::seconds(1),scripted_now);}));
    assert(throws_protocol([&]{phase_guard.admit_prepare(phase_operation,1,phase_target,scripted_now+std::chrono::seconds(1));}));
    phase_guard.admit_prepare(phase_operation,1,phase_evidence,scripted_now+std::chrono::seconds(1));
    assert(throws_protocol([&]{phase_guard.admit_prepare(phase_operation,1,phase_evidence,scripted_now+std::chrono::seconds(1));}));
    (void)phase_guard.complete_prepare(phase_operation,1,phase_evidence,u"one use");
    assert(throws_protocol([&]{(void)phase_guard.complete_prepare(phase_operation,1,phase_evidence,u"one use");}));

    session reused_request_context(uuid::parse("41111111-2222-4333-8444-555555555555"),read_scripted_now);
    const auto reused_context_operation=uuid::parse("42222222-3333-4444-8555-666666666666");
    const auto reused_context_request=uuid::parse("43333333-4444-4555-8666-777777777777");
    frame reused_capture_frame{message_kind::capture,reused_context_operation,1,reused_context_request,reused_request_context.epoch(),1000,{}};
    (void)admit_host_command(reused_request_context,reused_capture_frame,scripted_now);
    const auto reused_context_target=reused_request_context.complete_capture(reused_context_operation,1);
    frame duplicate_context_request{message_kind::context,reused_context_operation,1,reused_context_request,reused_request_context.epoch(),1000,context_body(reused_context_target,random_uuid())};
    assert(throws_protocol([&]{(void)admit_host_command(reused_request_context,duplicate_context_request,scripted_now);}));

    session reused_request_prepare(uuid::parse("44444444-5555-4666-8777-888888888888"),read_scripted_now);
    const auto reused_prepare_operation=uuid::parse("45555555-6666-4777-8888-999999999999");
    const auto capture_request=random_uuid();
    frame unique_capture_frame{message_kind::capture,reused_prepare_operation,1,capture_request,reused_request_prepare.epoch(),1000,{}};
    (void)admit_host_command(reused_request_prepare,unique_capture_frame,scripted_now);
    const auto reused_prepare_target=reused_request_prepare.complete_capture(reused_prepare_operation,1);
    const auto reused_prepare_request=random_uuid();
    frame unique_context_frame{message_kind::context,reused_prepare_operation,1,reused_prepare_request,reused_request_prepare.epoch(),1000,context_body(reused_prepare_target,random_uuid())};
    (void)admit_host_command(reused_request_prepare,unique_context_frame,scripted_now);
    const auto reused_prepare_evidence=reused_request_prepare.complete_context(reused_prepare_operation,1,phase_result);
    frame duplicate_prepare_request{message_kind::prepare,reused_prepare_operation,1,reused_prepare_request,reused_request_prepare.epoch(),1000,text_body(reused_prepare_evidence,u"reuse")};
    assert(throws_protocol([&]{(void)admit_host_command(reused_request_prepare,duplicate_prepare_request,scripted_now);}));

    session cancelled_context(uuid::parse("33333333-4444-4757-8868-797979797979"),read_scripted_now);
    const auto cancelled_context_operation=uuid::parse("34343434-4545-4868-8979-8a8a8a8a8a8a");
    auto cancelled_context_authority=cancelled_context.admit_capture(cancelled_context_operation,1,scripted_now+std::chrono::seconds(1));
    const auto cancelled_context_target=cancelled_context.complete_capture(cancelled_context_operation,1);
    context_request_payload cancelled_context_payload{cancelled_context_target,random_uuid(),default_policy()};
    cancelled_context.admit_context(cancelled_context_operation,1,cancelled_context_payload,scripted_now+std::chrono::seconds(1),scripted_now);
    const auto cancelled_context_request=random_uuid();const auto cancelled_context_control=random_uuid();cancelled_context.note_ordinary(cancelled_context_request,cancelled_context_operation,1);
    cancelled_context.cancel(cancelled_context_operation,1,cancelled_context_control,cancelled_context_request);
    assert(!cancelled_context_authority->is_open());
    assert(throws_protocol([&]{(void)cancelled_context.complete_context(cancelled_context_operation,1,phase_result);}));

    session cancelled_prepare(uuid::parse("37373737-4848-4b9b-8cac-bdbdbdbdbdbd"),read_scripted_now);
    const auto cancelled_prepare_operation=uuid::parse("38383838-4949-4cac-8dbd-cececececece");
    auto cancelled_prepare_authority=cancelled_prepare.admit_capture(cancelled_prepare_operation,1,scripted_now+std::chrono::seconds(1));
    const auto cancelled_prepare_target=cancelled_prepare.complete_capture(cancelled_prepare_operation,1);
    context_request_payload cancelled_prepare_payload{cancelled_prepare_target,random_uuid(),default_policy()};
    cancelled_prepare.admit_context(cancelled_prepare_operation,1,cancelled_prepare_payload,scripted_now+std::chrono::seconds(1),scripted_now);
    const auto cancelled_prepare_evidence=cancelled_prepare.complete_context(cancelled_prepare_operation,1,phase_result);
    cancelled_prepare.admit_prepare(cancelled_prepare_operation,1,cancelled_prepare_evidence,scripted_now+std::chrono::seconds(1));
    const auto cancelled_prepare_request=random_uuid();const auto cancelled_prepare_control=random_uuid();cancelled_prepare.note_ordinary(cancelled_prepare_request,cancelled_prepare_operation,1);
    cancelled_prepare.cancel(cancelled_prepare_operation,1,cancelled_prepare_control,cancelled_prepare_request);
    assert(!cancelled_prepare_authority->is_open());
    assert(throws_protocol([&]{(void)cancelled_prepare.complete_prepare(cancelled_prepare_operation,1,cancelled_prepare_evidence,u"late");}));

    session expired_context(uuid::parse("35353535-4646-4979-8a8a-9b9b9b9b9b9b"),read_scripted_now);
    const auto expired_context_operation=uuid::parse("36363636-4747-4a8a-8b9b-acacacacacac");
    auto expired_context_authority=expired_context.admit_capture(expired_context_operation,1,scripted_now+std::chrono::seconds(1));
    const auto expired_context_target=expired_context.complete_capture(expired_context_operation,1);
    context_request_payload expired_context_payload{expired_context_target,random_uuid(),default_policy()};
    expired_context.admit_context(expired_context_operation,1,expired_context_payload,scripted_now+std::chrono::milliseconds(100),scripted_now);
    scripted_now+=std::chrono::milliseconds(100);
    assert(throws_protocol([&]{(void)expired_context.complete_context(expired_context_operation,1,phase_result);}));
    scripted_now=std::chrono::steady_clock::time_point{};

    scripted_now = std::chrono::steady_clock::time_point{};
    session admitted(uuid::parse("12121212-3434-4567-8899-abcdefabcdef"), read_scripted_now);
    const auto admitted_operation = uuid::parse("01010101-2323-4454-8787-898989898989");
    auto authority = admitted.admit_capture(admitted_operation, 1, scripted_now + std::chrono::seconds(1));
    admitted.refuse_capture(admitted_operation, 1);
    assert(throws_protocol([&] { (void)admitted.admit_capture(uuid::parse("02020202-3434-4565-8989-909090909090"), 1, scripted_now + std::chrono::seconds(1)); }));
    authority = admitted.admit_capture(uuid::parse("03030303-4545-4676-8a8a-a1a1a1a1a1a1"), 2, scripted_now + std::chrono::seconds(1));
    const auto admitted_target = admitted.complete_capture(authority->operation(), 2);
    ::scripted_probe admission_probe{};const auto admission_request=uuid::parse("04040404-5656-4787-8b8b-b2b2b2b2b2b2");
    frame wrong_prepare{message_kind::prepare,authority->operation(),2,admission_request,admitted.epoch(),1000,text_body(random_uuid(),u"ok")};
    assert(throws_protocol([&] { (void)admit_host_command(admitted,wrong_prepare,scripted_now); }));assert(admission_probe.calls==0);
    context_request_payload admitted_context{admitted_target,random_uuid(),default_policy()};admitted.admit_context(authority->operation(),2,admitted_context,scripted_now+std::chrono::seconds(1),scripted_now);const auto admitted_evidence=admitted.complete_context(authority->operation(),2,{{whisperdesk::insertion_context::sentence_boundary::start,whisperdesk::insertion_context::separator_boundary::suppress,whisperdesk::insertion_context::separator_boundary::suppress},{whisperdesk::insertion_context::cleanup_category::generic,whisperdesk::insertion_context::cleanup_mode::dictation,whisperdesk::insertion_context::exact_text_reason::none,0}});
    admitted.admit_prepare(authority->operation(), 2, admitted_evidence,scripted_now+std::chrono::seconds(1));
    const auto admitted_prepared = admitted.complete_prepare(authority->operation(), 2, admitted_evidence, u"ok");
    frame early_observe{message_kind::observe,authority->operation(),2,uuid::parse("05050505-6767-4898-8c8c-c3c3c3c3c3c3"),admitted.epoch(),2000,token_body(admitted_prepared)};
    assert(throws_protocol([&] { (void)admit_host_command(admitted,early_observe,scripted_now); }));assert(admission_probe.calls==0);
    admitted.admit_dispatch(authority->operation(), 2, admitted_prepared, u"ok");
    (void)admitted.consume_dispatch(authority->operation(), 2, admitted_prepared, u"ok", [] { return 4u; });
    frame wrong_observe{message_kind::observe,authority->operation(),2,uuid::parse("06060606-7878-49a9-8d8d-d4d4d4d4d4d4"),admitted.epoch(),2000,token_body(random_uuid())};
    assert(throws_protocol([&] { (void)admit_host_command(admitted,wrong_observe,scripted_now); }));assert(admission_probe.calls==0);
    admitted.admit_observe(authority->operation(), 2, admitted_prepared);
    admitted.complete_observe(authority->operation(), 2);

    session cancelled(uuid::parse("abababab-cdcd-4efe-8123-456789abcdef"), read_scripted_now);
    const auto cancelled_operation = uuid::parse("10101010-2020-4030-8040-505050505050");
    auto cancelled_authority = cancelled.admit_capture(cancelled_operation, 1, scripted_now + std::chrono::seconds(1));
    const auto cancelled_target=cancelled.complete_capture(cancelled_operation,1);
    const auto ordinary_request = uuid::parse("20202020-3030-4040-8050-606060606060");
    const auto cancel_request = uuid::parse("30303030-4040-4050-8060-707070707070");
    cancelled.note_ordinary(ordinary_request);
    assert(throws_protocol([&] { cancelled.cancel(cancelled_operation, 1, ordinary_request, ordinary_request); }));
    cancelled.cancel(cancelled_operation, 1, cancel_request, ordinary_request);
    assert(!cancelled_authority->is_open());
    context_request_payload cancelled_context_after_close{cancelled_target,random_uuid(),default_policy()};assert(throws_protocol([&]{cancelled.admit_context(cancelled_operation,1,cancelled_context_after_close,scripted_now+std::chrono::seconds(1),scripted_now);}));
    const auto second_cancel_request=uuid::parse("40404040-5050-4060-8070-808080808080");
    assert(throws_protocol([&] { cancelled.cancel(cancelled_operation, 1, second_cancel_request, ordinary_request); }));
    assert(throws_protocol([&] { cancelled.cancel(cancelled_operation, 1, cancel_request, ordinary_request); }));

    ::scripted_probe unsafe_probe{};unsafe_probe.next.protection_known_absent=false;::counting_input_sink unsafe_sink{};classic_edit_candidate unsafe_candidate(unsafe_probe,unsafe_sink);operation_authority unsafe_authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);const auto unsafe_capture=unsafe_candidate.capture(unsafe_authority);assert(!unsafe_capture.accepted);assert(!unsafe_candidate.context(unsafe_capture.snapshot,default_policy(),unsafe_authority).accepted&&unsafe_probe.context_calls==0&&unsafe_sink.calls==0);unsafe_candidate.release_operation();assert(unsafe_probe.release_calls==1);
    ::scripted_probe closing_context_probe{};::counting_input_sink closing_context_sink{};classic_edit_candidate closing_context_candidate(closing_context_probe,closing_context_sink);operation_authority closing_context_authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);const auto closing_context_capture=closing_context_candidate.capture(closing_context_authority);closing_context_probe.barrier=[&](probe_stage stage){if(stage==probe_stage::context&&closing_context_probe.context_calls==1)closing_context_authority.close();};assert(!closing_context_candidate.context(closing_context_capture.snapshot,default_policy(),closing_context_authority).accepted&&closing_context_probe.context_calls==1&&closing_context_sink.calls==0);closing_context_candidate.release_operation();assert(closing_context_probe.release_calls==1);
    ::scripted_probe mismatch_probe{};::counting_input_sink mismatch_sink{};classic_edit_candidate mismatch_candidate(mismatch_probe,mismatch_sink);operation_authority mismatch_authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);const auto mismatch_capture=mismatch_candidate.capture(mismatch_authority);const auto mismatch_context=mismatch_candidate.context(mismatch_capture.snapshot,default_policy(),mismatch_authority);assert(mismatch_context.accepted);mismatch_probe.next_context=context_probe_result{whisperdesk::insertion_context::preparation_result{{whisperdesk::insertion_context::sentence_boundary::continuation,whisperdesk::insertion_context::separator_boundary::permit,whisperdesk::insertion_context::separator_boundary::permit},mismatch_context.preparation.policy},{}};assert(!mismatch_candidate.prepare(mismatch_capture.snapshot,u"changed",mismatch_authority).accepted&&mismatch_sink.calls==0);
    ::scripted_probe evidence_probe{};::counting_input_sink evidence_sink{};classic_edit_candidate evidence_candidate(evidence_probe,evidence_sink);operation_authority evidence_authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);const auto evidence_capture=evidence_candidate.capture(evidence_authority);const auto evidence_context=evidence_candidate.context(evidence_capture.snapshot,default_policy(),evidence_authority);assert(evidence_context.accepted);context_probe_evidence changed_evidence{};changed_evidence.process_basename={whisperdesk::insertion_context::evidence_status::complete,u"changed.exe"};evidence_probe.next_context=context_probe_result{evidence_context.preparation,changed_evidence};assert(!evidence_candidate.prepare(evidence_capture.snapshot,u"same facts",evidence_authority).accepted&&evidence_sink.calls==0);
    ::scripted_probe release_probe{};::counting_input_sink release_sink{};classic_edit_candidate release_candidate(release_probe,release_sink);operation_authority release_authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);const auto release_capture=release_candidate.capture(release_authority);assert(release_candidate.context(release_capture.snapshot,default_policy(),release_authority).accepted);release_candidate.release_operation();assert(release_probe.release_calls==1&&!release_candidate.prepare(release_capture.snapshot,u"released",release_authority).accepted&&release_sink.calls==0);

    ::scripted_probe probe{};
    ::counting_input_sink sink{};
    classic_edit_candidate candidate(probe, sink);
    operation_authority candidate_authority(uuid::parse("45454545-6767-4898-89ab-cdefabcdefab"),1,scripted_now+std::chrono::seconds(1),read_scripted_now);
    const auto captured = candidate.capture(candidate_authority);
    assert(captured.accepted);
    const auto default_context = candidate.context(captured.snapshot,default_policy(),candidate_authority);assert(default_context.accepted);
    const auto default_prepare = candidate.prepare(captured.snapshot, u"ok",candidate_authority);
#if defined(WHISPERDESK_INSERTION_SYNTHETIC_TESTS)
    assert(default_prepare.accepted);
    const auto submitted = candidate.dispatch(default_prepare.snapshot, u"ok",candidate_authority);
    assert(submitted.kind == dispatch_decision_kind::submitted && submitted.accepted_events == 4);
    assert(sink.calls == 1);
    probe.next_observation=exact_observation(default_prepare.snapshot,u"ok");
    const auto exact_observed=candidate.observe(default_prepare.snapshot,candidate_authority);
    assert(exact_observed.kind==observation_decision_kind::confirmed&&probe.observation_calls==1&&sink.calls==1);
    assert(candidate.observe(default_prepare.snapshot,candidate_authority).kind==observation_decision_kind::unconfirmed&&probe.observation_calls==1&&sink.calls==1);
    assert(candidate.dispatch(default_prepare.snapshot, u"ok",candidate_authority).kind == dispatch_decision_kind::refused);
    assert(sink.calls == 1);
    ::scripted_probe zero_probe{};::counting_input_sink zero_sink{};zero_sink.forced=0;classic_edit_candidate zero_candidate(zero_probe,zero_sink);operation_authority zero_authority(uuid::parse("47474747-6969-4aba-8bcd-efabcdefabcd"),1,scripted_now+std::chrono::seconds(1),read_scripted_now);const auto zero_capture=zero_candidate.capture(zero_authority);assert(zero_candidate.context(zero_capture.snapshot,default_policy(),zero_authority).accepted);const auto zero_prepare=zero_candidate.prepare(zero_capture.snapshot,u"zero",zero_authority);const auto zero_decision=zero_candidate.dispatch(zero_prepare.snapshot,u"zero",zero_authority);assert(zero_decision.kind==dispatch_decision_kind::submitted&&zero_decision.accepted_events==0&&zero_sink.calls==1);zero_probe.next_observation=exact_observation(zero_prepare.snapshot,u"zero");assert(zero_candidate.observe(zero_prepare.snapshot,zero_authority).kind==observation_decision_kind::unconfirmed&&zero_probe.observation_calls==0&&zero_sink.calls==1);const auto zero_body=submission_count_body(zero_decision.accepted_events);assert(zero_body[0]==1&&read_u32(std::span(zero_body).subspan(1))==0);
    ::scripted_probe held_probe{};::counting_input_sink held_sink{};classic_edit_candidate held_candidate(held_probe,held_sink);operation_authority held_authority(uuid::parse("48484848-7070-4bcb-8cde-fabcdefabcde"),1,scripted_now+std::chrono::seconds(1),read_scripted_now);const auto held_capture=held_candidate.capture(held_authority);assert(held_candidate.context(held_capture.snapshot,default_policy(),held_authority).accepted);const auto held_prepare=held_candidate.prepare(held_capture.snapshot,u"held",held_authority);held_probe.next.invocation_keys_released=false;const auto held_decision=held_candidate.dispatch(held_prepare.snapshot,u"held",held_authority);assert(held_decision.kind==dispatch_decision_kind::refused&&held_decision.reason==refusal_reason::held_keys&&held_sink.calls==0);const auto held_body=no_input_body(static_cast<std::uint16_t>(held_decision.reason));assert(held_body[0]==0&&read_u16(std::span(held_body).subspan(1))==6);

    const auto verify_observation=[&](std::u16string_view text,const std::function<void(exact_span_evidence&)>& mutate,bool confirmed){
        ::scripted_probe local_probe{};::counting_input_sink local_sink{};classic_edit_candidate local_candidate(local_probe,local_sink);operation_authority local_authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);local_probe.next.caret=9;local_probe.next.left_guard=u"left";local_probe.next.right_guard=u"right";const auto local_capture=local_candidate.capture(local_authority);assert(local_candidate.context(local_capture.snapshot,default_policy(),local_authority).accepted);const auto local_prepare=local_candidate.prepare(local_capture.snapshot,text,local_authority);const auto local_dispatch=local_candidate.dispatch(local_prepare.snapshot,text,local_authority);assert(local_dispatch.kind==dispatch_decision_kind::submitted&&local_sink.calls==1);local_probe.next_observation=exact_observation(local_prepare.snapshot,text);mutate(local_probe.next_observation.evidence);const auto decision=local_candidate.observe(local_prepare.snapshot,local_authority);assert((decision.kind==observation_decision_kind::confirmed)==confirmed);assert(local_sink.calls==1&&local_probe.observation_calls==1);
    };
    verify_observation(u"A\U0001f642e\u0301\U0001f469\u200d\U0001f4bb",[](exact_span_evidence&){},true);
    verify_observation(u"same",[](exact_span_evidence& value){value.span_start_comparison=4;},false);
    verify_observation(u"caret",[](exact_span_evidence& value){value.exact_utf16_extent=false;value.span.clear();},false);
    verify_observation(u"replace",[](exact_span_evidence& value){value.span=u"changed";},false);
    verify_observation(u"left",[](exact_span_evidence& value){value.left_guard=u"changed";},false);
    verify_observation(u"right",[](exact_span_evidence& value){value.right_guard=u"changed";},false);
    verify_observation(u"truncated",[](exact_span_evidence& value){value.span_text_complete=false;},false);
    verify_observation(u"prefix",[](exact_span_evidence& value){value.exact_utf16_extent=false;},false);
    verify_observation(u"ambiguous",[](exact_span_evidence& value){value.span_end_comparison=1;},false);
    verify_observation(u"order",[](exact_span_evidence& value){value.origin_to_caret_comparison=-71;},true);
    verify_observation(u"units",[](exact_span_evidence& value){value.left_movement_units=-1;value.right_movement_units=1;},true);
    verify_observation(u"bounds",[](exact_span_evidence& value){value.left_guard_read_limit=65;},false);
    verify_observation(u"malformed",[](exact_span_evidence& value){value.span=std::u16string(1,static_cast<char16_t>(0xd800));},false);
    verify_observation(std::u16string(4096,u'x'),[](exact_span_evidence&){},true);

    ::scripted_probe cancelled_observe_probe{};::counting_input_sink cancelled_observe_sink{};classic_edit_candidate cancelled_observe_candidate(cancelled_observe_probe,cancelled_observe_sink);operation_authority cancelled_observe_authority(random_uuid(),1,scripted_now+std::chrono::seconds(1),read_scripted_now);const auto cancelled_observe_capture=cancelled_observe_candidate.capture(cancelled_observe_authority);assert(cancelled_observe_candidate.context(cancelled_observe_capture.snapshot,default_policy(),cancelled_observe_authority).accepted);const auto cancelled_observe_prepare=cancelled_observe_candidate.prepare(cancelled_observe_capture.snapshot,u"cancel",cancelled_observe_authority);(void)cancelled_observe_candidate.dispatch(cancelled_observe_prepare.snapshot,u"cancel",cancelled_observe_authority);cancelled_observe_probe.next_observation=exact_observation(cancelled_observe_prepare.snapshot,u"cancel");cancelled_observe_probe.barrier=[&](probe_stage stage){if(stage==probe_stage::observe)cancelled_observe_authority.close();};assert(cancelled_observe_candidate.observe(cancelled_observe_prepare.snapshot,cancelled_observe_authority).kind==observation_decision_kind::unconfirmed&&cancelled_observe_sink.calls==1);
#else
    assert(!default_prepare.accepted && default_prepare.reason == refusal_reason::unsupported_adapter);
    assert(sink.calls == 0);
#endif

    operation_authority probe_authority(uuid::parse("46464646-6868-49a9-8abc-defabcdefabc"),1,scripted_now+std::chrono::seconds(1),read_scripted_now);
    probe.next.composition_known_absent = false;
    assert(candidate.capture(probe_authority).reason == refusal_reason::unsupported_composition);
    probe.next.composition_known_absent = true;
    probe.next.selection_collapsed = false;
    assert(candidate.capture(probe_authority).reason == refusal_reason::non_collapsed_selection);
    probe.next.selection_collapsed = true;
    probe.next.us_layout_reference_match = false;
    assert(candidate.capture(probe_authority).reason == refusal_reason::unknown_safety);
    probe.next.us_layout_reference_match = true;
    probe.next.caret = 2;
    auto stale_capture = candidate.capture(probe_authority);
    assert(stale_capture.accepted);
    assert(candidate.context(stale_capture.snapshot,default_policy(),probe_authority).accepted);
    probe.next.caret = 3;
    assert(candidate.prepare(stale_capture.snapshot, u"ok",probe_authority).reason == refusal_reason::non_collapsed_selection);

    ::scripted_probe closing_probe{};::counting_input_sink closed_sink{};classic_edit_candidate closed_candidate(closing_probe,closed_sink);
    operation_authority closing_authority(uuid::parse("56565656-7878-49a9-8abc-defabcdefabc"),1,scripted_now+std::chrono::seconds(1),read_scripted_now);
    const auto closing_capture=closed_candidate.capture(closing_authority);
#if defined(WHISPERDESK_INSERTION_SYNTHETIC_TESTS)
    assert(closed_candidate.context(closing_capture.snapshot,default_policy(),closing_authority).accepted);
    const auto closing_prepare=closed_candidate.prepare(closing_capture.snapshot,u"blocked",closing_authority);
    closing_probe.barrier=[&](probe_stage stage){if(stage==probe_stage::dispatch)closing_authority.close();};
    const auto blocked=closed_candidate.dispatch(closing_prepare.snapshot,u"blocked",closing_authority);
    assert(blocked.kind==dispatch_decision_kind::refused&&closed_sink.calls==0);
#endif

#if defined(WHISPERDESK_INSERTION_SYNTHETIC_TESTS)
    scripted_now=std::chrono::steady_clock::time_point{};session expiring(uuid::parse("67676767-8989-4aba-8bcd-efabcdefabcd"),read_scripted_now);const auto expiring_operation=uuid::parse("78787878-9a9a-4bcb-8cde-fabcdefabcde");auto expiring_authority=expiring.admit_capture(expiring_operation,1,scripted_now+std::chrono::milliseconds(100));
    ::scripted_probe blocked_probe{};::counting_input_sink expiring_sink{};classic_edit_candidate expiring_candidate(blocked_probe,expiring_sink);const auto expiring_capture=expiring_candidate.capture(*expiring_authority);const auto expiring_target=expiring.complete_capture(expiring_operation,1);context_request_payload expiring_request{expiring_target,random_uuid(),default_policy()};expiring.admit_context(expiring_operation,1,expiring_request,scripted_now+std::chrono::milliseconds(100),scripted_now);const auto expiring_context=expiring_candidate.context(expiring_capture.snapshot,default_policy(),*expiring_authority);const auto expiring_evidence=expiring.complete_context(expiring_operation,1,expiring_context.preparation);expiring.admit_prepare(expiring_operation,1,expiring_evidence,scripted_now+std::chrono::milliseconds(100));const auto expiring_prepare=expiring_candidate.prepare(expiring_capture.snapshot,u"expires",*expiring_authority);const auto expiring_token=expiring.complete_prepare(expiring_operation,1,expiring_evidence,u"expires");expiring.admit_dispatch(expiring_operation,1,expiring_token,u"expires",scripted_now+std::chrono::milliseconds(100));
    std::mutex barrier_mutex;std::condition_variable barrier_changed;bool entered=false,released=false;blocked_probe.barrier=[&](probe_stage stage){if(stage!=probe_stage::dispatch)return;std::unique_lock lock(barrier_mutex);entered=true;barrier_changed.notify_all();barrier_changed.wait(lock,[&]{return released;});};dispatch_decision expired_decision{};
    std::jthread blocked_worker([&]{expiring.consume_dispatch(expiring_operation,1,expiring_token,u"expires",[&]{expired_decision=expiring_candidate.dispatch(expiring_prepare.snapshot,u"expires",*expiring_authority);return expired_decision.accepted_events;});expiring_candidate.release_operation();});
    {std::unique_lock lock(barrier_mutex);barrier_changed.wait(lock,[&]{return entered;});}scripted_now+=std::chrono::milliseconds(100);assert(expiring.expire_active()&&blocked_probe.release_calls==0);{std::lock_guard lock(barrier_mutex);released=true;}barrier_changed.notify_all();blocked_worker.join();assert(expired_decision.kind==dispatch_decision_kind::refused&&expiring_sink.calls==0&&blocked_probe.release_calls==1);

    scripted_now=std::chrono::steady_clock::time_point{};session lease_crossing(uuid::parse("79797979-9b9b-4cdc-8def-abcdefabcdef"),read_scripted_now);const auto crossing_operation=uuid::parse("80808080-a0a0-4ded-8f01-23456789abcd");auto crossing_authority=lease_crossing.admit_capture(crossing_operation,1,scripted_now+std::chrono::seconds(1));::scripted_probe crossing_probe{};::counting_input_sink crossing_sink{};classic_edit_candidate crossing_candidate(crossing_probe,crossing_sink);const auto crossing_capture=crossing_candidate.capture(*crossing_authority);const auto crossing_target=lease_crossing.complete_capture(crossing_operation,1);context_request_payload crossing_request{crossing_target,random_uuid(),default_policy()};lease_crossing.admit_context(crossing_operation,1,crossing_request,scripted_now+std::chrono::seconds(1),scripted_now);const auto crossing_context=crossing_candidate.context(crossing_capture.snapshot,default_policy(),*crossing_authority);const auto crossing_evidence=lease_crossing.complete_context(crossing_operation,1,crossing_context.preparation);lease_crossing.admit_prepare(crossing_operation,1,crossing_evidence,scripted_now+std::chrono::seconds(1));const auto crossing_prepare=crossing_candidate.prepare(crossing_capture.snapshot,u"lease",*crossing_authority);const auto crossing_token=lease_crossing.complete_prepare(crossing_operation,1,crossing_evidence,u"lease");scripted_now+=std::chrono::minutes(30)-std::chrono::milliseconds(50);lease_crossing.admit_dispatch(crossing_operation,1,crossing_token,u"lease",scripted_now+std::chrono::seconds(1));
    std::mutex crossing_mutex;std::condition_variable crossing_changed;bool crossing_entered=false,crossing_released=false;crossing_probe.barrier=[&](probe_stage stage){if(stage!=probe_stage::dispatch)return;std::unique_lock lock(crossing_mutex);crossing_entered=true;crossing_changed.notify_all();crossing_changed.wait(lock,[&]{return crossing_released;});};dispatch_decision crossing_decision{};std::jthread crossing_worker([&]{lease_crossing.consume_dispatch(crossing_operation,1,crossing_token,u"lease",[&]{crossing_decision=crossing_candidate.dispatch(crossing_prepare.snapshot,u"lease",*crossing_authority);return crossing_decision.accepted_events;});});{std::unique_lock lock(crossing_mutex);crossing_changed.wait(lock,[&]{return crossing_entered;});}scripted_now+=std::chrono::milliseconds(100);assert(lease_crossing.expire_active());{std::lock_guard lock(crossing_mutex);crossing_released=true;}crossing_changed.notify_all();crossing_worker.join();assert(crossing_decision.kind==dispatch_decision_kind::refused&&crossing_sink.calls==0);

    scripted_now=std::chrono::steady_clock::time_point{};session idle_expiry(uuid::parse("81818181-a1a1-4beb-8cde-fabcdefabcdf"),read_scripted_now);const auto idle_operation=uuid::parse("82828282-a2a2-4cec-8def-abcdefabcdef");auto idle_authority=idle_expiry.admit_capture(idle_operation,1,scripted_now+std::chrono::milliseconds(100));::scripted_probe idle_probe{};::counting_input_sink idle_sink{};classic_edit_candidate idle_candidate(idle_probe,idle_sink);const auto idle_capture=idle_candidate.capture(*idle_authority);const auto idle_target=idle_expiry.complete_capture(idle_operation,1);context_request_payload idle_request{idle_target,random_uuid(),default_policy()};idle_expiry.admit_context(idle_operation,1,idle_request,scripted_now+std::chrono::milliseconds(100),scripted_now);const auto idle_context=idle_candidate.context(idle_capture.snapshot,default_policy(),*idle_authority);assert(idle_context.accepted);(void)idle_expiry.complete_context(idle_operation,1,idle_context.preparation);
    ::scripted_control_transport idle_expiry_transport{};native_host_lifetime idle_expiry_lifetime(idle_expiry,[&]{idle_expiry_transport.interrupt();});worker_cleanup_signal idle_expiry_cleanup(idle_expiry_lifetime);native_control_reader idle_expiry_reader(idle_expiry_transport,idle_expiry_lifetime,idle_expiry,idle_expiry_cleanup);std::binary_semaphore idle_cleaned(0);std::jthread idle_cleanup_worker([&]{idle_expiry_lifetime.wait_for_signal();if(idle_expiry_cleanup.take()){idle_candidate.release_operation();idle_cleaned.release();}});scripted_now+=std::chrono::seconds(3);std::jthread idle_control_worker([&]{try{(void)idle_expiry_reader.read_frame();}catch(const protocol_error&){}});idle_cleaned.acquire();assert(idle_probe.release_calls==1&&idle_sink.calls==0);idle_expiry_lifetime.stop(true);idle_control_worker.join();idle_cleanup_worker.join();
#endif

    session lifetime_session(uuid::parse("89898989-abab-4cdc-8def-abcdefabcdef"));::scripted_control_transport malformed_transport{};malformed_transport.bytes.resize(4);write_u32(malformed_transport.bytes,32765);native_host_lifetime lifetime(lifetime_session,[&]{malformed_transport.interrupt();});worker_cleanup_signal malformed_cleanup(lifetime);native_control_reader malformed_reader(malformed_transport,lifetime,lifetime_session,malformed_cleanup);bool idle_woke=false;std::binary_semaphore predicate_checked(0),enter_wait(0);std::jthread idle_worker([&]{if(!lifetime.stopping()){predicate_checked.release();enter_wait.acquire();lifetime.wait_for_signal();}idle_woke=true;});predicate_checked.acquire();assert(throws_protocol([&]{(void)malformed_reader.read_frame();}));lifetime.stop(true);enter_wait.release();idle_worker.join();assert(idle_woke&&malformed_transport.interrupted);
    session disconnect_session(uuid::parse("91919191-bcbc-4ded-8f12-3456789abcde"));::scripted_control_transport disconnect_transport{};disconnect_transport.disconnected=true;native_host_lifetime disconnect_lifetime(disconnect_session,[&]{disconnect_transport.interrupt();});worker_cleanup_signal disconnect_cleanup(disconnect_lifetime);native_control_reader disconnect_reader(disconnect_transport,disconnect_lifetime,disconnect_session,disconnect_cleanup);assert(throws_protocol([&]{(void)disconnect_reader.read_frame();}));disconnect_lifetime.stop(true);assert(disconnect_transport.interrupted);
    session worker_failure_session(uuid::parse("a2a2a2a2-cdcd-4efe-8123-456789abcdef"));::scripted_control_transport idle_transport{};native_host_lifetime worker_failure(worker_failure_session,[&]{idle_transport.interrupt();});worker_cleanup_signal failure_cleanup(worker_failure);native_control_reader idle_reader(idle_transport,worker_failure,worker_failure_session,failure_cleanup);std::jthread failing_worker([&]{while(idle_transport.waits==0)std::this_thread::yield();worker_failure.stop(true);});assert(throws_protocol([&]{(void)idle_reader.read_frame();}));failing_worker.join();assert(idle_transport.interrupted);
    session immediate_failure_session(uuid::parse("b3b3b3b3-dede-4f0f-8234-56789abcdefa"));published_worker_handle published_handle{};HANDLE observed_handle=nullptr;native_host_lifetime immediate_failure(immediate_failure_session,[&]{observed_handle=published_handle.get();});std::jthread immediate_worker([&]{published_handle.wait_until_published();immediate_failure.stop(true);});const auto actual_worker_handle=immediate_worker.native_handle();published_handle.publish(actual_worker_handle);immediate_worker.join();assert(observed_handle==actual_worker_handle);

    frame held_refusal{message_kind::dispatch_reply,op,3,random_uuid(),state.epoch(),0,no_input_body(static_cast<std::uint16_t>(refusal_reason::held_keys))};
    const auto parsed_refusal=parse(encode(held_refusal));assert(parsed_refusal.body.size()==3&&parsed_refusal.body[0]==0&&read_u16(std::span(parsed_refusal.body).subspan(1))==6);
    frame zero_submission{message_kind::dispatch_reply,op,3,random_uuid(),state.epoch(),0,submission_count_body(0)};
    const auto parsed_zero=parse(encode(zero_submission));assert(parsed_zero.body.size()==5&&parsed_zero.body[0]==1&&read_u32(std::span(parsed_zero.body).subspan(1))==0);

    const auto events = make_unicode_input_events(u"A\U0001f642");
    const auto inputs = make_windows_inputs(events);
    assert(inputs.size() == 6);
    assert(inputs[0].type == INPUT_KEYBOARD && inputs[0].ki.wVk == 0 && inputs[0].ki.wScan == L'A' && inputs[0].ki.dwFlags == KEYEVENTF_UNICODE);
    assert(inputs[1].ki.dwFlags == (KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
    assert(inputs[2].ki.wScan == 0xd83d && inputs[4].ki.wScan == 0xde42);
}
