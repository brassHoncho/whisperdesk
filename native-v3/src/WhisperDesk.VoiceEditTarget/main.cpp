#include "target_contract.hpp"
#include <bcrypt.h>
#include <memory>
using namespace whisperdesk::voice_edit_target;
namespace {
class handle {
public:
    explicit handle(HANDLE value=nullptr):value_(value){}
    ~handle(){if(valid())CloseHandle(value_);}
    handle(const handle&)=delete;handle& operator=(const handle&)=delete;
    bool valid() const{return value_&&value_!=INVALID_HANDLE_VALUE;}
    HANDLE get() const{return value_;}
private:HANDLE value_;
};
token random_token(){token value{};if(BCryptGenRandom(nullptr,value.data(),static_cast<ULONG>(value.size()),BCRYPT_USE_SYSTEM_PREFERRED_RNG)<0)value={};return value;}
struct target {
    document state{random_token};HWND top{},edit{};WNDPROC old_edit{};bool own_mutation{},closing{},headless{},drop_apply_response{};
    bool read(std::wstring& text,std::uint32_t& start,std::uint32_t& end){
        if(!edit||!IsWindow(edit))return false;
        const int count=GetWindowTextLengthW(edit);
        if(count<0||count>static_cast<int>(document_limit))return false;
        std::vector<wchar_t> buffer(static_cast<std::size_t>(count)+1);
        if(GetWindowTextW(edit,buffer.data(),count+1)!=count)return false;
        DWORD first{},last{};SendMessageW(edit,EM_GETSEL,reinterpret_cast<WPARAM>(&first),reinterpret_cast<LPARAM>(&last));
        text.assign(buffer.data(),static_cast<std::size_t>(count));start=first;end=last;
        return valid_document(text,start,end);
    }
    bool synchronize(){
        if(headless)return true;
        std::wstring text;std::uint32_t start{},end{};
        if(!read(text,start,end)){state.touch();return false;}
        return state.user_state(std::move(text),start,end);
    }
    bool replace(const document_snapshot& before,const document_snapshot& after){
        if(headless)return true; // Same transaction engine; no Windows controls exist in this mode.
        std::wstring text;std::uint32_t start{},end{};
        if(closing||!read(text,start,end)||text!=before.text||start!=before.start||end!=before.end)return false;
        const auto replacement=after.text.substr(after.start,after.end-after.start);
        own_mutation=true;
        // The target owns this control and executes the entire compare/replace/observe on its UI thread.
        SendMessageW(edit,EM_REPLACESEL,TRUE,reinterpret_cast<LPARAM>(replacement.c_str()));
        SendMessageW(edit,EM_SETSEL,after.start,after.end);
        const bool observed=read(text,start,end)&&text==after.text&&start==after.start&&end==after.end;
        own_mutation=false;
        return observed;
    }
};
LRESULT CALLBACK edit_proc(HWND window,UINT message,WPARAM wparam,LPARAM lparam){
    auto* owner=reinterpret_cast<target*>(GetWindowLongPtrW(window,GWLP_USERDATA));
    if(!owner)return DefWindowProcW(window,message,wparam,lparam);
    if(!owner->own_mutation){
        // Revoke even an input sequence that later returns to the same text/selection (ABA).
        switch(message){
        case WM_KEYDOWN:case WM_SYSKEYDOWN:case WM_CHAR:case WM_LBUTTONDOWN:case WM_LBUTTONDBLCLK:
        case WM_RBUTTONDOWN:case WM_CONTEXTMENU:case WM_CUT:case WM_CLEAR:case WM_PASTE:case WM_UNDO:
        case WM_SETTEXT:case EM_SETSEL:case EM_REPLACESEL:case EM_UNDO:
            owner->state.touch();break;
        case WM_MOUSEMOVE:if((wparam&MK_LBUTTON)!=0)owner->state.touch();break;
        default:break;
        }
    }
    return CallWindowProcW(owner->old_edit,window,message,wparam,lparam);
}
LRESULT CALLBACK window_proc(HWND window,UINT message,WPARAM wparam,LPARAM lparam){
    auto* owner=reinterpret_cast<target*>(GetWindowLongPtrW(window,GWLP_USERDATA));
    if(message==WM_NCCREATE){owner=static_cast<target*>(reinterpret_cast<CREATESTRUCTW*>(lparam)->lpCreateParams);SetWindowLongPtrW(window,GWLP_USERDATA,reinterpret_cast<LONG_PTR>(owner));}
    if(owner&&message==WM_COMMAND&&HIWORD(wparam)==EN_CHANGE&&reinterpret_cast<HWND>(lparam)==owner->edit&&!owner->own_mutation)owner->state.touch();
    if(message==WM_DESTROY){if(owner){owner->closing=true;owner->state.close();}PostQuitMessage(0);return 0;}
    return DefWindowProcW(window,message,wparam,lparam);
}
bool create_ui(target& owner){
    const auto instance=GetModuleHandleW(nullptr);
    WNDCLASSW definition{};definition.hInstance=instance;definition.lpfnWndProc=window_proc;
    definition.hCursor=LoadCursorW(nullptr,IDC_IBEAM);definition.hbrBackground=reinterpret_cast<HBRUSH>(COLOR_WINDOW+1);
    definition.lpszClassName=L"WhisperDeskVoiceEditPreviewTarget";
    if(!RegisterClassW(&definition))return false;
    owner.top=CreateWindowExW(0,definition.lpszClassName,L"WhisperDesk - selected-text Voice Edit preview",
        WS_OVERLAPPED|WS_CAPTION|WS_SYSMENU|WS_MINIMIZEBOX,CW_USEDEFAULT,CW_USEDEFAULT,740,400,nullptr,nullptr,instance,&owner);
    if(!owner.top)return false;
    const auto label=CreateWindowExW(0,L"STATIC",L"Enter disposable text and select the words to edit.\nReturn to WhisperDesk to capture the selection, preview, Apply, or Undo.\nOnly this owned editor is supported; closing it revokes pending edits.",
        WS_CHILD|WS_VISIBLE,18,16,680,68,owner.top,nullptr,instance,nullptr);
    owner.edit=CreateWindowExW(WS_EX_CLIENTEDGE,L"Edit",L"",WS_CHILD|WS_VISIBLE|WS_TABSTOP|WS_VSCROLL|
        ES_MULTILINE|ES_AUTOVSCROLL|ES_WANTRETURN|ES_NOHIDESEL,18,90,680,245,owner.top,reinterpret_cast<HMENU>(1001),instance,nullptr);
    if(!label||!owner.edit)return false;
    const auto font=reinterpret_cast<WPARAM>(GetStockObject(DEFAULT_GUI_FONT));
    SendMessageW(label,WM_SETFONT,font,TRUE);SendMessageW(owner.edit,WM_SETFONT,font,TRUE);
    SendMessageW(owner.edit,EM_SETLIMITTEXT,document_limit,0);
    SetWindowLongPtrW(owner.edit,GWLP_USERDATA,reinterpret_cast<LONG_PTR>(&owner));
    owner.old_edit=reinterpret_cast<WNDPROC>(SetWindowLongPtrW(owner.edit,GWLP_WNDPROC,reinterpret_cast<LONG_PTR>(edit_proc)));
    if(!owner.old_edit)return false;
    ShowWindow(owner.top,SW_SHOWNOACTIVATE);UpdateWindow(owner.top);return true;
}
bool transfer(HANDLE pipe,HANDLE parent,std::span<std::uint8_t> data,bool writing,target& owner,DWORD timeout){
    std::size_t completed=0;
    ULONGLONG began=GetTickCount64();
    while(completed<data.size()){
        if(timeout!=INFINITE&&GetTickCount64()-began>=timeout)return false;
        handle event(CreateEventW(nullptr,TRUE,FALSE,nullptr));if(!event.valid())return false;
        OVERLAPPED operation{};operation.hEvent=event.get();DWORD moved{};
        const auto remaining=static_cast<DWORD>(data.size()-completed);
        const BOOL immediate=writing?WriteFile(pipe,data.data()+completed,remaining,&moved,&operation):
            ReadFile(pipe,data.data()+completed,remaining,&moved,&operation);
        if(!immediate){
            if(GetLastError()!=ERROR_IO_PENDING)return false;
            const std::array<HANDLE,2> handles{parent,event.get()};
            bool settled=false;
            while(!owner.closing){
                const auto elapsed=GetTickCount64()-began;
                if(timeout!=INFINITE&&elapsed>=timeout)break;
                const DWORD left=timeout==INFINITE?INFINITE:timeout-static_cast<DWORD>(elapsed);
                const DWORD wait=owner.headless?WaitForMultipleObjects(2,handles.data(),FALSE,left):
                    MsgWaitForMultipleObjects(2,handles.data(),FALSE,left,QS_ALLINPUT);
                if(wait==WAIT_OBJECT_0+1){settled=true;break;}
                if(wait!=WAIT_OBJECT_0+2||owner.headless)break;
                MSG message{};
                while(PeekMessageW(&message,nullptr,0,0,PM_REMOVE)){
                    if(message.message==WM_QUIT){owner.closing=true;break;}
                    TranslateMessage(&message);DispatchMessageW(&message);
                }
            }
            if(!settled){CancelIoEx(pipe,&operation);(void)GetOverlappedResult(pipe,&operation,&moved,TRUE);return false;}
            if(!GetOverlappedResult(pipe,&operation,&moved,FALSE))return false;
        }
        if(moved==0||WaitForSingleObject(parent,0)!=WAIT_TIMEOUT||owner.closing)return false;
        completed+=moved;
        if(completed<data.size()&&timeout==INFINITE){timeout=5000;began=GetTickCount64();}
    }
    return true;
}
bool pipe_name(std::wstring_view value){
    constexpr std::wstring_view prefix=L"whisperdesk-edit-";
    if(!value.starts_with(prefix)||value.size()!=prefix.size()+32)return false;
    for(auto ch:value.substr(prefix.size()))if(!((ch>=L'0'&&ch<=L'9')||(ch>=L'a'&&ch<=L'f')))return false;
    return true;
}
std::optional<DWORD> parent_id(std::wstring_view text){
    if(text.empty()||text.size()>10)return std::nullopt;
    std::uint64_t value{};for(auto ch:text){if(ch<L'0'||ch>L'9')return std::nullopt;value=value*10+static_cast<unsigned>(ch-L'0');}
    if(value==0||value>MAXDWORD||value==GetCurrentProcessId())return std::nullopt;return static_cast<DWORD>(value);
}
}
int wmain(int argc,wchar_t** argv){
    if((argc!=3&&argc!=4)||!pipe_name(argv[1])||(argc==4&&std::wstring_view(argv[3])!=L"--headless-contract"&&
        std::wstring_view(argv[3])!=L"--headless-contract-drop-apply-response"))return 2;
    const auto parent_pid=parent_id(argv[2]);if(!parent_pid)return 2;
    handle pipe(CreateFileW((L"\\\\.\\pipe\\"+std::wstring(argv[1])).c_str(),GENERIC_READ|GENERIC_WRITE,0,nullptr,OPEN_EXISTING,
        FILE_FLAG_OVERLAPPED|SECURITY_SQOS_PRESENT|SECURITY_IDENTIFICATION,nullptr));
    if(!pipe.valid())return 3;
    DWORD server{};if(!GetNamedPipeServerProcessId(pipe.get(),&server)||server!=*parent_pid)return 4;
    handle parent(OpenProcess(SYNCHRONIZE,FALSE,*parent_pid));
    if(!parent.valid()||WaitForSingleObject(parent.get(),0)!=WAIT_TIMEOUT)return 4;
    target owner;owner.headless=argc==4;
    owner.drop_apply_response=argc==4&&std::wstring_view(argv[3])==L"--headless-contract-drop-apply-response";
    if(owner.headless){const std::wstring fixture=L"The meeting are at noon.";if(!owner.state.user_state(fixture,0,static_cast<std::uint32_t>(fixture.size())))return 5;}
    else if(!create_ui(owner)){if(owner.top)DestroyWindow(owner.top);return 5;}
    int exit_code=0;bool explicit_close=false;
    try {
        FILETIME created{},exited{},kernel{},user{};
        if(!GetProcessTimes(GetCurrentProcess(),&created,&exited,&kernel,&user))throw 6;
        message hello{operation::hello,0,status::ready,random_token(),{}};
        if(zero(hello.authority))throw 6;
        put(hello.payload,GetCurrentProcessId(),4);put(hello.payload,(static_cast<std::uint64_t>(created.dwHighDateTime)<<32)|created.dwLowDateTime,8);
        hello.payload.push_back(owner.headless?1:0);auto greeting=encode_reply(hello);
        if(!transfer(pipe.get(),parent.get(),greeting,true,owner,5000))throw 7;
        std::uint64_t last=0;
        while(!owner.closing){
            bytes prefix(4);if(!transfer(pipe.get(),parent.get(),prefix,false,owner,INFINITE))break;
            const auto size=number(prefix,0,4);if(size<header_size||size>header_size+text_limit)throw 8;
            bytes body(static_cast<std::size_t>(size));if(!transfer(pipe.get(),parent.get(),body,false,owner,5000))break;
            const auto request=decode_request(body);
            if(!request||last==std::numeric_limits<std::uint64_t>::max()||request->sequence!=++last)throw 8;
            message reply{request->op,request->sequence,status::unsupported,{},{}};
            if(request->op==operation::test_document&&owner.headless){
                const auto text=decode_text(request->payload);owner.state.touch();
                reply.result=text&&owner.state.user_state(*text,0,static_cast<std::uint32_t>(text->size()))?status::revoked:status::invalid;
            }else if(request->op==operation::test_selection&&owner.headless){
                owner.state.touch();reply.result=owner.state.user_state(owner.state.snapshot().text,
                    static_cast<std::uint32_t>(number(request->payload,0,4)),static_cast<std::uint32_t>(number(request->payload,4,4)))?status::revoked:status::invalid;
            }else if(request->op!=operation::test_document&&request->op!=operation::test_selection){
                if(request->op!=operation::close&&request->op!=operation::revoke&&!owner.synchronize())reply.result=status::stale;
                else reply=owner.state.execute(*request,[&](const auto& before,const auto& after){return owner.replace(before,after);});
            }
            if(owner.drop_apply_response&&reply.result==status::applied)break;
            auto response=encode_reply(reply);
            if(!transfer(pipe.get(),parent.get(),response,true,owner,5000))break;
            if(request->op==operation::close){explicit_close=true;break;}
        }
    }catch(...){exit_code=8;}
    owner.state.close();
    // A lost reply may follow a committed edit. Preserve the visible document for
    // inspection/copy until its user closes it or its owning parent exits.
    if(!owner.headless&&!explicit_close&&!owner.closing&&WaitForSingleObject(parent.get(),0)==WAIT_TIMEOUT){
        SetWindowTextW(owner.top,L"WhisperDesk - connection lost; inspect or copy your text before closing");
        const HANDLE parent_wait=parent.get();
        while(!owner.closing&&MsgWaitForMultipleObjects(1,&parent_wait,FALSE,INFINITE,QS_ALLINPUT)==WAIT_OBJECT_0+1){
            MSG message{};while(PeekMessageW(&message,nullptr,0,0,PM_REMOVE)){
                if(message.message==WM_QUIT){owner.closing=true;break;}
                TranslateMessage(&message);DispatchMessageW(&message);
            }
        }
    }
    if(owner.top&&IsWindow(owner.top))DestroyWindow(owner.top);return exit_code;
}
