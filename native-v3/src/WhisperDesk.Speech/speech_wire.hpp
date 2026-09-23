#pragma once
#define NOMINMAX
#include <Windows.h>
#include <wincrypt.h>
#include <json.hpp>
#include <algorithm>
#include <set>
#include <string>
#include <vector>
#include <cstdint>
#include <stdexcept>

namespace whisperdesk::wire {
using Json=nlohmann::json;
struct Invalid:std::runtime_error { Invalid():runtime_error("invalid speech protocol"){} };
inline constexpr size_t maximum_frame=1048576;
inline void require(bool ok){if(!ok) throw Invalid();}
inline bool hex(const std::string& value){return std::all_of(value.begin(),value.end(),[](char c){return (c>='0'&&c<='9')||(c>='a'&&c<='f');});}
inline void fields(const Json& value,std::initializer_list<const char*> names){require(value.is_object()&&value.size()==names.size());for(auto name:names)require(value.contains(name));}
inline int64_t integer(const Json& value,const char* key,int64_t minimum,int64_t maximum){
    const auto& number=value.at(key); require(number.is_number_integer());
    if(number.is_number_unsigned()) require(number.get<uint64_t>()<=static_cast<uint64_t>(INT64_MAX));
    const auto n=number.get<int64_t>(); require(n>=minimum&&n<=maximum);return n;
}
inline std::string string(const Json& value,const char* key,size_t maximum,bool empty=false){
    const auto& field=value.at(key);require(field.is_string());auto s=field.get<std::string>();
    require((empty||!s.empty())&&s.size()<=maximum&&s.find('\0')==std::string::npos);return s;
}
inline std::vector<std::byte> pcm(const std::string& s){
    require(!s.empty()&&s.size()<=3416);DWORD n=0;
    require(CryptStringToBinaryA(s.data(),static_cast<DWORD>(s.size()),CRYPT_STRING_BASE64|CRYPT_STRING_STRICT,nullptr,&n,nullptr,nullptr)!=0);
    require(n>=2&&n<=2560&&n%2==0);std::vector<std::byte> bytes(n);
    require(CryptStringToBinaryA(s.data(),static_cast<DWORD>(s.size()),CRYPT_STRING_BASE64|CRYPT_STRING_STRICT,reinterpret_cast<BYTE*>(bytes.data()),&n,nullptr,nullptr)!=0);
    DWORD encoded=0;require(CryptBinaryToStringA(reinterpret_cast<const BYTE*>(bytes.data()),n,CRYPT_STRING_BASE64|CRYPT_STRING_NOCRLF,nullptr,&encoded)!=0);
    std::string canonical(encoded,'\0');require(CryptBinaryToStringA(reinterpret_cast<const BYTE*>(bytes.data()),n,CRYPT_STRING_BASE64|CRYPT_STRING_NOCRLF,canonical.data(),&encoded)!=0);
    if(!canonical.empty()&&canonical.back()=='\0')canonical.pop_back();require(canonical==s);return bytes;
}
inline Json parse(const std::string& line){
    try {
        require(!line.empty()&&line.size()<=maximum_frame&&static_cast<unsigned char>(line[0])!=0xef);
        std::vector<std::set<std::string>> keys;
        auto callback=[&](int depth,Json::parse_event_t event,Json& value){
            require(depth<=16);
            if(event==Json::parse_event_t::object_start){require(depth<16);keys.emplace_back();}
            if(event==Json::parse_event_t::array_start)require(depth<16);
            if(event==Json::parse_event_t::key)require(keys.back().insert(value.get<std::string>()).second);
            if(event==Json::parse_event_t::object_end)keys.pop_back();
            return true;
        };
        auto root=Json::parse(line,callback);
        fields(root,{"version","requestId","sessionId","type","payload"});integer(root,"version",1,1);integer(root,"requestId",1,INT64_MAX);
        auto type=string(root,"type",32);bool session=!root.at("sessionId").is_null();
        if(session){auto id=string(root,"sessionId",32);require(id.size()==32&&hex(id)&&id!=std::string(32,'0'));}
        bool session_type=type=="start"||type=="audio"||type=="end"||type=="cancel"||type=="started"||type=="partial"||type=="ack"||type=="final"||type=="finished"||type=="cancelled";
        if(type!="error")require(session==session_type);
        auto& p=root.at("payload");
        if(type=="hello"||type=="start"||type=="cancel"||type=="shutdown"||type=="started"||type=="cancelled"||type=="bye")fields(p,{});
        else if(type=="helloAck"){fields(p,{"runtimeArchive","actualBackend"});string(p,"runtimeArchive",128);require(p.at("actualBackend").is_null());}
        else if(type=="load"){
            fields(p,{"modelPath","sha256","bytes","device"});string(p,"modelPath",32767);auto h=string(p,"sha256",64);require(h.size()==64&&hex(h));integer(p,"bytes",1,INT64_MAX);integer(p,"device",-1,32);
        }else if(type=="loaded"){fields(p,{"reused","device","actualBackend"});require(p.at("reused").is_boolean()&&p.at("actualBackend").is_null());integer(p,"device",-1,32);}
        else if(type=="audio"){fields(p,{"sequence","sampleOffset","pcm"});integer(p,"sequence",0,28799999);integer(p,"sampleOffset",0,28799999);pcm(string(p,"pcm",3416));}
        else if(type=="ack"){fields(p,{"sequence","sampleOffset"});integer(p,"sequence",0,28799999);integer(p,"sampleOffset",1,28800000);}
        else if(type=="end"||type=="finished"){fields(p,{"totalSamples"});integer(p,"totalSamples",1,28800000);}
        else if(type=="partial"||type=="final"){fields(p,{"text"});string(p,"text",131072,true);}
        else if(type=="error"){fields(p,{"code"});auto code=string(p,"code",32);require(code=="model_missing"||code=="model_hash_mismatch"||code=="runtime_missing"||code=="provider_failed"||code=="protocol_error");}
        else throw Invalid();
        return root;
    }catch(...){throw Invalid();}
}
}
