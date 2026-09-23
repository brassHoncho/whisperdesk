#include "LocalEditAttempt.h"
#include "LocalEditWire.h"
#include "local_edit_build.generated.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <tlhelp32.h>

#include <array>
#include <cwctype>
#include <string>

namespace {

template <std::size_t N>
bool ParseHex(const char * text, std::array<std::uint8_t, N> & result) {
    if (!text) return false;
    auto nibble = [](char value) -> int {
        if (value >= '0' && value <= '9') return value - '0';
        if (value >= 'a' && value <= 'f') return value - 'a' + 10;
        return -1;
    };
    for (std::size_t i = 0; i < N; ++i) {
        const int high = nibble(text[i * 2]), low = nibble(text[i * 2 + 1]);
        if (high < 0 || low < 0) return false;
        result[i] = static_cast<std::uint8_t>((high << 4) | low);
    }
    return text[N * 2] == '\0';
}

std::wstring Lower(std::wstring value) {
    for (auto & character : value) character = static_cast<wchar_t>(towlower(character));
    return value;
}

bool ModulesAreClosed() {
    wchar_t executable[MAX_PATH]{}; wchar_t system[MAX_PATH]{};
    const DWORD executableLength = GetModuleFileNameW(nullptr, executable, MAX_PATH);
    const UINT systemLength = GetSystemDirectoryW(system, MAX_PATH);
    if (executableLength == 0 || executableLength >= MAX_PATH || systemLength == 0 || systemLength >= MAX_PATH) return false;
    std::wstring exePath = Lower(std::wstring(executable, executableLength));
    std::wstring systemPrefix = Lower(std::wstring(system, systemLength));
    if (systemPrefix.back() != L'\\') systemPrefix.push_back(L'\\');
    const HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, GetCurrentProcessId());
    if (snapshot == INVALID_HANDLE_VALUE) return false;
    MODULEENTRY32W entry{}; entry.dwSize = sizeof(entry); bool ok = Module32FirstW(snapshot, &entry) != FALSE;
    while (ok) {
        const auto path = Lower(entry.szExePath);
        if (path != exePath && path.rfind(systemPrefix, 0) != 0) { CloseHandle(snapshot); return false; }
        ok = Module32NextW(snapshot, &entry) != FALSE;
    }
    const auto error = GetLastError(); CloseHandle(snapshot); return error == ERROR_NO_MORE_FILES;
}

} // namespace

int wmain(int argc, wchar_t ** argv) {
    if (!SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)) return 10;
    wdedit::HelperArguments arguments{};
    if (!wdedit::ParseHelperArguments(argc, argv, arguments)) return 11;
    if (!ModulesAreClosed()) return 12;
    std::array<std::uint8_t, 20> engine{}; std::array<std::uint8_t, 32> build{};
    if (!ParseHex(WD_EDIT_ENGINE_COMMIT_HEX, engine) || !ParseHex(WD_EDIT_BUILD_IDENTITY_HEX, build)) return 13;
    wdedit::StopState stop;
    wdedit::PipeClient pipe;
    if (!pipe.ConnectAndAuthenticate(arguments.pipe_name, arguments.parent_pid, stop)) return 14;
    if (!pipe.WriteFrame(wdedit::EncodeHello(arguments.identity, engine, build), stop)) return 15;
    wdedit::BeginRequest request{};
    if (!pipe.ReadBegin(arguments.identity, request, stop)) return 16;
    if (!pipe.BeginInboundWatch(stop)) return 17;
    const auto result = wdedit::RunQwen35Edit(request, stop);
    if (stop.IsStopped() || !ModulesAreClosed()) { pipe.StopInboundWatch(); return 18; }
    bool sent = false;
    if (result.succeeded) {
        sent = pipe.WriteFrame(wdedit::EncodeCandidate(arguments.identity, result.candidate_utf8, result.evidence), stop) &&
            pipe.WriteFrame(wdedit::EncodeCandidateEnd(arguments.identity, result.candidate_utf8), stop);
    } else {
        sent = pipe.WriteFrame(wdedit::EncodeFailure(arguments.identity, result.failure), stop) &&
            pipe.WriteFrame(wdedit::EncodeFailureEnd(arguments.identity, result.failure), stop);
    }
    const bool joined = pipe.StopInboundWatch();
    return sent && joined && !stop.IsStopped() ? 0 : 19;
}
