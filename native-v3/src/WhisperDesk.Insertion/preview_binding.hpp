#pragma once
#include <cstdint>
#include <limits>
#include <optional>
#include <string>
#include <string_view>

namespace whisperdesk::insertion {
inline constexpr wchar_t preview_target_class[] = L"WhisperDeskInsertionPreviewTarget";
inline constexpr int preview_edit_control_id = 1001;

struct preview_target_binding {
    std::uint32_t process_id{};
    std::uint64_t creation_time{};
    std::uintptr_t top_window{};
    std::uintptr_t edit_window{};
    bool valid() const noexcept {
        return sizeof(std::uintptr_t)==8 && process_id!=0 && creation_time!=0 &&
            top_window!=0 && edit_window!=0 && top_window!=edit_window;
    }
};

inline std::optional<std::uint64_t> positive_decimal(std::wstring_view text) noexcept {
    if(text.empty() || text.size()>20)return std::nullopt;
    std::uint64_t result=0;
    for(const auto ch:text){
        if(ch<L'0'||ch>L'9')return std::nullopt;
        const auto digit=static_cast<std::uint64_t>(ch-L'0');
        if(result>((std::numeric_limits<std::uint64_t>::max)()-digit)/10)return std::nullopt;
        result=result*10+digit;
    }
    return result==0?std::nullopt:std::optional(result);
}
inline bool local_pipe_component(std::wstring_view value) noexcept {
    if(value.empty()||value.size()>128)return false;
    for(const auto ch:value)
        if(!((ch>=L'a'&&ch<=L'z')||(ch>=L'A'&&ch<=L'Z')||(ch>=L'0'&&ch<=L'9')||ch==L'-'||ch==L'_'||ch==L'.'))return false;
    return true;
}
struct insertion_host_launch {
    std::wstring pipe_name;
    std::uint32_t parent{};
    std::optional<preview_target_binding> preview;
};
inline std::optional<insertion_host_launch> parse_insertion_host_launch(int argc,wchar_t** argv,bool preview_build) {
    if(argc!=(preview_build?8:3)||!local_pipe_component(argv[1]))return std::nullopt;
    const auto parent=positive_decimal(argv[2]);
    if(!parent||*parent>(std::numeric_limits<std::uint32_t>::max)())return std::nullopt;
    insertion_host_launch result{argv[1],static_cast<std::uint32_t>(*parent),std::nullopt};
    if(!preview_build)return result;
    if(std::wstring_view(argv[3])!=L"--preview-target")return std::nullopt;
    const auto pid=positive_decimal(argv[4]),created=positive_decimal(argv[5]),top=positive_decimal(argv[6]),edit=positive_decimal(argv[7]);
    if(!pid||*pid>(std::numeric_limits<std::uint32_t>::max)()||!created||!top||!edit||*pid==*parent)return std::nullopt;
    preview_target_binding binding{static_cast<std::uint32_t>(*pid),*created,static_cast<std::uintptr_t>(*top),static_cast<std::uintptr_t>(*edit)};
    if(!binding.valid())return std::nullopt;
    result.preview=binding;return result;
}

// Pure comparison used after Windows facts have been collected from retained handles.
struct preview_target_facts {
    std::uint32_t process_id{}, edit_process_id{}, top_thread{}, edit_thread{};
    std::uint64_t creation_time{};
    std::uintptr_t top_window{}, edit_window{}, edit_parent{}, root_window{};
    std::wstring_view top_class, edit_class;
    int control_id{};
    bool process_alive{}, top_is_root{}, edit_is_child{}, unicode{}, enabled{};
};
inline bool matches_preview_target(const preview_target_binding& binding,const preview_target_facts& facts) noexcept {
    return binding.valid()&&facts.process_alive&&facts.process_id==binding.process_id&&facts.edit_process_id==binding.process_id&&
        facts.creation_time==binding.creation_time&&facts.top_window==binding.top_window&&facts.edit_window==binding.edit_window&&
        facts.edit_parent==binding.top_window&&facts.root_window==binding.top_window&&facts.top_is_root&&facts.edit_is_child&&
        facts.top_thread!=0&&facts.top_thread==facts.edit_thread&&facts.top_class==preview_target_class&&facts.edit_class==L"Edit"&&
        facts.control_id==preview_edit_control_id&&facts.unicode&&facts.enabled;
}
}
