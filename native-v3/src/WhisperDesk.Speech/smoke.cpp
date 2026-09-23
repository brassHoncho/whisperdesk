#include "speech.hpp"
#define NOMINMAX
#include <Windows.h>
#include <Psapi.h>
#include <array>
#include <chrono>
#include <fstream>
#include <sstream>
#include <algorithm>
#include <cstdio>

using namespace whisperdesk::speech;
using Clock=std::chrono::steady_clock;
namespace {
std::string quote(const std::string& s) {
    std::string out="\"";
    for(unsigned char c:s) {
        if(c=='"'||c=='\\') {out+='\\';out+=c;}
        else if(c<32) {const char* h="0123456789abcdef";out+="\\u00";out+=h[c>>4];out+=h[c&15];}
        else out+=c;
    }
    return out+'"';
}
struct Report {
    HANDLE handle=INVALID_HANDLE_VALUE;
    explicit Report(const std::filesystem::path& path) {
        handle=CreateFileW(path.c_str(),GENERIC_WRITE,FILE_SHARE_READ,nullptr,CREATE_NEW,FILE_ATTRIBUTE_NORMAL,nullptr);
        if(handle==INVALID_HANDLE_VALUE) throw Error("report creation failed");
    }
    ~Report(){CloseHandle(handle);}
    void line(const std::string& value) {
        std::string s=value+'\n'; DWORD n=0;
        if(!WriteFile(handle,s.data(),static_cast<DWORD>(s.size()),&n,nullptr)||n!=s.size()) throw Error("report write failed");
        FlushFileBuffers(handle);
    }
};
void contain_sdk_output() {
    // Must happen before loading any SDK DLL: each CRT then inherits NUL handles.
    HANDLE sink=CreateFileW(L"NUL",GENERIC_WRITE,FILE_SHARE_READ|FILE_SHARE_WRITE,nullptr,OPEN_EXISTING,0,nullptr);
    if(sink==INVALID_HANDLE_VALUE || !SetStdHandle(STD_OUTPUT_HANDLE,sink) || !SetStdHandle(STD_ERROR_HANDLE,sink)) throw Error("output containment failed");
    FILE* stream=nullptr;
    if(freopen_s(&stream,"NUL","w",stdout)||freopen_s(&stream,"NUL","w",stderr)) throw Error("output containment failed");
    // sink remains process-owned so SDK CRTs can use it through DLL teardown.
}
uint16_t u16(const std::vector<std::byte>& b,size_t i) { return static_cast<uint16_t>(std::to_integer<unsigned>(b[i]) | std::to_integer<unsigned>(b[i+1])<<8); }
uint32_t u32(const std::vector<std::byte>& b,size_t i) { return u16(b,i) | static_cast<uint32_t>(u16(b,i+2))<<16; }
bool tag(const std::vector<std::byte>& b,size_t i,const char* s) {return std::equal(s,s+4,reinterpret_cast<const char*>(b.data()+i));}
std::vector<std::byte> wav(const std::filesystem::path& path) {
    auto size=std::filesystem::file_size(path);
    if(size<44 || size>57601024) throw Error("invalid synthetic WAV");
    std::ifstream in(path,std::ios::binary); std::vector<std::byte> b(static_cast<size_t>(size));
    if(!in.read(reinterpret_cast<char*>(b.data()),static_cast<std::streamsize>(size))) throw Error("synthetic WAV unavailable");
    if(!tag(b,0,"RIFF")||!tag(b,8,"WAVE")||u32(b,4)!=size-8) throw Error("invalid synthetic WAV");
    bool format=false; std::vector<std::byte> audio;
    for(size_t i=12;i+8<=b.size();) {
        auto n=u32(b,i+4); size_t start=i+8;
        if(n>b.size()-start) throw Error("invalid synthetic WAV");
        if(tag(b,i,"fmt ")) {if(format||n<16||u16(b,start)!=1||u16(b,start+2)!=1||u32(b,start+4)!=16000||u32(b,start+8)!=32000||u16(b,start+12)!=2||u16(b,start+14)!=16) throw Error("invalid synthetic PCM format"); format=true;}
        if(tag(b,i,"data")) {if(!audio.empty()||n==0||n%2||n>57600000) throw Error("invalid synthetic PCM length"); audio.assign(b.begin()+start,b.begin()+start+n);}
        i=start+n+(n%2);
    }
    if(!format||audio.empty()) throw Error("missing synthetic PCM");
    return audio;
}
long long ms(Clock::time_point start) {return std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now()-start).count();}
void check_model_sharing(const std::filesystem::path& path,bool locked) {
    // Request mutation rights but never write, truncate, rename or delete data.
    HANDLE handle=CreateFileW(path.c_str(),GENERIC_WRITE|DELETE,FILE_SHARE_READ,nullptr,OPEN_EXISTING,0,nullptr);
    DWORD error=GetLastError();
    if(handle!=INVALID_HANDLE_VALUE) CloseHandle(handle);
    if(locked ? (handle!=INVALID_HANDLE_VALUE || error!=ERROR_SHARING_VIOLATION) : handle==INVALID_HANDLE_VALUE) throw Error("model sharing acceptance failed");
}
void modules(Report& report,const std::filesystem::path& runtime) {
    std::array<HMODULE,1024> list{}; DWORD bytes=0;
    if(!EnumProcessModules(GetCurrentProcess(),list.data(),static_cast<DWORD>(sizeof(list)),&bytes)||bytes>sizeof(list)) throw Error("module audit failed");
    wchar_t windows[MAX_PATH]; GetWindowsDirectoryW(windows,MAX_PATH);
    auto lower=[](std::wstring s){std::transform(s.begin(),s.end(),s.begin(),[](wchar_t c){return static_cast<wchar_t>(towlower(c));});return s;};
    auto root=lower(std::filesystem::canonical(runtime).native())+L"\\";
    auto system=lower(windows)+L"\\";
    for(size_t i=0;i<bytes/sizeof(HMODULE);++i) {
        std::array<wchar_t,32768> path{};
        if(!GetModuleFileNameW(list[i],path.data(),static_cast<DWORD>(path.size()))) throw Error("module audit failed");
        auto p=lower(path.data());
        bool allowed=i==0 || p.starts_with(root) || p.starts_with(system);
        auto name=std::filesystem::path(path.data()).filename().u8string();
        report.line("{\"event\":\"module\",\"name\":"+quote(std::string(name.begin(),name.end()))+",\"allowed\":"+(allowed?"true":"false")+"}");
        if(!allowed) throw Error("unexpected runtime module origin");
    }
}
}
int wmain(int argc,wchar_t** argv) {
    if(argc!=8) return 2; // runtime model trusted-sha trusted-bytes device WAV unique-report
    try {
        Report report(argv[7]);
        try {
            contain_sdk_output();
            std::wstring wide_hash(argv[3]); std::string hash;
            for(wchar_t c:wide_hash) { if(c>127) throw Error("invalid expected hash"); hash+=static_cast<char>(c); }
            auto audio=wav(argv[6]); auto load_start=Clock::now();
            auto api=Api::load(argv[1]);
            auto engine_owner=std::make_unique<Engine>(api,ModelSpec{argv[2],hash,std::stoull(argv[4]),std::stoi(argv[5])});
            auto& engine=*engine_owner;
            check_model_sharing(argv[2],true);
            report.line("{\"event\":\"model_mutation_denied\"}");
            report.line("{\"event\":\"ready\",\"requested_device\":"+std::to_string(engine.requested_device())+",\"actual_backend\":null,\"load_ms\":"+std::to_string(ms(load_start))+",\"process_codepage\":"+std::to_string(GetACP())+"}");
            for(int run=1;run<=2;++run) {
                auto id="synthetic-"+std::to_string(run); auto start=Clock::now(); engine.start(id);
                bool partial=false; uint64_t sequence=0;
                for(size_t offset=0;offset<audio.size();) {
                    size_t count=std::min<size_t>(2560,audio.size()-offset);
                    engine.push({id,sequence++,offset/2,std::span(audio).subspan(offset,count),{}}); offset+=count;
                    for(const auto& r:engine.pull(id)) {
                        if(!r.final&&!r.text.empty()) partial=true;
                        report.line("{\"event\":\"partial\",\"session\":"+quote(id)+",\"before_finish\":true,\"feed_samples\":"+std::to_string(offset/2)+",\"elapsed_ms\":"+std::to_string(ms(start))+",\"text\":"+quote(r.text)+"}");
                    }
                }
                report.line("{\"event\":\"finish_called\",\"session\":"+quote(id)+",\"elapsed_ms\":"+std::to_string(ms(start))+"}");
                for(const auto& r:engine.finish(id)) report.line("{\"event\":"+quote(r.final?"final":"tail_partial")+",\"session\":"+quote(id)+",\"elapsed_ms\":"+std::to_string(ms(start))+",\"text\":"+quote(r.text)+"}");
                if(!partial) throw Error("no nonempty partial before finish");
            }
            modules(report,argv[1]);
            engine_owner.reset();
            check_model_sharing(argv[2],false);
            report.line("{\"event\":\"recognizer_released\"}");
            api.module.reset();
            report.line("{\"event\":\"runtime_reference_released\"}");
            report.line("{\"event\":\"complete\",\"recognizers\":1,\"sessions\":2}");
            return 0;
        } catch(const Error& e) {report.line("{\"event\":\"error\",\"code\":"+quote(e.what())+"}"); return 1;}
          catch(...) {report.line("{\"event\":\"error\",\"code\":\"speech smoke failed\"}"); return 1;}
    } catch(...) {return 1;}
}
