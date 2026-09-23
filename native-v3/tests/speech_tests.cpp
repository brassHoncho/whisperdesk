#include "speech.hpp"
#include <Windows.h>
#include <array>
#include <fstream>
#include <functional>
#include <iostream>
#include <deque>
#include <thread>

using namespace whisperdesk::speech;
struct nemo_speech_asr_recognizer { int tag=7; };
struct nemo_speech_asr_stream { const nemo_speech_asr_recognition_options* options; bool finished=false; };
struct nemo_speech_asr_result { std::string text; bool final; };
namespace {
void check(bool ok) { if (!ok) throw std::runtime_error("assertion failed"); }
template<class F> void rejects(F f) { bool caught=false; try { f(); } catch (const Error&) { caught=true; } check(caught); }
struct Fake {
    static inline int recognizers=0, streams=0, results=0, creates=0;
    static inline bool fail_create=false, fail_start=false, fail_push=false, fail_next=false, fail_finish=false;
    static inline bool result_outlived_stream=false, no_final=false, double_final=false;
    static inline std::vector<float> audio;
    static inline std::deque<std::pair<std::string,bool>> pending;
    static Api api() {
        Api a;
        a.defaults=[] { nemo_speech_asr_recognition_options o{}; o.size=sizeof(o); o.max_alternatives=1; return o; };
        a.create=[](const nemo_speech_asr_recognizer_config* c,nemo_speech_asr_recognizer** out) {
            check(c->size==sizeof(*c) && c->model->size==sizeof(*c->model));
            check(c->backend->size==sizeof(*c->backend) && c->endpointing->size==sizeof(*c->endpointing));
            check(!c->endpointing->enable && c->model->path && *c->model->path);
            ++creates; *out=new nemo_speech_asr_recognizer; ++recognizers;
            return fail_create ? NEMO_SPEECH_ASR_ERROR_RUNTIME : NEMO_SPEECH_ASR_OK;
        };
        a.destroy=[](nemo_speech_asr_recognizer* r) { check(streams==0); delete r; --recognizers; };
        a.start=[](nemo_speech_asr_recognizer*,const nemo_speech_asr_recognition_options* o,nemo_speech_asr_stream** out) {
            check(o->size==sizeof(*o) && o->interim_results && std::string(o->language_code)=="en" && o->max_alternatives==1);
            *out=new nemo_speech_asr_stream{o}; ++streams;
            return fail_start ? NEMO_SPEECH_ASR_ERROR_RUNTIME : NEMO_SPEECH_ASR_OK;
        };
        a.push=[](nemo_speech_asr_stream* s,const float* x,size_t n,int32_t rate) {
            check(!s->finished && rate==16000 && std::string(s->options->request_id).size()>0);
            audio.assign(x,x+n); return fail_push ? NEMO_SPEECH_ASR_ERROR_RUNTIME : NEMO_SPEECH_ASR_OK;
        };
        a.next=[](nemo_speech_asr_stream*,nemo_speech_asr_result** out) {
            if (fail_next) { *out=new nemo_speech_asr_result{"sensitive SDK message",false}; ++results; return NEMO_SPEECH_ASR_ERROR_RUNTIME; }
            if (pending.empty()) { *out=nullptr; return NEMO_SPEECH_ASR_OK; }
            auto p=pending.front(); pending.pop_front(); *out=new nemo_speech_asr_result{p.first,p.second}; ++results; return NEMO_SPEECH_ASR_OK;
        };
        a.finish=[](nemo_speech_asr_stream* s) { s->finished=true; if(!no_final) pending.emplace_back("final tail",true); if(double_final) pending.emplace_back("extra final",true); return fail_finish ? NEMO_SPEECH_ASR_ERROR_RUNTIME : NEMO_SPEECH_ASR_OK; };
        a.close=[](nemo_speech_asr_stream* s) { if(results) result_outlived_stream=true; delete s; --streams; };
        a.is_final=[](const nemo_speech_asr_result* r) { return r->final; };
        a.transcript=[](const nemo_speech_asr_result* r,size_t) { return r->text.c_str(); };
        a.free_result=[](nemo_speech_asr_result* r) { delete r; --results; };
        return a;
    }
    static void reset() { check(recognizers==0 && streams==0 && results==0); creates=0; result_outlived_stream=no_final=double_final=false; fail_create=fail_start=fail_push=fail_next=fail_finish=false; audio.clear(); pending.clear(); }
};
const std::string abc="ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
std::filesystem::path fixture;
ModelSpec model() { return {fixture,abc,3,-1}; }
std::array<std::byte,6> pcm{std::byte{0},std::byte{128},std::byte{0},std::byte{0},std::byte{255},std::byte{127}};
Frame frame() { return {"one",0,0,pcm,{}}; }
}
int wmain() {
    std::cout << std::unitbuf;
    wchar_t temp[MAX_PATH]; GetTempPathW(MAX_PATH,temp);
    auto dir=std::filesystem::path(temp)/(L"speech-tests-"+std::to_wstring(GetCurrentProcessId()));
    std::filesystem::create_directory(dir); fixture=dir/L"模型-é.gguf";
    { std::ofstream out(fixture,std::ios::binary); out << "abc"; }
    int failures=0, passed=0;
    auto test=[&](const char* name,auto body) {
        try { Fake::reset(); body(); check(Fake::recognizers==0 && Fake::streams==0 && Fake::results==0); ++passed; std::cout << "PASS " << name << '\n'; }
        catch (const std::exception& e) { ++failures; std::cout << "FAIL " << name << ": " << e.what() << '\n'; }
    };
    test("PCM normalization and odd complete sample count",[] { Engine e(Fake::api(),model()); e.start("one"); e.push(frame()); check(Fake::audio==std::vector<float>({-1.f,0.f,32767.f/32768.f})); });
    test("warm repeated sessions and final tail ownership",[] { Engine e(Fake::api(),model()); for(int i=0;i<2;++i) { e.start("one"); check(e.pull("one").empty()); e.push(frame()); auto r=e.finish("one"); check(r.size()==1 && r[0].final && r[0].text=="final tail" && r[0].session=="one"); rejects([&]{e.push(frame());}); } check(Fake::creates==1 && Fake::streams==0); });
    test("partial revisions copied before SDK result release",[] { Engine e(Fake::api(),model()); e.start("one"); Fake::pending={{"a",false},{"a revision",false}}; auto r=e.pull("one"); check(r.size()==2 && r[0].text=="a" && r[1].text=="a revision" && !r[1].final && Fake::results==0); e.cancel("one"); });
    test("reject invalid lengths formats and sequence without advancing",[] { Engine e(Fake::api(),model()); e.start("one"); auto f=frame(); f.pcm16le={}; rejects([&]{e.push(f);}); f=frame(); f.pcm16le=f.pcm16le.first(3); rejects([&]{e.push(f);}); std::array<std::byte,2562> big{}; f=frame(); f.pcm16le=big; rejects([&]{e.push(f);}); for(auto fmt : {PcmFormat{8000,1,16},PcmFormat{16000,2,16},PcmFormat{16000,1,32}}) { f=frame(); f.format=fmt; rejects([&]{e.push(f);}); } f=frame(); f.sequence=1; rejects([&]{e.push(f);}); f=frame(); f.sample_offset=1; rejects([&]{e.push(f);}); f=frame(); f.session="other"; rejects([&]{e.push(f);}); e.push(frame()); rejects([&]{e.push(frame());}); f=frame(); f.sequence=1; f.sample_offset=3; e.push(f); });
    test("session exclusion and cancellation preserves warm model",[] { Engine e(Fake::api(),model()); rejects([&]{e.start("");}); e.start("one"); rejects([&]{e.start("two");}); rejects([&]{e.finish("two");}); rejects([&]{e.cancel("two");}); e.cancel("one"); rejects([&]{e.finish("one");}); e.start("two"); e.cancel("two"); check(Fake::creates==1); });
    test("hash and size rejection before recognizer activation",[] { auto m=model(); m.expected_sha256=std::string(64,'0'); rejects([&]{Engine e(Fake::api(),m);}); m=model(); m.expected_bytes=4; rejects([&]{Engine e(Fake::api(),m);}); m=model(); m.path=L"relative.gguf"; rejects([&]{Engine e(Fake::api(),m);}); m=model(); m.device=-2; rejects([&]{Engine e(Fake::api(),m);}); check(Fake::creates==0); });
    test("Unicode model read lock denies mutation and releases",[] { { Engine e(Fake::api(),model()); HANDLE h=CreateFileW(fixture.c_str(),GENERIC_WRITE,FILE_SHARE_READ,nullptr,OPEN_EXISTING,0,nullptr); check(h==INVALID_HANDLE_VALUE && GetLastError()==ERROR_SHARING_VIOLATION); check(!DeleteFileW(fixture.c_str()) && GetLastError()==ERROR_SHARING_VIOLATION); HANDLE read=CreateFileW(fixture.c_str(),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,0,nullptr); check(read!=INVALID_HANDLE_VALUE); CloseHandle(read); } HANDLE h=CreateFileW(fixture.c_str(),GENERIC_WRITE,FILE_SHARE_READ,nullptr,OPEN_EXISTING,0,nullptr); check(h!=INVALID_HANDLE_VALUE); CloseHandle(h); });
    test("SDK failure releases handles and exposes sanitized error",[] { for(int which=0;which<5;++which) { Fake::fail_create=which==0; Fake::fail_start=which==1; Fake::fail_push=which==2; Fake::fail_next=which==3; Fake::fail_finish=which==4; bool failed=false; try { Engine e(Fake::api(),model()); e.start("one"); e.push(frame()); e.pull("one"); e.finish("one"); } catch(const Error& ex) { failed=true; check(std::string(ex.what()).find("sensitive")==std::string::npos); } check(failed && Fake::recognizers==0 && Fake::streams==0 && Fake::results==0); Fake::pending.clear(); } });
    test("foreign thread rejected before SDK state changes",[] { Engine e(Fake::api(),model()); e.start("one"); bool rejected=false; std::thread t([&]{ try {e.push(frame());} catch(const Error&) {rejected=true;} }); t.join(); check(rejected && Fake::audio.empty()); e.cancel("one"); });
    test("error result destroyed before its stream is closed",[] { Engine e(Fake::api(),model()); e.start("one"); Fake::fail_next=true; rejects([&]{e.pull("one");}); check(!Fake::result_outlived_stream && Fake::results==0 && Fake::streams==0); });
    test("missing duplicate or premature finals fail the session",[] { Engine e(Fake::api(),model()); e.start("one"); Fake::no_final=true; rejects([&]{e.finish("one");}); rejects([&]{e.push(frame());}); Fake::no_final=false; Fake::double_final=true; e.start("one"); rejects([&]{e.finish("one");}); Fake::double_final=false; e.start("one"); Fake::pending={{"early final",true}}; rejects([&]{e.pull("one");}); e.start("recovery"); auto r=e.finish("recovery"); check(r.size()==1 && r[0].final); });
    test("30 minute cap rejects additional sample",[] { Engine e(Fake::api(),model()); e.start("one"); std::array<std::byte,2560> block{}; for(uint64_t i=0;i<22500;++i) e.push({"one",i,i*1280,block,{}}); rejects([&]{e.push({"one",22500,28800000,pcm,{}});}); });
    std::error_code cleanup_error;
    std::filesystem::remove(fixture,cleanup_error); std::filesystem::remove(dir,cleanup_error);
    std::cout << passed << " passed, " << failures << " failed\n";
    return failures ? 1 : 0;
}
