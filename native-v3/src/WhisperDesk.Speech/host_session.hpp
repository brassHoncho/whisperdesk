#pragma once
#include "speech.hpp"
#include "speech_wire.hpp"
#include <functional>

namespace whisperdesk::host {
// Construct, call and destroy on the native host's single processing thread.
class Session {
    speech::Api api_;
    std::string archive_;
    std::function<void(const wire::Json&)> output_;
    std::unique_ptr<speech::Engine> engine_;
    wire::Json configuration_;
    std::set<std::string> used_sessions_;
    std::string active_;
    int64_t request_=0;
    uint64_t sequence_=0,samples_=0;
    bool greeted_=false,closed_=false;
    void reply(const wire::Json& request,const char* type,wire::Json payload){
        wire::Json message={{"version",1},{"requestId",request.at("requestId")},{"sessionId",request.at("sessionId")},{"type",type},{"payload",std::move(payload)}};
        output_(wire::parse(message.dump()));
    }
    void results(const wire::Json& request,const std::vector<speech::Result>& values){
        for(const auto& result:values){wire::require(result.session==active_);reply(request,result.final?"final":"partial",{{"text",result.text}});}
    }
public:
    Session(speech::Api api,std::string archive,std::function<void(const wire::Json&)> output):api_(std::move(api)),archive_(std::move(archive)),output_(std::move(output)){}
    bool closed()const{return closed_;}
    void accept(const wire::Json& request){
        wire::require(!closed_&&request_!=INT64_MAX&&request.at("requestId")==request_+1);++request_;
        auto type=request.at("type").get<std::string>();const auto& payload=request.at("payload");
        if(!greeted_){wire::require(type=="hello");greeted_=true;reply(request,"helloAck",{{"runtimeArchive",archive_},{"actualBackend",nullptr}});return;}
        if(type=="load"){
            wire::require(active_.empty());bool reused=engine_&&configuration_==payload;
            if(!reused){
                engine_.reset();configuration_=nullptr;
                auto path=payload.at("modelPath").get<std::string>();
                auto model=std::filesystem::path(std::u8string(path.begin(),path.end()));
                engine_=std::make_unique<speech::Engine>(api_,speech::ModelSpec{model,payload.at("sha256").get<std::string>(),payload.at("bytes").get<uint64_t>(),payload.at("device").get<int>()});
                configuration_=payload;
            }
            reply(request,"loaded",{{"reused",reused},{"device",engine_->requested_device()},{"actualBackend",nullptr}});return;
        }
        if(type=="shutdown"){wire::require(active_.empty());engine_.reset();closed_=true;reply(request,"bye",wire::Json::object());return;}
        auto session=request.at("sessionId").get<std::string>();
        if(type=="start"){
            wire::require(engine_&&active_.empty()&&used_sessions_.size()<1024&&used_sessions_.insert(session).second);
            engine_->start(session);active_=session;sequence_=samples_=0;reply(request,"started",wire::Json::object());return;
        }
        wire::require(engine_&&!active_.empty()&&active_==session);
        if(type=="audio"){
            auto pcm=wire::pcm(payload.at("pcm").get<std::string>());
            wire::require(payload.at("sequence")==sequence_&&payload.at("sampleOffset")==samples_&&samples_+pcm.size()/2<=28800000);
            engine_->push({session,sequence_,samples_,pcm,{}});results(request,engine_->pull(session));samples_+=pcm.size()/2;
            reply(request,"ack",{{"sequence",sequence_++},{"sampleOffset",samples_}});return;
        }
        if(type=="end"){
            wire::require(samples_>0&&payload.at("totalSamples")==samples_);results(request,engine_->finish(session));
            reply(request,"finished",{{"totalSamples",samples_}});active_.clear();return;
        }
        if(type=="cancel"){engine_->cancel(session);active_.clear();reply(request,"cancelled",wire::Json::object());return;}
        throw wire::Invalid();
    }
};
inline const char* category(const speech::Error& error){
    std::string message=error.what();
    if(message=="model unavailable")return "model_missing";
    if(message=="model hash mismatch"||message=="model size mismatch")return "model_hash_mismatch";
    return "provider_failed";
}
}
