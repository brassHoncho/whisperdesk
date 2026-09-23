#include "preview_binding.hpp"
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <array>
#include <vector>
#include <span>

using namespace whisperdesk::insertion;
namespace {
class owned_handle {
public:
    explicit owned_handle(HANDLE value=nullptr):value_(value){}
    ~owned_handle(){if(value_!=nullptr&&value_!=INVALID_HANDLE_VALUE)CloseHandle(value_);}
    owned_handle(const owned_handle&)=delete;
    owned_handle& operator=(const owned_handle&)=delete;
    HANDLE get() const noexcept{return value_;}
    bool valid() const noexcept{return value_!=nullptr&&value_!=INVALID_HANDLE_VALUE;}
private: HANDLE value_;
};
LRESULT CALLBACK target_window(HWND window,UINT message,WPARAM wparam,LPARAM lparam){
    if(message==WM_DESTROY){PostQuitMessage(0);return 0;}
    return DefWindowProcW(window,message,wparam,lparam);
}
bool write_handshake(HANDLE pipe,HANDLE parent,std::span<const std::uint8_t> bytes){
    owned_handle event(CreateEventW(nullptr,TRUE,FALSE,nullptr));if(!event.valid())return false;
    OVERLAPPED operation{};operation.hEvent=event.get();DWORD written=0;
    if(WriteFile(pipe,bytes.data(),static_cast<DWORD>(bytes.size()),&written,&operation))return written==bytes.size();
    if(GetLastError()!=ERROR_IO_PENDING)return false;
    const std::array<HANDLE,2> waits={parent,event.get()};
    const DWORD result=WaitForMultipleObjects(static_cast<DWORD>(waits.size()),waits.data(),FALSE,5000);
    if(result!=WAIT_OBJECT_0+1){
        CancelIoEx(pipe,&operation);
        // The stack-owned OVERLAPPED and payload stay alive through cancellation.
        (void)GetOverlappedResult(pipe,&operation,&written,TRUE);return false;
    }
    return GetOverlappedResult(pipe,&operation,&written,FALSE)&&written==bytes.size()&&WaitForSingleObject(parent,0)==WAIT_TIMEOUT;
}
}

int wmain(int argc,wchar_t** argv){
    static_assert(sizeof(std::uintptr_t)==8);
    if(argc!=3||!local_pipe_component(argv[1]))return 2;
    const auto parent_value=positive_decimal(argv[2]);
    if(!parent_value||*parent_value>std::numeric_limits<DWORD>::max()||*parent_value==GetCurrentProcessId())return 2;
    const DWORD parent_pid=static_cast<DWORD>(*parent_value);
    const std::wstring pipe_path=L"\\\\.\\pipe\\"+std::wstring(argv[1]);
    owned_handle pipe(CreateFileW(pipe_path.c_str(),GENERIC_WRITE,0,nullptr,OPEN_EXISTING,
        FILE_FLAG_OVERLAPPED|SECURITY_SQOS_PRESENT|SECURITY_IDENTIFICATION,nullptr));
    if(!pipe.valid())return 3;
    DWORD server=0;if(!GetNamedPipeServerProcessId(pipe.get(),&server)||server!=parent_pid)return 4;
    owned_handle parent(OpenProcess(SYNCHRONIZE|PROCESS_QUERY_LIMITED_INFORMATION,FALSE,parent_pid));
    if(!parent.valid()||WaitForSingleObject(parent.get(),0)!=WAIT_TIMEOUT||
        !GetNamedPipeServerProcessId(pipe.get(),&server)||server!=parent_pid)return 4;
    FILETIME created{},exited{},kernel{},user{};
    if(!GetProcessTimes(GetCurrentProcess(),&created,&exited,&kernel,&user))return 5;
    const std::uint64_t creation=(static_cast<std::uint64_t>(created.dwHighDateTime)<<32)|created.dwLowDateTime;
    const HINSTANCE instance=GetModuleHandleW(nullptr);
    WNDCLASSW registration{};registration.lpfnWndProc=target_window;registration.hInstance=instance;
    registration.hCursor=LoadCursorW(nullptr,IDC_IBEAM);registration.hbrBackground=reinterpret_cast<HBRUSH>(COLOR_WINDOW+1);
    registration.lpszClassName=preview_target_class;
    if(!RegisterClassW(&registration))return 6;
    const HWND top=CreateWindowExW(0,preview_target_class,L"WhisperDesk — controlled insertion engineering preview",
        WS_OVERLAPPED|WS_CAPTION|WS_SYSMENU|WS_MINIMIZEBOX,CW_USEDEFAULT,CW_USEDEFAULT,720,220,
        nullptr,nullptr,instance,nullptr);
    if(top==nullptr)return 6;
    const HWND label=CreateWindowExW(0,L"STATIC",L"Click the empty field, then use the dictation shortcut.\nOnly this test field is supported. Close this window to revoke the target.",
        WS_CHILD|WS_VISIBLE,20,18,660,55,top,nullptr,instance,nullptr);
    const HWND edit=CreateWindowExW(WS_EX_CLIENTEDGE,L"Edit",L"",WS_CHILD|WS_VISIBLE|WS_TABSTOP|ES_AUTOHSCROLL,
        20,86,660,38,top,reinterpret_cast<HMENU>(static_cast<std::intptr_t>(preview_edit_control_id)),instance,nullptr);
    if(label==nullptr||edit==nullptr){DestroyWindow(top);return 6;}
    const auto font=reinterpret_cast<WPARAM>(GetStockObject(DEFAULT_GUI_FONT));
    SendMessageW(label,WM_SETFONT,font,TRUE);SendMessageW(edit,WM_SETFONT,font,TRUE);
    SendMessageW(edit,EM_SETLIMITTEXT,32767,0);
    const std::string json="{\"pid\":"+std::to_string(GetCurrentProcessId())+",\"created\":"+std::to_string(creation)+
        ",\"top\":"+std::to_string(reinterpret_cast<std::uintptr_t>(top))+",\"edit\":"+std::to_string(reinterpret_cast<std::uintptr_t>(edit))+"}";
    if(json.empty()||json.size()>1024){DestroyWindow(top);return 7;}
    const auto length=static_cast<std::uint32_t>(json.size());std::vector<std::uint8_t> frame;
    for(unsigned shift=0;shift<32;shift+=8)frame.push_back(static_cast<std::uint8_t>(length>>shift));
    frame.insert(frame.end(),json.begin(),json.end());
    if(!write_handshake(pipe.get(),parent.get(),frame)){DestroyWindow(top);return 7;}
    if(WaitForSingleObject(parent.get(),0)!=WAIT_TIMEOUT){DestroyWindow(top);return 0;}
    // The App action is the opt-in; showing this target never requests foreground.
    ShowWindow(top,SW_SHOWNOACTIVATE);UpdateWindow(top);
    const HANDLE parent_wait=parent.get();
    for(;;){
        const DWORD result=MsgWaitForMultipleObjects(1,&parent_wait,FALSE,INFINITE,QS_ALLINPUT);
        if(result==WAIT_OBJECT_0){DestroyWindow(top);return 0;}
        if(result!=WAIT_OBJECT_0+1){DestroyWindow(top);return 8;}
        MSG message{};
        while(PeekMessageW(&message,nullptr,0,0,PM_REMOVE)){
            if(WaitForSingleObject(parent.get(),0)!=WAIT_TIMEOUT){DestroyWindow(top);return 0;}
            if(message.message==WM_QUIT)return 0;
            TranslateMessage(&message);DispatchMessageW(&message);
        }
    }
}
