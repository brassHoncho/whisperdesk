#pragma once
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <array>
#include <algorithm>
#include <cstdint>
#include <functional>
#include <limits>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace whisperdesk::voice_edit_target {
using bytes = std::vector<std::uint8_t>;
using token = std::array<std::uint8_t,16>;
constexpr std::size_t text_limit=16384, document_limit=32767, header_size=40;
enum class operation:std::uint16_t {hello=1,capture=2,apply=3,undo=4,revoke=5,close=6,test_document=100,test_selection=101};
enum class status:std::uint16_t {request=0,ready=1,captured=2,applied=3,undone=4,revoked=5,closed=6,
    invalid=10,no_selection=11,stale=12,unsupported=13,limit=14,unknown=15};
inline bool zero(const token& value){return value==token{};}
inline std::uint64_t number(std::span<const std::uint8_t> data,std::size_t offset,std::size_t size){
    std::uint64_t result=0;for(std::size_t i=0;i<size;++i)result|=static_cast<std::uint64_t>(data[offset+i])<<(i*8);return result;
}
inline void put(bytes& data,std::uint64_t value,std::size_t size){
    for(std::size_t i=0;i<size;++i)data.push_back(static_cast<std::uint8_t>(value>>(i*8)));
}
inline std::optional<std::wstring> decode_text(std::span<const std::uint8_t> value){
    if(value.size()>text_limit)return std::nullopt;
    if(value.empty())return std::wstring{};
    const auto* source=reinterpret_cast<const char*>(value.data());
    const int count=MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,source,static_cast<int>(value.size()),nullptr,0);
    if(count<=0)return std::nullopt;
    std::wstring result(static_cast<std::size_t>(count),L'\0');
    if(MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,source,static_cast<int>(value.size()),result.data(),count)!=count||
        result.find(L'\0')!=std::wstring::npos)return std::nullopt;
    return result;
}
inline std::optional<bytes> encode_text(std::wstring_view value){
    if(value.size()>document_limit||value.find(L'\0')!=std::wstring_view::npos)return std::nullopt;
    if(value.empty())return bytes{};
    const int count=WideCharToMultiByte(CP_UTF8,WC_ERR_INVALID_CHARS,value.data(),static_cast<int>(value.size()),nullptr,0,nullptr,nullptr);
    if(count<=0||count>static_cast<int>(text_limit))return std::nullopt;
    bytes result(static_cast<std::size_t>(count));
    if(WideCharToMultiByte(CP_UTF8,WC_ERR_INVALID_CHARS,value.data(),static_cast<int>(value.size()),
        reinterpret_cast<char*>(result.data()),count,nullptr,nullptr)!=count)return std::nullopt;
    return result;
}
inline bool valid_document(std::wstring_view text,std::uint32_t start,std::uint32_t end){
    if(text.size()>document_limit||start>end||end>text.size())return false;
    for(std::size_t i=0;i<text.size();++i){
        const auto c=static_cast<std::uint16_t>(text[i]);
        if(c==0)return false;
        if(c>=0xd800&&c<=0xdbff){
            if(++i>=text.size())return false;
            const auto next=static_cast<std::uint16_t>(text[i]);
            if(next<0xdc00||next>0xdfff||start==i||end==i)return false;
        }else if(c>=0xdc00&&c<=0xdfff)return false;
    }
    return true;
}
struct message {operation op{};std::uint64_t sequence{};status result{};token authority{};bytes payload;};
inline std::optional<message> decode_request(std::span<const std::uint8_t> body){
    if(body.size()<header_size||body.size()>header_size+text_limit||number(body,0,4)!=0x45564457||
        number(body,4,2)!=1||number(body,16,2)!=0||number(body,18,2)!=0||
        number(body,36,4)!=body.size()-header_size||number(body,8,8)==0)return std::nullopt;
    message result{static_cast<operation>(number(body,6,2)),number(body,8,8),status::request,{},{}};
    std::copy_n(body.begin()+20,16,result.authority.begin());
    result.payload.assign(body.begin()+header_size,body.end());
    switch(result.op){
    case operation::capture:case operation::revoke:case operation::close:
        if(!zero(result.authority)||!result.payload.empty())return std::nullopt;break;
    case operation::apply:
        if(zero(result.authority)||result.payload.empty()||!decode_text(result.payload))return std::nullopt;break;
    case operation::undo:
        if(zero(result.authority)||!result.payload.empty())return std::nullopt;break;
    case operation::test_document:
        if(!zero(result.authority)||!decode_text(result.payload))return std::nullopt;break;
    case operation::test_selection:
        if(!zero(result.authority)||result.payload.size()!=8)return std::nullopt;break;
    default:return std::nullopt;
    }
    return result;
}
inline bytes encode_reply(const message& value){
    bytes result;result.reserve(4+header_size+value.payload.size());
    put(result,header_size+value.payload.size(),4);put(result,0x45564457,4);put(result,1,2);
    put(result,static_cast<std::uint16_t>(value.op),2);put(result,value.sequence,8);
    put(result,static_cast<std::uint16_t>(value.result),2);put(result,0,2);
    result.insert(result.end(),value.authority.begin(),value.authority.end());
    put(result,value.payload.size(),4);result.insert(result.end(),value.payload.begin(),value.payload.end());return result;
}
struct document_snapshot {
    std::wstring text;std::uint32_t start{},end{};std::uint64_t revision{1};
    friend bool operator==(const document_snapshot&,const document_snapshot&)=default;
};
class document {
public:
    using random_token=std::function<token()>;
    using replace_operation=std::function<bool(const document_snapshot&,const document_snapshot&)>;
    explicit document(random_token random):random_(std::move(random)){}
    const document_snapshot& snapshot() const noexcept{return current_;}
    bool user_state(std::wstring text,std::uint32_t start,std::uint32_t end){
        if(closed_||!valid_document(text,start,end)) {touch();return false;}
        if(current_.text!=text||current_.start!=start||current_.end!=end){
            touch();current_.text=std::move(text);current_.start=start;current_.end=end;
        }
        return !closed_;
    }
    void touch(){
        capture_.reset();undo_.reset();
        if(current_.revision==std::numeric_limits<std::uint64_t>::max())closed_=true;
        else ++current_.revision;
    }
    void close(){touch();current_.text.clear();current_.start=current_.end=0;closed_=true;}
    message execute(const message& request,const replace_operation& replace){
        message reply{request.op,request.sequence,status::stale,{},{}};
        if(closed_)return reply;
        if(request.op==operation::revoke){touch();reply.result=status::revoked;return reply;}
        if(request.op==operation::close){close();reply.result=status::closed;return reply;}
        if(request.op==operation::capture){
            capture_.reset();undo_.reset();
            if(current_.start==current_.end){reply.result=status::no_selection;return reply;}
            const auto selected=current_.text.substr(current_.start,current_.end-current_.start);
            auto payload=encode_text(selected);
            if(!payload||payload->empty()){reply.result=status::limit;return reply;}
            const auto authority=random_();
            if(zero(authority)){reply.result=status::unsupported;return reply;}
            capture_=retained{authority,current_,selected};
            reply.result=status::captured;reply.authority=authority;reply.payload=std::move(*payload);return reply;
        }
        if(request.op!=operation::apply&&request.op!=operation::undo){reply.result=status::unsupported;return reply;}
        auto& retained_state=request.op==operation::apply?capture_:undo_;
        if(!retained_state||zero(request.authority)||request.authority!=retained_state->authority||
            retained_state->snapshot!=current_)return reply;
        auto owned=std::move(*retained_state);
        // Authority is consumed before even attempting a mutation. Unknown outcomes cannot be retried.
        capture_.reset();undo_.reset();
        const auto replacement=request.op==operation::apply?decode_text(request.payload):std::optional(owned.original);
        if(!replacement||(request.op==operation::apply&&replacement->empty())){reply.result=status::invalid;return reply;}
        document_snapshot after=current_;
        after.text.replace(after.start,after.end-after.start,*replacement);
        after.end=after.start+static_cast<std::uint32_t>(replacement->size());
        if(current_.revision==std::numeric_limits<std::uint64_t>::max()||!valid_document(after.text,after.start,after.end)){
            reply.result=status::limit;return reply;
        }
        ++after.revision;
        token undo_authority{};
        if(request.op==operation::apply){
            undo_authority=random_();
            if(zero(undo_authority)){reply.result=status::unsupported;return reply;}
        }
        bool observed=false;
        try {observed=replace(current_,after);}catch(...){observed=false;}
        if(!observed){touch();reply.result=status::unknown;return reply;}
        current_=std::move(after);
        if(request.op==operation::apply){
            undo_=retained{undo_authority,current_,owned.original};
            reply.result=status::applied;reply.authority=undo_authority;
        }else reply.result=status::undone;
        return reply;
    }
private:
    struct retained {token authority;document_snapshot snapshot;std::wstring original;};
    document_snapshot current_;std::optional<retained> capture_,undo_;random_token random_;bool closed_{};
};
}
