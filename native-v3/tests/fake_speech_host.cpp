// Disposable transport peer. Failure controls exist only in this test executable.
#include "speech_wire.hpp"
#include <fstream>
#include <filesystem>
using whisperdesk::wire::Json;
int wmain(int argc,wchar_t** argv){
    if(argc!=5)return 2;
    auto root=std::filesystem::path(argv[3]);
    {std::ofstream pid(root/"pid");pid<<GetCurrentProcessId();}
    std::string mode;{std::ifstream file(root/"mode");file>>mode;}
    if(mode=="connect")Sleep(30000);
    HANDLE pipe=CreateFileW((L"\\\\.\\pipe\\"+std::wstring(argv[1])).c_str(),GENERIC_READ|GENERIC_WRITE,0,nullptr,OPEN_EXISTING,0,nullptr);
    if(pipe==INVALID_HANDLE_VALUE)return 1;
    int exit=0;uint64_t total=0;std::vector<std::byte> audio;
    try{
        for(;;){
            std::string line;char c=0;DWORD n=0;
            while(ReadFile(pipe,&c,1,&n,nullptr)&&n&&c!='\n'){line+=c;if(line.size()>1048576)throw std::runtime_error("frame");}
            if(!n)break;
            auto request=whisperdesk::wire::parse(line);auto type=request["type"].get<std::string>();
            auto send=[&](const char* event,Json payload){auto message=request;message["type"]=event;message["payload"]=payload;if(mode=="stale"&&type=="audio")message["sessionId"]="ffffffffffffffffffffffffffffffff";if(mode=="correlation"&&type=="audio")message["requestId"]=999;auto s=message.dump()+'\n';DWORD written=0;if(!WriteFile(pipe,s.data(),static_cast<DWORD>(s.size()),&written,nullptr))throw std::runtime_error("closed");};
            if(type=="hello"){if(mode=="greeting")Sleep(30000);auto archive=std::filesystem::path(argv[4]).u8string();send("helloAck",{{"runtimeArchive",std::string(archive.begin(),archive.end())},{"actualBackend",nullptr}});}
            else if(type=="load"){if(mode=="load")Sleep(30000);send("loaded",{{"reused",false},{"device",request["payload"]["device"]},{"actualBackend",nullptr}});}
            else if(type=="start"){total=0;audio.clear();send("started",Json::object());}
            else if(type=="audio"){
                if(mode=="decode")Sleep(30000);if(mode=="crash"||mode=="restart")return 23;
                auto bytes=whisperdesk::wire::pcm(request["payload"]["pcm"].get<std::string>());audio.insert(audio.end(),bytes.begin(),bytes.end());total+=bytes.size()/2;
                send("partial",{{"text","synthetic revision"}});send("ack",{{"sequence",request["payload"]["sequence"]},{"sampleOffset",mode=="offset"?total+1:total}});
            }
            else if(type=="end"){
                {std::ofstream file(root/"received.pcm",std::ios::binary);file.write(reinterpret_cast<char*>(audio.data()),static_cast<std::streamsize>(audio.size()));}
                send("final",{{"text","synthetic final"}});
                if(mode=="duplicate-final")send("final",{{"text","synthetic duplicate final"}});
                send("finished",{{"totalSamples",total}});
            }
            else if(type=="cancel")send("cancelled",Json::object());
            else if(type=="shutdown"){send("bye",Json::object());break;}
        }
    }catch(...){exit=1;}
    CloseHandle(pipe);return exit;
}
