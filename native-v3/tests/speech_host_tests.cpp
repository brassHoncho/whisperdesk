#include "host_session.hpp"
#include <fstream>
#include <iostream>
#include <deque>
using namespace whisperdesk;
struct nemo_speech_asr_recognizer {};
struct nemo_speech_asr_stream {std::deque<std::pair<std::string,bool>> pending;};
struct nemo_speech_asr_result {std::string text;bool final;};
static int creates=0;
static std::vector<float> received;
static speech::Api fake(){
    speech::Api a;
    a.defaults=[] {nemo_speech_asr_recognition_options o{};return o;};
    a.create=[](const nemo_speech_asr_recognizer_config*,nemo_speech_asr_recognizer** out){++creates;*out=new nemo_speech_asr_recognizer;return NEMO_SPEECH_ASR_OK;};
    a.destroy=[](nemo_speech_asr_recognizer* p){delete p;};
    a.start=[](nemo_speech_asr_recognizer*,const nemo_speech_asr_recognition_options*,nemo_speech_asr_stream** out){*out=new nemo_speech_asr_stream;return NEMO_SPEECH_ASR_OK;};
    a.push=[](nemo_speech_asr_stream* s,const float* p,size_t n,int32_t){received.assign(p,p+n);s->pending.emplace_back("synthetic revision",false);return NEMO_SPEECH_ASR_OK;};
    a.next=[](nemo_speech_asr_stream* s,nemo_speech_asr_result** out){if(s->pending.empty()){*out=nullptr;}else{auto p=s->pending.front();s->pending.pop_front();*out=new nemo_speech_asr_result{p.first,p.second};}return NEMO_SPEECH_ASR_OK;};
    a.finish=[](nemo_speech_asr_stream* s){s->pending.emplace_back("synthetic final",true);return NEMO_SPEECH_ASR_OK;};
    a.close=[](nemo_speech_asr_stream* p){delete p;};
    a.is_final=[](const nemo_speech_asr_result* p){return p->final;};
    a.transcript=[](const nemo_speech_asr_result* p,size_t){return p->text.c_str();};
    a.free_result=[](nemo_speech_asr_result* p){delete p;};return a;
}
int main(){
    auto model=std::filesystem::temp_directory_path()/("host-fixture-"+std::to_string(GetCurrentProcessId())+".gguf");
    {std::ofstream file(model,std::ios::binary);file<<"abc";}
    int result=1;
    try {
        std::vector<wire::Json> replies;
        host::Session session(fake(),"synthetic-runtime",[&](const wire::Json& m){replies.push_back(wire::parse(m.dump()));});
        int64_t id=0;
        auto send=[&](const char* type,wire::Json sid,wire::Json payload){session.accept(wire::parse(wire::Json{{"version",1},{"requestId",++id},{"sessionId",sid},{"type",type},{"payload",payload}}.dump()));};
        auto empty=wire::Json::object();
        auto path=model.u8string();
        wire::Json spec={{"modelPath",std::string(path.begin(),path.end())},{"sha256","ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"},{"bytes",3},{"device",-1}};
        send("hello",nullptr,empty);
        for(const auto* sid:{"11111111111111111111111111111111","22222222222222222222222222222222"}){
            send("load",nullptr,spec);send("start",sid,empty);
            send("audio",sid,{{"sequence",0},{"sampleOffset",0},{"pcm","AIAAAP9/"}});
            wire::require(replies[replies.size()-2]["type"]=="partial"&&replies.back()["type"]=="ack");
            wire::require(received==std::vector<float>({-1.f,0.f,32767.f/32768.f}));
            send("end",sid,{{"totalSamples",3}});wire::require(replies[replies.size()-2]["type"]=="final"&&replies.back()["type"]=="finished");
        }
        wire::require(creates==1);
        spec["device"]=0;send("load",nullptr,spec);wire::require(creates==2);
        send("start","33333333333333333333333333333333",empty);
        bool rejected=false;try{send("audio","33333333333333333333333333333333",{{"sequence",1},{"sampleOffset",0},{"pcm","AAA="}});}catch(...){rejected=true;}
        wire::require(rejected);
        auto rejects=[&](auto operation){bool failed=false;try{operation();}catch(...){failed=true;}wire::require(failed);};
        send("audio","33333333333333333333333333333333",{{"sequence",0},{"sampleOffset",0},{"pcm","AAA="}});
        rejects([&]{send("audio","33333333333333333333333333333333",{{"sequence",0},{"sampleOffset",0},{"pcm","AAA="}});});
        const auto count=replies.size();
        rejects([&]{send("end","33333333333333333333333333333333",{{"totalSamples",2}});});
        wire::require(replies.size()==count);
        rejects([&]{send("load",nullptr,spec);});
        rejects([&]{send("cancel","44444444444444444444444444444444",empty);});
        send("cancel","33333333333333333333333333333333",empty);
        rejects([&]{send("start","33333333333333333333333333333333",empty);});
        auto bad=spec;bad["sha256"]=std::string(64,'0');
        bool sanitized=false;try{send("load",nullptr,bad);}catch(const speech::Error& error){sanitized=std::string(host::category(error))=="model_hash_mismatch"&&std::string(error.what()).find(model.string())==std::string::npos;}
        wire::require(sanitized);
        send("load",nullptr,spec);send("shutdown",nullptr,empty);wire::require(session.closed());
        std::cout<<"PASS warm recognizer, config reload, fake-ABI revisions, exact PCM, sequence/duplicate/total/state/session rejection, sanitized model error and shutdown\n";result=0;
    }catch(...){std::cerr<<"FAIL host session contract\n";}
    std::error_code ignored;std::filesystem::remove(model,ignored);return result;
}
