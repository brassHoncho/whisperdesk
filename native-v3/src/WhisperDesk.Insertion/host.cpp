#include "classic_edit.hpp"
#include "uia_editable.hpp"
#include "insertion_session.hpp"
#include "insertion_wire.hpp"
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <objbase.h>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdlib>
#include <mutex>
#include <optional>
#include <thread>

using namespace whisperdesk::insertion;

namespace {
void read_exact(HANDLE pipe,std::span<std::uint8_t> bytes){std::size_t offset=0;while(offset<bytes.size()){DWORD count=0;if(!ReadFile(pipe,bytes.data()+offset,static_cast<DWORD>(bytes.size()-offset),&count,nullptr)||count==0)throw protocol_error{};offset+=count;}}
frame read_frame(HANDLE pipe){std::array<std::uint8_t,4> prefix{};read_exact(pipe,prefix);const auto following=read_u32(prefix);validate_following_length(following);std::vector<std::uint8_t> bytes(following+4);std::ranges::copy(prefix,bytes.begin());read_exact(pipe,std::span(bytes).subspan(4));return parse(bytes);}
class pipe_control_transport final:public native_control_transport{public:explicit pipe_control_transport(HANDLE pipe):pipe_(pipe){}std::uint32_t available() override{DWORD count=0;if(!PeekNamedPipe(pipe_,nullptr,0,nullptr,&count,nullptr))throw protocol_error{};return count;}std::uint32_t read(std::span<std::uint8_t> bytes) override{DWORD count=0;if(!ReadFile(pipe_,bytes.data(),static_cast<DWORD>(bytes.size()),&count,nullptr))throw protocol_error{};return count;}void wait_tick() override{Sleep(1);}void interrupt() noexcept override{CancelIoEx(pipe_,nullptr);}private:HANDLE pipe_;};
void write_frame(HANDLE pipe,std::mutex& writer,const frame& value){const auto bytes=encode(value);std::lock_guard lock(writer);DWORD count=0;if(!WriteFile(pipe,bytes.data(),static_cast<DWORD>(bytes.size()),&count,nullptr)||count!=bytes.size()||!FlushFileBuffers(pipe))throw protocol_error{};}
frame make_reply(const frame& request,message_kind kind,const uuid& epoch,std::vector<std::uint8_t> body){return {kind,request.operation,request.generation,request.request,epoch,0,std::move(body)};}
std::u16string request_text(const frame& request){const auto count=read_u32(std::span(request.body).subspan(16));std::u16string result;result.reserve(count);for(std::size_t i=0;i<count;++i)result.push_back(static_cast<char16_t>(read_u16(std::span(request.body).subspan(20+2*i))));return result;}
}

int wmain(int argc,wchar_t** argv){
#if defined(WHISPERDESK_INSERTION_ENGINEERING_PREVIEW)
    constexpr bool preview_build=true;
#else
    constexpr bool preview_build=false;
#endif
    const auto launch=parse_insertion_host_launch(argc,argv,preview_build);if(!launch)return 2;const DWORD parent=launch->parent;
    const std::wstring path=L"\\\\.\\pipe\\"+launch->pipe_name;HANDLE pipe=CreateFileW(path.c_str(),GENERIC_READ|GENERIC_WRITE,0,nullptr,OPEN_EXISTING,SECURITY_SQOS_PRESENT|SECURITY_IDENTIFICATION,nullptr);if(pipe==INVALID_HANDLE_VALUE)return 3;
    DWORD server=0;if(!GetNamedPipeServerProcessId(pipe,&server)||server!=parent){CloseHandle(pipe);return 4;}
    try{
        const frame hello=read_frame(pipe);if(hello.kind!=message_kind::hello)throw protocol_error{};const auto keys=hello_keys(hello);const auto negotiated=read_u32(hello.body);const bool targeted=negotiated==targeted_candidate_capabilities||negotiated==expected_target_capabilities;const bool automatic=negotiated==automatic_editable_capabilities;if(preview_build&&(targeted||automatic))throw protocol_error{};const auto mode=automatic?dispatch_mode::automatic_editable:targeted?dispatch_mode::target_addressed:dispatch_mode::unicode_batch;
        const uuid epoch=random_uuid();std::mutex writer;write_frame(pipe,writer,make_reply(hello,message_kind::hello_ack,epoch,hello_ack_body(negotiated)));

        std::mutex state_mutex;std::optional<frame> queued;std::optional<frame> pending;std::atomic_int worker_status=0;session tokens(epoch);published_worker_handle worker_thread;pipe_control_transport control_transport(pipe);
        native_host_lifetime lifetime(tokens,[&]{const auto handle=worker_thread.get();if(handle!=nullptr)CancelSynchronousIo(handle);control_transport.interrupt();});worker_cleanup_signal cleanup(lifetime);native_control_reader control_reader(control_transport,lifetime,tokens,cleanup);
        std::jthread worker([&]{
            worker_thread.wait_until_published();
            const HRESULT initialized=CoInitializeEx(nullptr,COINIT_MULTITHREADED);if(FAILED(initialized)){worker_status=1;lifetime.stop(true);return;}
            try{
                windows_probe_source classic_probes(keys,launch->preview,mode);automatic_editable_probe_source automatic_probes(keys);probe_source& probes=automatic?static_cast<probe_source&>(automatic_probes):static_cast<probe_source&>(classic_probes);windows_input_sink sink;classic_edit_candidate candidate(probes,sink,mode);std::optional<probe_snapshot> captured_snapshot,prepared_snapshot;
                const auto release_operation=[&]{candidate.release_operation();captured_snapshot.reset();prepared_snapshot.reset();};
                while(!lifetime.stopping()){lifetime.wait_for_signal();if(cleanup.take())release_operation();if(lifetime.stopping())break;frame request{};{std::lock_guard lock(state_mutex);if(!queued)continue;request=std::move(*queued);queued.reset();}
                    std::optional<frame> response;int finish=0;const auto authority=tokens.authority();if(!authority)throw protocol_error{};
                    if(request.kind==message_kind::capture){const auto decision=candidate.capture(*authority,parse_capture_body(request.body));if(authority->is_open()){if(decision.accepted){captured_snapshot=decision.snapshot;response=make_reply(request,message_kind::capture_reply,epoch,token_reply_body(tokens.complete_capture(request.operation,request.generation)));}else{finish=1;response=make_reply(request,message_kind::capture_reply,epoch,refusal_body(static_cast<std::uint16_t>(decision.reason)));}}}
                    else if(request.kind==message_kind::context){if(!captured_snapshot)throw protocol_error{};const auto payload=parse_context_request_body(request.body);const auto decision=candidate.context(*captured_snapshot,payload.policy,*authority);if(authority->is_open()){if(decision.accepted){const auto evidence=tokens.complete_context(request.operation,request.generation,decision.preparation);response=make_reply(request,message_kind::context_reply,epoch,context_success_body(evidence,payload.snapshot,decision.preparation));}else{finish=2;response=make_reply(request,message_kind::context_reply,epoch,refusal_body(static_cast<std::uint16_t>(decision.reason)));}}}
                    else if(request.kind==message_kind::prepare){if(!captured_snapshot)throw protocol_error{};const auto evidence=read_uuid(request.body);const auto text=request_text(request);const auto decision=candidate.prepare(*captured_snapshot,text,*authority);if(authority->is_open()){if(decision.accepted){prepared_snapshot=decision.snapshot;response=make_reply(request,message_kind::prepare_reply,epoch,token_reply_body(tokens.complete_prepare(request.operation,request.generation,evidence,text)));}else{finish=3;response=make_reply(request,message_kind::prepare_reply,epoch,refusal_body(static_cast<std::uint16_t>(decision.reason)));}}}
                    else if(request.kind==message_kind::dispatch){if(!prepared_snapshot)throw protocol_error{};const auto prepared_token=read_uuid(request.body);const auto text=request_text(request);dispatch_decision decision{};if(targeted||(automatic&&!prepared_snapshot->modern_editable_profile))tokens.consume_targeted_dispatch(request.operation,request.generation,prepared_token,text,[&]{decision=candidate.dispatch(*prepared_snapshot,text,*authority);return decision.kind==dispatch_decision_kind::targeted_attempted;});else tokens.consume_dispatch(request.operation,request.generation,prepared_token,text,[&]{decision=candidate.dispatch(*prepared_snapshot,text,*authority);return decision.accepted_events;});if(authority->is_open()){if(decision.kind==dispatch_decision_kind::targeted_attempted){response=make_reply(request,message_kind::dispatch_reply,epoch,{2});}else if(decision.kind==dispatch_decision_kind::submitted){response=make_reply(request,message_kind::dispatch_reply,epoch,submission_count_body(decision.accepted_events));if(decision.accepted_events!=text.size()*2)finish=4;}else{finish=4;response=make_reply(request,message_kind::dispatch_reply,epoch,no_input_body(static_cast<std::uint16_t>(decision.reason)));}}}
                    else if(request.kind==message_kind::observe){if(!prepared_snapshot)throw protocol_error{};const auto decision=candidate.observe(*prepared_snapshot,*authority);if(authority->is_open()){finish=5;response=make_reply(request,message_kind::observe_reply,epoch,decision.kind==observation_decision_kind::confirmed?std::vector<std::uint8_t>{0}:refusal_body(static_cast<std::uint16_t>(decision.reason)));}}
                    if(response&&authority->is_open())write_frame(pipe,writer,*response);
                    if(authority->is_open()){if(finish==1)tokens.refuse_capture(request.operation,request.generation);else if(finish==2)tokens.refuse_context(request.operation,request.generation);else if(finish==3)tokens.refuse_prepare(request.operation,request.generation);else if(finish==4)tokens.close(request.operation,request.generation);else if(finish==5)tokens.complete_observe(request.operation,request.generation);}
                    if(finish!=0||!authority->is_open())release_operation();
                    {std::lock_guard lock(state_mutex);pending.reset();}
                }
                release_operation();
            }catch(...){worker_status=1;lifetime.stop(true);}CoUninitialize();
        });
        worker_thread.publish(worker.native_handle());

        try{
        while(!lifetime.stopping()){const frame request=control_reader.read_frame();if(request.epoch!=epoch)throw protocol_error{};if(request.kind==message_kind::capture)validate_capture_negotiation(negotiated,request.body);
            if(request.kind==message_kind::cancel){tokens.cancel(request.operation,request.generation,request.request,read_uuid(request.body));cleanup.request();write_frame(pipe,writer,make_reply(request,message_kind::cancel_ack,epoch,{}));continue;}
            if(request.kind==message_kind::shutdown){tokens.close_active();cleanup.request();write_frame(pipe,writer,make_reply(request,message_kind::bye,epoch,{}));lifetime.stop(false);break;}
            if(request.kind==message_kind::capture||request.kind==message_kind::context||request.kind==message_kind::prepare||request.kind==message_kind::dispatch||request.kind==message_kind::observe){std::lock_guard lock(state_mutex);if(pending||queued)throw protocol_error{};(void)admit_host_command(tokens,request,std::chrono::steady_clock::now());pending=request;queued=request;lifetime.notify_work();continue;}throw protocol_error{};
        }
        }catch(...){lifetime.stop(true);worker.join();throw;}
        lifetime.stop(false);worker.join();CloseHandle(pipe);return worker_status.load()==0?0:5;
    }catch(...){CloseHandle(pipe);return 6;}
}
