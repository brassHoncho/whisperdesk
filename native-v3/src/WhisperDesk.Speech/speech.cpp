#include "speech.hpp"
#define NOMINMAX
#include <Windows.h>
#include <bcrypt.h>
#include <array>
#include <algorithm>
#include <thread>

namespace whisperdesk::speech {
namespace {
struct File {
    HANDLE value=INVALID_HANDLE_VALUE;
    ~File() { if(value!=INVALID_HANDLE_VALUE) CloseHandle(value); }
};
std::string utf8(const std::wstring& value) {
    if(value.size()>32767 || value.find(L'\0')!=std::wstring::npos) throw Error("invalid model path");
    int n=WideCharToMultiByte(CP_UTF8,WC_ERR_INVALID_CHARS,value.data(),static_cast<int>(value.size()),nullptr,0,nullptr,nullptr);
    if(!n) throw Error("invalid model path");
    std::string out(n,'\0');
    if(WideCharToMultiByte(CP_UTF8,WC_ERR_INVALID_CHARS,value.data(),static_cast<int>(value.size()),out.data(),n,nullptr,nullptr)!=n) throw Error("invalid model path");
    return out;
}
void verify(File& file,const ModelSpec& model) {
    if(!model.path.is_absolute() || model.expected_bytes==0 || model.device < -1 ||
       model.expected_sha256.size()!=64 || !std::all_of(model.expected_sha256.begin(),model.expected_sha256.end(),[](char c){return (c>='0'&&c<='9')||(c>='a'&&c<='f');})) throw Error("invalid model specification");
    file.value=CreateFileW(model.path.c_str(),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,FILE_FLAG_SEQUENTIAL_SCAN,nullptr);
    if(file.value==INVALID_HANDLE_VALUE) throw Error("model unavailable");
    LARGE_INTEGER size{};
    if(!GetFileSizeEx(file.value,&size) || static_cast<uint64_t>(size.QuadPart)!=model.expected_bytes) throw Error("model size mismatch");
    struct Hash {
        BCRYPT_ALG_HANDLE algorithm=nullptr; BCRYPT_HASH_HANDLE hash=nullptr;
        ~Hash(){if(hash) BCryptDestroyHash(hash); if(algorithm) BCryptCloseAlgorithmProvider(algorithm,0);}
    } h;
    if(BCryptOpenAlgorithmProvider(&h.algorithm,BCRYPT_SHA256_ALGORITHM,nullptr,0)<0 || BCryptCreateHash(h.algorithm,&h.hash,nullptr,0,nullptr,0,0)<0) throw Error("model verification failed");
    std::array<UCHAR,65536> buffer{}; DWORD got=0; uint64_t read=0;
    do {
        if(!ReadFile(file.value,buffer.data(),static_cast<DWORD>(buffer.size()),&got,nullptr)) throw Error("model verification failed");
        if(got && BCryptHashData(h.hash,buffer.data(),got,0)<0) throw Error("model verification failed");
        read+=got;
    } while(got);
    std::array<UCHAR,32> digest{};
    if(read!=model.expected_bytes || BCryptFinishHash(h.hash,digest.data(),static_cast<ULONG>(digest.size()),0)<0) throw Error("model verification failed");
    std::string hex; for(auto b:digest) { hex+="0123456789abcdef"[b>>4]; hex+="0123456789abcdef"[b&15]; }
    if(hex!=model.expected_sha256) throw Error("model hash mismatch");
}
}
struct Engine::Impl {
    Api api;
    File file;
    const int device;
    const std::thread::id owner=std::this_thread::get_id();
    std::string model_path, session, language="en";
    nemo_speech_asr_backend_config backend{};
    nemo_speech_asr_model_config model_config{};
    nemo_speech_asr_endpointing_config endpoint{};
    nemo_speech_asr_recognizer_config config{};
    nemo_speech_asr_recognition_options options{};
    nemo_speech_asr_recognizer* recognizer=nullptr;
    nemo_speech_asr_stream* stream=nullptr;
    uint64_t sequence=0, samples=0;
    bool finishing=false;
    Impl(Api a,int d):api(std::move(a)),device(d) {}
    ~Impl() { close(); if(recognizer) api.destroy(recognizer); }
    void close() noexcept { if(stream) { api.close(stream); stream=nullptr; } session.clear(); finishing=false; }
    void thread() const { if(std::this_thread::get_id()!=owner) throw Error("speech owner thread required"); }
    void active(const std::string& id) const { thread(); if(!stream || id!=session) throw Error("invalid speech session"); }
    void status(nemo_speech_asr_status s) { if(s!=NEMO_SPEECH_ASR_OK) { close(); throw Error("speech runtime failure"); } }
    std::vector<Result> drain() {
        std::vector<Result> out;
        size_t final_count=0;
        try {
            for(size_t count=0;count<65536;++count) {
                nemo_speech_asr_result* raw=nullptr;
                auto s=api.next(stream,&raw);
                std::unique_ptr<nemo_speech_asr_result,decltype(api.free_result)> result(raw,api.free_result);
                if(s!=NEMO_SPEECH_ASR_OK) result.reset();
                status(s);
                if(!raw) {
                    if(finishing && final_count!=1) throw Error("missing terminal speech result");
                    return out;
                }
                bool final=api.is_final(raw);
                if(final && (!finishing || ++final_count>1)) throw Error("unexpected terminal speech result");
                const char* text=api.transcript(raw,0);
                out.push_back({session,text ? text : "",final});
            }
            throw Error("speech result limit exceeded");
        } catch(...) { close(); throw; }
    }
};
Engine::Engine(Api api,const ModelSpec& model):impl_(std::make_unique<Impl>(std::move(api),model.device)) {
    auto& p=*impl_;
    if(!p.api.create || !p.api.destroy || !p.api.defaults || !p.api.start || !p.api.push || !p.api.next || !p.api.finish || !p.api.close || !p.api.is_final || !p.api.transcript || !p.api.free_result) throw Error("incomplete speech ABI");
    verify(p.file,model);
    p.model_path=utf8(model.path.native());
    p.backend={sizeof(p.backend),model.device};
    p.model_config={sizeof(p.model_config),p.model_path.c_str(),nullptr};
    p.endpoint={sizeof(p.endpoint),false,false,0};
    p.config.size=sizeof(p.config); p.config.backend=&p.backend; p.config.model=&p.model_config; p.config.endpointing=&p.endpoint;
    p.status(p.api.create(&p.config,&p.recognizer));
    if(!p.recognizer) throw Error("speech recognizer unavailable");
}
Engine::~Engine()=default;
void Engine::start(std::string session) {
    auto& p=*impl_; p.thread();
    if(p.stream || session.empty() || session.size()>128 || session.find('\0')!=std::string::npos) throw Error("invalid speech session");
    p.session=std::move(session); p.sequence=p.samples=0; p.finishing=false;
    p.options=p.api.defaults(); p.options.size=sizeof(p.options);
    p.options.request_id=p.session.c_str(); p.options.language_code=p.language.c_str(); p.options.interim_results=true;
    p.status(p.api.start(p.recognizer,&p.options,&p.stream));
    if(!p.stream) {p.close(); throw Error("speech stream unavailable");}
}
void Engine::push(const Frame& frame) {
    auto& p=*impl_; p.active(frame.session);
    auto n=frame.pcm16le.size();
    if(p.finishing || frame.format.rate!=16000 || frame.format.channels!=1 || frame.format.bits!=16 || n==0 || n%2 || n>2560 || frame.sequence!=p.sequence || frame.sample_offset!=p.samples || p.samples+n/2>28800000) throw Error("invalid speech frame");
    std::array<float,1280> audio{};
    for(size_t i=0;i<n/2;++i) {
        int value=std::to_integer<unsigned>(frame.pcm16le[i*2]) | (std::to_integer<unsigned>(frame.pcm16le[i*2+1])<<8);
        if(value>=32768) value-=65536;
        audio[i]=static_cast<float>(value)/32768.f;
    }
    p.status(p.api.push(p.stream,audio.data(),n/2,16000));
    ++p.sequence; p.samples+=n/2;
}
std::vector<Result> Engine::pull(const std::string& session) { auto& p=*impl_; p.active(session); return p.drain(); }
std::vector<Result> Engine::finish(const std::string& session) {
    auto& p=*impl_; p.active(session); p.finishing=true;
    p.status(p.api.finish(p.stream)); auto results=p.drain(); p.close(); return results;
}
void Engine::cancel(const std::string& session) { auto& p=*impl_; p.active(session); p.close(); }
int Engine::requested_device() const noexcept { return impl_->device; }
}
