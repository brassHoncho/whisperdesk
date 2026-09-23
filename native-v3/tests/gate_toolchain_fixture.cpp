#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <Windows.h>

#include <string>
#include <string_view>
#include <vector>

namespace {

constexpr DWORD maximum_path_units = 1024;

bool module_path(std::wstring& path) {
    std::vector<wchar_t> buffer(maximum_path_units, L'\0');
    SetLastError(ERROR_SUCCESS);
    const DWORD count = GetModuleFileNameW(nullptr, buffer.data(), static_cast<DWORD>(buffer.size()));
    if (count == 0 || count >= static_cast<DWORD>(buffer.size())) return false;
    path.assign(buffer.data(), count);
    return true;
}

bool sibling_path(std::wstring_view filename, std::wstring& path) {
    std::wstring current;
    if (!module_path(current)) return false;
    const auto separator = current.find_last_of(L"\\/");
    if (separator == std::wstring::npos) return false;
    path.assign(current.data(), separator + 1);
    path.append(filename);
    return path.size() < maximum_path_units;
}

bool launch_process(const std::wstring& executable, std::wstring_view mode) {
    std::wstring command_line = L"\"";
    command_line.append(executable);
    command_line.append(L"\" ");
    command_line.append(mode);

    STARTUPINFOW startup{};
    startup.cb = static_cast<DWORD>(sizeof(startup));
    PROCESS_INFORMATION process{};
    if (!CreateProcessW(executable.c_str(), command_line.data(), nullptr, nullptr, FALSE,
            CREATE_NO_WINDOW, nullptr, nullptr, &startup, &process)) {
        return false;
    }

    // CreateProcessW returns only after the child process has been created.
    // Its inherited job membership is intentionally left to the test owner.
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    return true;
}

int run(std::wstring_view mode) {
    if (mode == L"plain") return 0;
    if (mode == L"sleep") {
        Sleep(60000);
        return 0;
    }
    if (mode == L"spawn-aux" || mode == L"deadline" || mode == L"spawn-mixed") {
        std::wstring auxiliary;
        if (!sibling_path(L"vctip.exe", auxiliary) || !launch_process(auxiliary, L"sleep")) return 3;
        if (mode == L"spawn-aux") return 0;
        if (mode == L"spawn-mixed") {
            std::wstring self;
            if (!module_path(self) || !launch_process(self, L"sleep")) return 4;
            return 0;
        }
        Sleep(60000);
        return 0;
    }
    if (mode == L"spawn-unexpected") {
        std::wstring self;
        if (!module_path(self) || !launch_process(self, L"sleep")) return 4;
        return 0;
    }
    return 64;
}

} // namespace

int wmain(int argc, wchar_t** argv) {
    if (argc != 2 || argv == nullptr || argv[1] == nullptr) return 64;
    return run(argv[1]);
}
