#include "speech.hpp"
#define NOMINMAX
#include <Windows.h>
#include <cstring>

namespace whisperdesk::speech {
namespace {
struct Library {
    DLL_DIRECTORY_COOKIE directory=nullptr;
    HMODULE handle=nullptr;
    ~Library(){if(handle) FreeLibrary(handle); if(directory) RemoveDllDirectory(directory);}
};
template<class T> T symbol(HMODULE module,const char* name) {
    auto raw=GetProcAddress(module,name);
    if(!raw) throw Error("unsupported speech ABI");
    T typed{}; static_assert(sizeof(typed)==sizeof(raw)); std::memcpy(&typed,&raw,sizeof(raw)); return typed;
}
}
Api Api::load(const std::filesystem::path& runtime_directory) {
    std::error_code ec;
    if(!runtime_directory.is_absolute() || !std::filesystem::is_directory(runtime_directory,ec) || ec) throw Error("invalid speech runtime directory");
    // Upstream uses narrow model paths. A UTF-8 process manifest makes those
    // paths usable on Windows; the following host executable must embed it too.
    if(GetACP()!=CP_UTF8) throw Error("UTF-8 process manifest required");
    for(auto name : {L"nemo_speech_asr_c.dll",L"nemo_speech_asr.dll",L"ggml.dll",L"ggml-base.dll",L"ggml-cpu.dll",L"ggml-cuda.dll",L"ggml-vulkan.dll"})
        if(GetModuleHandleW(name)) throw Error("speech runtime already loaded");
    if(!SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32|LOAD_LIBRARY_SEARCH_USER_DIRS)) throw Error("speech DLL policy failed");
    auto library=std::make_shared<Library>();
    library->directory=AddDllDirectory(runtime_directory.c_str());
    if(!library->directory) throw Error("speech DLL policy failed");
    library->handle=LoadLibraryExW((runtime_directory/L"nemo_speech_asr_c.dll").c_str(),nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_SYSTEM32|LOAD_LIBRARY_SEARCH_USER_DIRS);
    if(!library->handle) throw Error("speech runtime unavailable");
    // 0.1.0 teardown reproduces an access violation in FreeLibrary after all
    // streams and recognizers are destroyed. The dedicated speech process owns
    // the binary runtime until exit; never swap backend DLLs in this process.
    HMODULE pinned=nullptr;
    if(!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN|GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
        reinterpret_cast<LPCWSTR>(library->handle),&pinned)) throw Error("speech runtime lifetime failed");
    Api api; api.module=library;
#define BIND(member,name) api.member=symbol<decltype(api.member)>(library->handle,"nemo_speech_asr_" name)
    BIND(create,"create"); BIND(destroy,"destroy"); BIND(defaults,"recognition_options_default");
    BIND(start,"streaming_recognize"); BIND(push,"stream_push_f32"); BIND(next,"stream_next");
    BIND(finish,"stream_finish"); BIND(close,"stream_close"); BIND(is_final,"result_is_final");
    BIND(transcript,"result_transcript"); BIND(free_result,"result_destroy");
#undef BIND
    return api;
}
}
