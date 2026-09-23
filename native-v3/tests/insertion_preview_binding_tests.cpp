#include "preview_binding.hpp"
#include <array>
#include <iostream>
#include <stdexcept>
#include <vector>
using namespace whisperdesk::insertion;
namespace {
int checks=0;
void require(bool value){++checks;if(!value)throw std::runtime_error("preview binding check failed");}
std::optional<insertion_host_launch> parse(std::vector<std::wstring> args,bool preview){
    std::vector<wchar_t*> raw;for(auto& value:args)raw.push_back(value.data());
    return parse_insertion_host_launch(static_cast<int>(raw.size()),raw.data(),preview);
}
}
int main(){
    try{
        const std::vector<std::wstring> good={L"host",L"whisperdesk-insertion-abc",L"101",L"--preview-target",L"202",L"133000000000000001",L"303",L"404"};
        require(parse(good,true).has_value());require(!parse(good,false));
        require(parse({L"host",L"pipe",L"101"},false).has_value());
        require(!parse({L"host",L"pipe",L"101"},true));
        for(const auto* bad:{L"0",L"-1",L"+1",L" 1",L"1 ",L"1x",L"1.0",L"18446744073709551616",L""}){
            require(!positive_decimal(bad));
            for(const std::size_t index:{2U,4U,5U,6U,7U}){auto args=good;args[index]=bad;require(!parse(args,true));}
        }
        for(const std::size_t index:{2U,4U}){auto args=good;args[index]=L"4294967296";require(!parse(args,true));}
        {auto args=good;args[4]=args[2];require(!parse(args,true));}
        {auto args=good;args[7]=args[6];require(!parse(args,true));}
        {auto args=good;args[3]=L"--anything";require(!parse(args,true));}
        {auto args=good;args.push_back(L"extra");require(!parse(args,true));}
        require(!local_pipe_component(L"../pipe"));require(!local_pipe_component(L"\\\\server\\pipe"));
        require(!local_pipe_component(std::wstring(129,L'a')));
        require(positive_decimal(L"18446744073709551615")==std::numeric_limits<std::uint64_t>::max());
        const preview_target_binding binding{202,133000000000000001ULL,303,404};
        const preview_target_facts good_facts{202,202,505,505,133000000000000001ULL,303,404,303,303,
            preview_target_class,L"Edit",1001,true,true,true,true,true};
        require(matches_preview_target(binding,good_facts));
        for(int index=0;index<19;++index){auto facts=good_facts;
            switch(index){
                case 0: facts.process_id++;break;case 1:facts.edit_process_id++;break;
                case 2:facts.creation_time++;break;case 3:facts.top_window++;break;
                case 4:facts.edit_window++;break;case 5:facts.edit_parent++;break;
                case 6:facts.root_window++;break;case 7:facts.top_thread=0;break;
                case 8:facts.edit_thread++;break;case 9:facts.top_class=L"Other";break;
                case 10:facts.edit_class=L"RichEdit";break;case 11:facts.control_id++;break;
                case 12:facts.process_alive=false;break;case 13:facts.top_is_root=false;break;
                case 14:facts.edit_is_child=false;break;case 15:facts.unicode=false;break;
                case 16:facts.enabled=false;break;case 17:facts.top_class=L"WhisperDeskInsertionPreviewTarget-extra";break;
                case 18:facts.edit_class=L"edit";break;
            }
            require(!matches_preview_target(binding,facts));
        }
        require(!matches_preview_target({},good_facts));
        std::cout<<"PASS "<<checks<<" pure preview argument/binding checks; no windows or input created.\n";return 0;
    }catch(const std::exception&){std::cerr<<"FAIL preview binding check "<<checks<<"\n";return 1;}
}
