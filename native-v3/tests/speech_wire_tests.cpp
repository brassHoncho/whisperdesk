#include "speech_wire.hpp"
#include <fstream>
#include <iostream>
int main(int argc,char** argv) {
    if(argc!=2) return 2;
    try {
        std::ifstream input(argv[1]); auto cases=nlohmann::json::parse(input);
        for(const auto& item:cases) {
            bool valid=true;
            try { (void)whisperdesk::wire::parse(item.at("wire").get<std::string>()); } catch(...) {valid=false;}
            if(valid!=item.at("valid").get<bool>()) {std::cerr<<item.at("name").get<std::string>(); return 1;}
        }
        for(const auto& raw: {std::string("\xff\xfe"),std::string(1048577,' ')}) {
            bool rejected=false; try {(void)whisperdesk::wire::parse(raw);}catch(...){rejected=true;}
            if(!rejected) return 1;
        }
        std::cout<<"PASS shared wire fixtures and byte bounds\n"; return 0;
    }catch(...){return 1;}
}
