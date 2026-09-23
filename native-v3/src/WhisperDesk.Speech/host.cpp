#include "host_session.hpp"
#include <array>
#include <charconv>
#include <cstdio>

namespace {
struct Pipe {
    HANDLE handle=INVALID_HANDLE_VALUE;
    std::array<char,4096> buffer{};
    size_t position=0,length=0;
    ~Pipe(){if(handle!=INVALID_HANDLE_VALUE)CloseHandle(handle);}
    std::string read(){
        std::string line;
        for(;;){
            if(position==length){DWORD count=0;whisperdesk::wire::require(ReadFile(handle,buffer.data(),static_cast<DWORD>(buffer.size()),&count,nullptr)&&count);position=0;length=count;}
            char c=buffer[position++];if(c=='\n')return line;
            whisperdesk::wire::require(line.size()<whisperdesk::wire::maximum_frame);line+=c;
        }
    }
    void write(const whisperdesk::wire::Json& value){
        auto line=value.dump();whisperdesk::wire::require(line.size()<=whisperdesk::wire::maximum_frame);line+='\n';DWORD count=0;
        whisperdesk::wire::require(WriteFile(handle,line.data(),static_cast<DWORD>(line.size()),&count,nullptr)&&count==line.size());
    }
};
void contain(){
    HANDLE sink=CreateFileW(L"NUL",GENERIC_WRITE,FILE_SHARE_READ|FILE_SHARE_WRITE,nullptr,OPEN_EXISTING,0,nullptr);
    whisperdesk::wire::require(sink!=INVALID_HANDLE_VALUE&&SetStdHandle(STD_OUTPUT_HANDLE,sink)&&SetStdHandle(STD_ERROR_HANDLE,sink));
    FILE* output=nullptr;whisperdesk::wire::require(!freopen_s(&output,"NUL","w",stdout)&&!freopen_s(&output,"NUL","w",stderr));
}
}
int wmain(int argc,wchar_t** argv){
    // Only connection metadata and selected runtime are command-line arguments. No model/audio.
    if(argc!=5)return 2;
    try{
        contain();std::wstring name=argv[1];
        whisperdesk::wire::require(name.starts_with(L"whisperdesk-")&&name.size()==44);
        for(auto c:name.substr(12))whisperdesk::wire::require((c>=L'0'&&c<=L'9')||(c>=L'a'&&c<=L'f'));
        wchar_t* end=nullptr;auto parent=wcstoul(argv[2],&end,10);whisperdesk::wire::require(parent&&end&&!*end);
        Pipe pipe;pipe.handle=CreateFileW((L"\\\\.\\pipe\\"+name).c_str(),GENERIC_READ|GENERIC_WRITE,0,nullptr,OPEN_EXISTING,SECURITY_SQOS_PRESENT|SECURITY_IDENTIFICATION,nullptr);
        whisperdesk::wire::require(pipe.handle!=INVALID_HANDLE_VALUE);
        ULONG server=0;whisperdesk::wire::require(GetNamedPipeServerProcessId(pipe.handle,&server)&&server==parent);
        auto first=whisperdesk::wire::parse(pipe.read());whisperdesk::wire::require(first.at("type")=="hello");
        auto runtime=std::filesystem::path(argv[3]);whisperdesk::wire::require(runtime.is_absolute());
        auto archive8=std::filesystem::path(argv[4]).u8string();std::string archive(archive8.begin(),archive8.end());
        whisperdesk::wire::require(!archive.empty()&&archive.size()<=128);
        whisperdesk::speech::Api api;
        try{api=whisperdesk::speech::Api::load(runtime);}catch(...){pipe.write({{"version",1},{"requestId",first["requestId"]},{"sessionId",nullptr},{"type","error"},{"payload",{{"code","runtime_missing"}}}});return 1;}
        whisperdesk::host::Session session(api,archive,[&](const auto& message){pipe.write(message);});
        session.accept(first);
        while(!session.closed()){
            auto request=whisperdesk::wire::parse(pipe.read());
            try{session.accept(request);}
            catch(const whisperdesk::speech::Error& error){pipe.write({{"version",1},{"requestId",request["requestId"]},{"sessionId",request["sessionId"]},{"type","error"},{"payload",{{"code",whisperdesk::host::category(error)}}}});return 1;}
            catch(...){pipe.write({{"version",1},{"requestId",request["requestId"]},{"sessionId",request["sessionId"]},{"type","error"},{"payload",{{"code","protocol_error"}}}});return 1;}
        }
        return 0;
    }catch(...){return 1;}
}
