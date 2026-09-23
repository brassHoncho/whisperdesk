#include "../src/WhisperDesk.Insertion/insertion_wire.hpp"
#include "../src/WhisperDesk.Insertion/insertion_session.hpp"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstdlib>
#include <string_view>

using namespace whisperdesk::insertion;

namespace {
void read_exact(HANDLE pipe,std::span<std::uint8_t> bytes){std::size_t offset=0;while(offset<bytes.size()){DWORD read=0;if(!ReadFile(pipe,bytes.data()+offset,static_cast<DWORD>(bytes.size()-offset),&read,nullptr)||read==0)throw protocol_error{};offset+=read;}}
frame read_frame(HANDLE pipe){std::array<std::uint8_t,4> prefix{};read_exact(pipe,prefix);const auto following=read_u32(prefix);validate_following_length(following);std::vector<std::uint8_t> bytes(following+4);std::ranges::copy(prefix,bytes.begin());read_exact(pipe,std::span(bytes).subspan(4));return parse(bytes);}
void write_bytes(HANDLE pipe,std::span<const std::uint8_t> bytes,bool fragmented=false){std::size_t offset=0;while(offset<bytes.size()){const DWORD requested=fragmented?1u:static_cast<DWORD>(bytes.size()-offset);DWORD written=0;if(!WriteFile(pipe,bytes.data()+offset,requested,&written,nullptr)||written!=requested)throw protocol_error{};offset+=written;}if(!FlushFileBuffers(pipe))throw protocol_error{};}
void write_frame(HANDLE pipe,const frame& value,bool fragmented=false){const auto bytes=encode(value);write_bytes(pipe,bytes,fragmented);}
frame reply(const frame& request,message_kind kind,const uuid& epoch,std::vector<std::uint8_t> body){return {kind,request.operation,request.generation,request.request,epoch,0,std::move(body)};}
bool has_mode(const frame& hello,std::uint16_t mode){for(const auto key:hello_keys(hello))if(key==mode)return true;return false;}
frame expect_cancel(HANDLE pipe,const frame& ordinary,const uuid& epoch){const auto cancel=read_frame(pipe);if(cancel.kind!=message_kind::cancel||cancel.operation!=ordinary.operation||cancel.generation!=ordinary.generation||cancel.epoch!=epoch||read_uuid(cancel.body)!=ordinary.request)throw protocol_error{};return cancel;}
void admit_cancel(session& tokens,const frame& cancel){tokens.cancel(cancel.operation,cancel.generation,cancel.request,read_uuid(cancel.body));}
}

int wmain(int argc,wchar_t** argv){
    if(argc!=3)return 2; wchar_t* end=nullptr;const unsigned long parent=std::wcstoul(argv[2],&end,10);if(parent==0||end==nullptr||*end!=L'\0')return 2;
    const std::wstring path=L"\\\\.\\pipe\\"+std::wstring(argv[1]);
    HANDLE pipe=CreateFileW(path.c_str(),GENERIC_READ|GENERIC_WRITE,0,nullptr,OPEN_EXISTING,SECURITY_SQOS_PRESENT|SECURITY_IDENTIFICATION,nullptr);if(pipe==INVALID_HANDLE_VALUE)return 3;
    DWORD server=0;if(!GetNamedPipeServerProcessId(pipe,&server)||server!=parent){CloseHandle(pipe);return 4;}
    try{
        const auto hello=read_frame(pipe);if(hello.kind!=message_kind::hello)throw protocol_error{};
        const auto negotiated=read_u32(hello.body);const bool targeted=negotiated==targeted_candidate_capabilities||negotiated==expected_target_capabilities;const bool fragmented=has_mode(hello,240);std::uint16_t mode=0;for(const auto key:hello_keys(hello)){if(key>=235)mode=key;}
        const auto epoch=random_uuid();const auto advertised=(mode==239||mode==252)?base_candidate_capabilities:(targeted?negotiated:candidate_capabilities);auto ack_bytes=encode(reply(hello,message_kind::hello_ack,epoch,hello_ack_body(advertised)));if(mode==253)write_u32(std::span(ack_bytes).subspan(72),0x0000001f);else if(mode==254)write_u32(std::span(ack_bytes).subspan(72),0x00000005);write_bytes(pipe,ack_bytes,fragmented);if(mode==253||mode==254){CloseHandle(pipe);return 0;}
        session tokens(epoch);uuid target{},evidence{},prepared{};
        while(true){const auto request=read_frame(pipe);if(request.epoch!=epoch)throw protocol_error{};switch(request.kind){
            case message_kind::capture: { validate_capture_negotiation(negotiated,request.body);
                (void)admit_host_command(tokens,request,std::chrono::steady_clock::now());
                if(mode==245){CloseHandle(pipe);return 9;}
                if(mode==246){const auto cancel=expect_cancel(pipe,request,epoch);admit_cancel(tokens,cancel);target=random_uuid();write_frame(pipe,reply(request,message_kind::capture_reply,epoch,token_reply_body(target)));write_frame(pipe,reply(cancel,message_kind::cancel_ack,epoch,{}));CloseHandle(pipe);return 0;}
                if(mode==248||mode==255){const auto cancel=expect_cancel(pipe,request,epoch);admit_cancel(tokens,cancel);write_frame(pipe,reply(cancel,message_kind::cancel_ack,epoch,{}));CloseHandle(pipe);return 0;}
                target=tokens.complete_capture(request.operation,request.generation);auto response=reply(request,message_kind::capture_reply,epoch,token_reply_body(target));
                if(mode==243)response.request=random_uuid();else if(mode==244)response.epoch=random_uuid();
                auto bytes=encode(response);
                if(mode==241){std::array<std::uint8_t,4> invalid{};write_u32(invalid,32765);write_bytes(pipe,invalid);CloseHandle(pipe);return 0;}
                if(mode==242){bytes[8]=1;bytes[9]=0;}else if(mode==247){bytes[72]=2;}
                write_bytes(pipe,bytes,fragmented);break;
            }
            case message_kind::context:{(void)admit_host_command(tokens,request,std::chrono::steady_clock::now());if(mode==249){const auto cancel=expect_cancel(pipe,request,epoch);admit_cancel(tokens,cancel);write_frame(pipe,reply(cancel,message_kind::cancel_ack,epoch,{}));CloseHandle(pipe);return 0;}const auto payload=parse_context_request_body(request.body);if(payload.target!=target)throw protocol_error{};auto result=whisperdesk::insertion_context::derive_preparation({{{},true,false,true},{{},true,false,true}},payload.policy,{{whisperdesk::insertion_context::evidence_status::complete,u"notepad.exe"},{whisperdesk::insertion_context::evidence_status::complete,{}}});if(mode==236)result.policy.matched_slot=1;evidence=tokens.complete_context(request.operation,request.generation,result);write_frame(pipe,reply(request,message_kind::context_reply,epoch,context_success_body(evidence,mode==235?random_uuid():payload.snapshot,result)),fragmented);break;}
            case message_kind::prepare: (void)admit_host_command(tokens,request,std::chrono::steady_clock::now());if(mode==250){const auto cancel=expect_cancel(pipe,request,epoch);admit_cancel(tokens,cancel);write_frame(pipe,reply(cancel,message_kind::cancel_ack,epoch,{}));CloseHandle(pipe);return 0;}if(read_uuid(request.body)!=evidence)throw protocol_error{};prepared=tokens.complete_prepare(request.operation,request.generation,evidence,command_text(request));write_frame(pipe,reply(request,message_kind::prepare_reply,epoch,token_reply_body(prepared)),fragmented);break;
            case message_kind::dispatch:{(void)admit_host_command(tokens,request,std::chrono::steady_clock::now());if(mode==251){const auto cancel=expect_cancel(pipe,request,epoch);admit_cancel(tokens,cancel);write_frame(pipe,reply(cancel,message_kind::cancel_ack,epoch,{}));CloseHandle(pipe);return 0;}const auto text=command_text(request);if(targeted){tokens.consume_targeted_dispatch(request.operation,request.generation,read_uuid(request.body),text,[]{return true;});write_frame(pipe,reply(request,message_kind::dispatch_reply,epoch,{2}),fragmented);break;}const auto count=tokens.consume_dispatch(request.operation,request.generation,read_uuid(request.body),text,[&]{return static_cast<std::uint32_t>(text.size()*2);});write_frame(pipe,reply(request,message_kind::dispatch_reply,epoch,submission_count_body(count)),fragmented);break;}
            case message_kind::observe: (void)admit_host_command(tokens,request,std::chrono::steady_clock::now());if(mode==237){const auto cancel=expect_cancel(pipe,request,epoch);admit_cancel(tokens,cancel);write_frame(pipe,reply(cancel,message_kind::cancel_ack,epoch,{}));CloseHandle(pipe);return 0;}tokens.complete_observe(request.operation,request.generation);if(mode==238){auto malformed=encode(reply(request,message_kind::observe_reply,epoch,{0}));malformed.push_back(0);write_u32(malformed,read_u32(malformed)+1);write_bytes(pipe,malformed,fragmented);}else write_frame(pipe,reply(request,message_kind::observe_reply,epoch,{0}),fragmented);break;
            case message_kind::cancel: admit_cancel(tokens,request);write_frame(pipe,reply(request,message_kind::cancel_ack,epoch,{}),fragmented);break;
            case message_kind::shutdown: tokens.close_active();write_frame(pipe,reply(request,message_kind::bye,epoch,{}),fragmented);CloseHandle(pipe);return 0;
            default:throw protocol_error{};
        }}
    }catch(...){CloseHandle(pipe);return 5;}
}
