#pragma once
#include "insertion_wire.hpp"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <bcrypt.h>
#include <functional>
#include <optional>
#include <chrono>
#include <atomic>
#include <memory>
#include <mutex>
#include <condition_variable>
#include <semaphore>

namespace whisperdesk::insertion {

struct unicode_batch { std::uint32_t event_count{}; };
inline unicode_batch validate_unicode(std::u16string_view text) { validate_unicode_text(text); return {static_cast<std::uint32_t>(text.size()*2)}; }

inline uuid random_uuid() {
    uuid result{};
    if(BCryptGenRandom(nullptr,result.bytes.data(),static_cast<ULONG>(result.bytes.size()),BCRYPT_USE_SYSTEM_PREFERRED_RNG)!=0) throw protocol_error{};
    result.bytes[6]=static_cast<std::uint8_t>((result.bytes[6]&0x0f)|0x40); result.bytes[8]=static_cast<std::uint8_t>((result.bytes[8]&0x3f)|0x80);
    if(result.empty()) throw protocol_error{}; return result;
}

class operation_authority final {
public:
    using monotonic_now = std::chrono::steady_clock::time_point(*)();
    operation_authority(uuid operation,std::int64_t generation,std::chrono::steady_clock::time_point deadline,monotonic_now now=&system_now)
        : operation_(operation),generation_(generation),deadline_ticks_(deadline.time_since_epoch().count()),now_(now) {
        if(operation_.empty()||generation_<=0||now_==nullptr)throw protocol_error{};
    }
    const uuid& operation() const noexcept{return operation_;}
    std::int64_t generation() const noexcept{return generation_;}
    bool is_open() noexcept {
        if(now_().time_since_epoch().count()>=deadline_ticks_.load(std::memory_order_acquire))close();
        return state_.load(std::memory_order_acquire)!=closed;
    }
    void close() noexcept { state_.store(closed,std::memory_order_release); }
    void renew(std::chrono::steady_clock::time_point deadline) noexcept {if(state_.load(std::memory_order_acquire)!=closed)deadline_ticks_.store(deadline.time_since_epoch().count(),std::memory_order_release);}
    std::uint32_t remaining_ms(std::uint32_t cap) noexcept {
        if(!is_open())return 0;
        const auto deadline=std::chrono::steady_clock::time_point(std::chrono::steady_clock::duration(deadline_ticks_.load(std::memory_order_acquire)));const auto remaining=std::chrono::duration_cast<std::chrono::milliseconds>(deadline-now_()).count();
        if(remaining<=0){close();return 0;}
        return static_cast<std::uint32_t>(std::min<std::int64_t>(remaining,cap));
    }
    template<class Sink> std::optional<std::uint32_t> submit(Sink&& sink) {
        if(!is_open())return std::nullopt;
        int expected=open;
        if(!state_.compare_exchange_strong(expected,consumed,std::memory_order_acq_rel))return std::nullopt;
        return std::invoke(std::forward<Sink>(sink));
    }
    template<class Sink> bool submit_targeted(Sink&& sink) {
        if(!is_open())return false;
        int expected=open;
        if(!state_.compare_exchange_strong(expected,consumed,std::memory_order_acq_rel))return false;
        return std::invoke(std::forward<Sink>(sink));
    }
private:
    static std::chrono::steady_clock::time_point system_now(){return std::chrono::steady_clock::now();}
    static constexpr int open=0,consumed=1,closed=2;
    uuid operation_{};std::int64_t generation_{};std::atomic<std::chrono::steady_clock::duration::rep> deadline_ticks_{};monotonic_now now_{};std::atomic_int state_{open};
};

class session final {
public:
    using monotonic_now = std::chrono::steady_clock::time_point(*)();
    explicit session(uuid epoch,monotonic_now now=&system_now) : epoch_(epoch),now_(now) { if(epoch_.empty()||now_==nullptr) throw protocol_error{}; }
    std::shared_ptr<operation_authority> admit_capture(const uuid& operation,std::int64_t generation,std::chrono::steady_clock::time_point deadline) {
        std::lock_guard lock(mutex_);expire_locked();
        if(operation.empty()||generation<=high_water_||phase_!=phase::idle)throw protocol_error{};
        high_water_=generation;active_=operation;generation_=generation;lease_expires_=now_()+std::chrono::minutes(30);authority_=std::make_shared<operation_authority>(operation,generation,deadline,now_);phase_=phase::capturing;return authority_;
    }
    void refuse_capture(const uuid& operation,std::int64_t generation){std::lock_guard lock(mutex_);verify_locked(operation,generation,phase::capturing);reset_locked();}
    uuid complete_capture(const uuid& operation,std::int64_t generation){std::lock_guard lock(mutex_);verify_locked(operation,generation,phase::capturing);target_=random_uuid();phase_=phase::captured;authority_->renew(lease_expires_);return target_;}
    void admit_context(const uuid& operation,std::int64_t generation,const context_request_payload& request,std::chrono::steady_clock::time_point deadline,std::chrono::steady_clock::time_point admitted){std::lock_guard lock(mutex_);verify_locked(operation,generation,phase::captured);if(request.target.empty()||request.target!=target_)throw protocol_error{};context_request_=request;preparation_expires_=cap_to_lease(admitted+std::chrono::seconds(3));phase_=phase::reading_context;authority_->renew(deadline<preparation_expires_?deadline:preparation_expires_);}
    void refuse_context(const uuid& operation,std::int64_t generation){std::lock_guard lock(mutex_);verify_locked(operation,generation,phase::reading_context);reset_locked();}
    uuid complete_context(const uuid& operation,std::int64_t generation,const insertion_context::preparation_result& result){std::lock_guard lock(mutex_);verify_locked(operation,generation,phase::reading_context);context_result_=result;evidence_=random_uuid();phase_=phase::context_ready;authority_->renew(preparation_expires_);return *evidence_;}
    void admit_prepare(const uuid& operation,std::int64_t generation,const uuid& evidence,std::chrono::steady_clock::time_point deadline){std::lock_guard lock(mutex_);verify_locked(operation,generation,phase::context_ready);if(evidence.empty()||!evidence_||evidence!=*evidence_)throw protocol_error{};phase_=phase::preparing;authority_->renew(deadline<preparation_expires_?deadline:preparation_expires_);}
    void refuse_prepare(const uuid& operation,std::int64_t generation){std::lock_guard lock(mutex_);verify_locked(operation,generation,phase::preparing);reset_locked();}
    uuid complete_prepare(const uuid& operation,std::int64_t generation,const uuid& evidence,std::u16string_view text){
        std::lock_guard lock(mutex_);verify_locked(operation,generation,phase::preparing);validate_unicode_text(text);if(!evidence_||evidence!=*evidence_)throw protocol_error{};prepared_=random_uuid();prepared_text_.assign(text);evidence_.reset();context_request_.reset();phase_=phase::prepared;authority_->renew(lease_expires_);return *prepared_;
    }
    void admit_dispatch(const uuid& operation,std::int64_t generation,const uuid& prepared,std::u16string_view text){
        std::lock_guard lock(mutex_);verify_locked(operation,generation,phase::prepared);validate_unicode_text(text);if(!prepared_||prepared!=*prepared_||prepared_text_!=text)throw protocol_error{};phase_=phase::dispatching;
    }
    void admit_dispatch(const uuid& operation,std::int64_t generation,const uuid& prepared,std::u16string_view text,std::chrono::steady_clock::time_point deadline){admit_dispatch(operation,generation,prepared,text);std::lock_guard lock(mutex_);authority_->renew(cap_to_lease(deadline));}
    void refuse_dispatch(const uuid& operation,std::int64_t generation){std::lock_guard lock(mutex_);verify_locked(operation,generation,phase::dispatching);reset_locked();}
    void admit_observe(const uuid& operation,std::int64_t generation,const uuid& prepared){std::lock_guard lock(mutex_);verify_locked(operation,generation,phase::dispatched);if(!prepared_||prepared!=*prepared_||(!targeted_attempted_&&dispatched_events_!=prepared_text_.size()*2))throw protocol_error{};phase_=phase::observing;}
    void admit_observe(const uuid& operation,std::int64_t generation,const uuid& prepared,std::chrono::steady_clock::time_point deadline){admit_observe(operation,generation,prepared);std::lock_guard lock(mutex_);authority_->renew(cap_to_lease(deadline));}
    void complete_observe(const uuid& operation,std::int64_t generation){std::lock_guard lock(mutex_);verify_locked(operation,generation,phase::observing);reset_locked();}
    void note_ordinary(const uuid& request){std::lock_guard lock(mutex_);if(request.empty()||request==last_control_)throw protocol_error{};most_recent_ordinary_=request;cancel_consumed_=false;if(active_){most_recent_operation_=*active_;most_recent_generation_=generation_;}}
    void note_ordinary(const uuid& request,const uuid& operation,std::int64_t generation){
        if(operation.empty()||generation<=0)throw protocol_error{};std::lock_guard lock(mutex_);if(request.empty()||request==last_control_)throw protocol_error{};
        if(operation!=ordinary_operation_||generation!=ordinary_generation_){ordinary_operation_=operation;ordinary_generation_=generation;ordinary_request_count_=0;}
        for(std::size_t index=0;index<ordinary_request_count_;++index)if(ordinary_requests_[index]==request)throw protocol_error{};
        if(ordinary_request_count_>=ordinary_requests_.size())throw protocol_error{};ordinary_requests_[ordinary_request_count_++]=request;
        most_recent_ordinary_=request;most_recent_operation_=operation;most_recent_generation_=generation;cancel_consumed_=false;
    }
    void cancel(const uuid& operation,std::int64_t generation,const uuid& control_request,const uuid& referenced_request){
        std::lock_guard lock(mutex_);if(control_request.empty()||referenced_request.empty()||control_request==referenced_request||control_request==last_control_||cancel_consumed_||!most_recent_ordinary_||referenced_request!=*most_recent_ordinary_)throw protocol_error{};
        if(operation!=most_recent_operation_||generation!=most_recent_generation_)throw protocol_error{};cancel_consumed_=true;last_control_=control_request;if(active_&&operation==*active_&&generation==generation_){if(authority_)authority_->close();reset_locked();}
    }
    void close_active() noexcept {std::lock_guard lock(mutex_);if(authority_)authority_->close();reset_locked();}
    bool expire_active() noexcept {std::lock_guard lock(mutex_);if(authority_&&!authority_->is_open()){reset_locked();return true;}return false;}
    std::shared_ptr<operation_authority> authority() const {std::lock_guard lock(mutex_);return authority_;}
    uuid capture(const uuid& operation,std::int64_t generation) {
        auto authority=admit_capture(operation,generation,now_()+std::chrono::minutes(30));(void)authority;return complete_capture(operation,generation);
    }
    uuid context(const uuid& operation,std::int64_t generation,const uuid& target) {
        context_request_payload request{target,random_uuid(),{rules_revision,true,{}}};admit_context(operation,generation,request,now_()+std::chrono::seconds(1),now_());return complete_context(operation,generation,{{insertion_context::sentence_boundary::start,insertion_context::separator_boundary::suppress,insertion_context::separator_boundary::suppress},{insertion_context::cleanup_category::generic,insertion_context::cleanup_mode::dictation,insertion_context::exact_text_reason::none,0}});
    }
    uuid prepare(const uuid& operation,std::int64_t generation,const uuid& evidence,std::u16string_view text) {
        admit_prepare(operation,generation,evidence,now_()+std::chrono::seconds(1));return complete_prepare(operation,generation,evidence,text);
    }
    template<class Sink> std::uint32_t consume_dispatch(const uuid& operation,std::int64_t generation,const uuid& prepared,std::u16string_view text,Sink&& sink) {
        {std::lock_guard lock(mutex_);expire_locked();if(phase_==phase::prepared){validate_unicode_text(text);if(!prepared_||prepared!=*prepared_||prepared_text_!=text)throw protocol_error{};phase_=phase::dispatching;}verify_locked(operation,generation,phase::dispatching);phase_=phase::dispatched;}
        const auto result=std::invoke(std::forward<Sink>(sink));{std::lock_guard lock(mutex_);dispatched_events_=result;if(authority_&&authority_->is_open())authority_->renew(lease_expires_);}return result;
    }
    template<class Sink> bool consume_targeted_dispatch(const uuid& operation,std::int64_t generation,const uuid& prepared,std::u16string_view text,Sink&& sink) {
        {std::lock_guard lock(mutex_);verify_locked(operation,generation,phase::dispatching);if(!prepared_||prepared!=*prepared_||text!=prepared_text_)throw protocol_error{};phase_=phase::dispatched;}
        const bool attempted=std::invoke(std::forward<Sink>(sink));
        {std::lock_guard lock(mutex_);if(active_&&*active_==operation&&generation_==generation&&phase_==phase::dispatched){targeted_attempted_=attempted;if(authority_&&authority_->is_open())authority_->renew(lease_expires_);}}
        return attempted;
    }
    void close(const uuid& operation,std::int64_t generation) { std::lock_guard lock(mutex_);verify_identity_locked(operation,generation);if(authority_)authority_->close();reset_locked(); }
    const uuid& epoch() const noexcept { return epoch_; }
private:
    bool targeted_attempted_{};
    static std::chrono::steady_clock::time_point system_now(){return std::chrono::steady_clock::now();}
    std::chrono::steady_clock::time_point cap_to_lease(std::chrono::steady_clock::time_point deadline) const noexcept{return deadline<lease_expires_?deadline:lease_expires_;}
    enum class phase{idle,capturing,captured,reading_context,context_ready,preparing,prepared,dispatching,dispatched,observing};
    void expire_locked(){if(authority_&&!authority_->is_open()&&phase_!=phase::dispatched)reset_locked();}
    void verify_identity_locked(const uuid& operation,std::int64_t generation) const {if(!active_||operation!=*active_||generation!=generation_||now_()>=lease_expires_)throw protocol_error{};}
    void verify_locked(const uuid& operation,std::int64_t generation,phase expected){expire_locked();verify_identity_locked(operation,generation);if(phase_!=expected||!authority_||!authority_->is_open())throw protocol_error{};}
    void reset_locked() noexcept {if(authority_)authority_->close();authority_.reset();active_.reset();context_request_.reset();evidence_.reset();prepared_.reset();prepared_text_.clear();dispatched_events_=0;targeted_attempted_=false;phase_=phase::idle;}
    uuid epoch_{};monotonic_now now_{};mutable std::mutex mutex_;std::int64_t high_water_{};std::optional<uuid> active_{};std::int64_t generation_{};uuid target_{};std::optional<context_request_payload> context_request_{};std::optional<uuid> evidence_{};insertion_context::preparation_result context_result_{};std::optional<uuid> prepared_{};std::u16string prepared_text_{};std::uint32_t dispatched_events_{};phase phase_{phase::idle};std::shared_ptr<operation_authority> authority_{};std::chrono::steady_clock::time_point lease_expires_{},preparation_expires_{};std::optional<uuid> most_recent_ordinary_{};uuid most_recent_operation_{};std::int64_t most_recent_generation_{};std::array<uuid,5> ordinary_requests_{};uuid ordinary_operation_{};std::int64_t ordinary_generation_{};std::size_t ordinary_request_count_{};uuid last_control_{};bool cancel_consumed_{};
};

inline std::u16string command_text(const frame& request){if(request.body.size()<22)throw protocol_error{};const auto count=read_u32(std::span(request.body).subspan(16));if(count==0||count>maximum_utf16_units||request.body.size()!=20u+2u*count)throw protocol_error{};std::u16string text;text.reserve(count);for(std::size_t index=0;index<count;++index)text.push_back(static_cast<char16_t>(read_u16(std::span(request.body).subspan(20+2*index))));validate_unicode_text(text);return text;}
inline std::shared_ptr<operation_authority> admit_host_command(session& tokens,const frame& request,std::chrono::steady_clock::time_point now){
    tokens.note_ordinary(request.request,request.operation,request.generation);
    if(request.kind==message_kind::capture)tokens.admit_capture(request.operation,request.generation,now+std::chrono::milliseconds(request.remaining_budget_ms));
    else if(request.kind==message_kind::context)tokens.admit_context(request.operation,request.generation,parse_context_request_body(request.body),now+std::chrono::milliseconds(request.remaining_budget_ms),now);
    else if(request.kind==message_kind::prepare)tokens.admit_prepare(request.operation,request.generation,read_uuid(request.body),now+std::chrono::milliseconds(request.remaining_budget_ms));
    else if(request.kind==message_kind::dispatch)tokens.admit_dispatch(request.operation,request.generation,read_uuid(request.body),command_text(request),now+std::chrono::milliseconds(request.remaining_budget_ms));
    else if(request.kind==message_kind::observe)tokens.admit_observe(request.operation,request.generation,read_uuid(request.body),now+std::chrono::milliseconds(request.remaining_budget_ms));
    else throw protocol_error{};
    const auto authority=tokens.authority();if(!authority)throw protocol_error{};return authority;
}

class native_host_lifetime final {
public:
    native_host_lifetime(session& tokens,std::function<void()> cancel_transport) : tokens_(tokens),cancel_transport_(std::move(cancel_transport)) {}
    bool stopping() const noexcept{return stopping_.load(std::memory_order_acquire);}
    void notify_work() noexcept{signal_.release();}
    void wait_for_signal() noexcept{signal_.acquire();}
    void stop(bool interrupt_transport) noexcept {
        tokens_.close_active();if(!stopping_.exchange(true,std::memory_order_acq_rel))signal_.release();
        if(interrupt_transport&&!interrupted_.exchange(true,std::memory_order_acq_rel)&&cancel_transport_){try{cancel_transport_();}catch(...){}}
    }
private:
    session& tokens_;std::function<void()> cancel_transport_;std::atomic_bool stopping_{false},interrupted_{false};std::counting_semaphore<2> signal_{0};
};

class worker_cleanup_signal final {
public:
    explicit worker_cleanup_signal(native_host_lifetime& lifetime):lifetime_(lifetime){}
    void request() noexcept{if(!requested_.exchange(true,std::memory_order_acq_rel))lifetime_.notify_work();}
    bool take() noexcept{return requested_.exchange(false,std::memory_order_acq_rel);}
private:
    native_host_lifetime& lifetime_;std::atomic_bool requested_{false};
};

class published_worker_handle final {
public:
    void publish(HANDLE handle){if(handle==nullptr||handle_.exchange(handle,std::memory_order_acq_rel)!=nullptr)throw protocol_error{};published_.release();}
    void wait_until_published() noexcept{published_.acquire();}
    HANDLE get() const noexcept{return handle_.load(std::memory_order_acquire);}
private:
    std::atomic<HANDLE> handle_{nullptr};std::binary_semaphore published_{0};
};

class native_control_transport {
public:
    virtual ~native_control_transport()=default;
    virtual std::uint32_t available()=0;
    virtual std::uint32_t read(std::span<std::uint8_t> bytes)=0;
    virtual void wait_tick()=0;
    virtual void interrupt() noexcept=0;
};
class native_control_reader final {
public:
    native_control_reader(native_control_transport& transport,native_host_lifetime& lifetime,session& tokens,worker_cleanup_signal& cleanup):transport_(transport),lifetime_(lifetime),tokens_(tokens),cleanup_(cleanup){}
    frame read_frame(){std::array<std::uint8_t,4> prefix{};read_exact(prefix);const auto following=read_u32(prefix);validate_following_length(following);std::vector<std::uint8_t> bytes(following+4);std::ranges::copy(prefix,bytes.begin());read_exact(std::span(bytes).subspan(4));return parse(bytes);}
private:
    void read_exact(std::span<std::uint8_t> bytes){std::size_t offset=0;while(offset<bytes.size()){if(lifetime_.stopping())throw protocol_error{};if(tokens_.expire_active())cleanup_.request();const auto count=transport_.available();if(count==0){transport_.wait_tick();continue;}const auto requested=static_cast<std::uint32_t>(std::min<std::size_t>(count,bytes.size()-offset));const auto read=transport_.read(bytes.subspan(offset,requested));if(read==0||read>requested)throw protocol_error{};offset+=read;}}
    native_control_transport& transport_;native_host_lifetime& lifetime_;session& tokens_;worker_cleanup_signal& cleanup_;
};

}
