#include "LocalEditAttempt.h"
#include "LocalEditTemplate.h"
#include "local_edit_policy.generated.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <bcrypt.h>
#include <fcntl.h>
#include <io.h>

#include "ggml.h"
#include "gguf.h"
#include "ggml-backend.h"
#include "ggml-cpu.h"
#include "llama.h"

#include <algorithm>
#include <array>
#include <climits>
#include <cstdlib>
#include <cstdio>
#include <cwctype>
#include <cstring>
#include <limits>
#include <memory>
#include <string_view>
#include <vector>

namespace wdedit {
namespace {

constexpr std::uint64_t kExpectedModelBytes = 1270808448ULL;
constexpr std::string_view kExpectedModelSha = "516a5ce4d26131c7e8278b57fa3ee877ca85c98a8a2bbe8ff0fd52aa8cc4322b";
constexpr std::string_view kExpectedTemplateSha = "273d8e0e683b885071fb17e08d71e5f2a5ddfb5309756181681de4f5a1822d80";
constexpr llama_token kApprovedEog = 248046;

struct FileIdentity final {
    std::uint64_t bytes = 0;
    std::array<std::uint8_t, 32> sha256{};
};

class HeldModelFile final {
public:
    HeldModelFile() noexcept = default;
    ~HeldModelFile() { (void) Close(); }
    HeldModelFile(const HeldModelFile &) = delete;
    HeldModelFile & operator=(const HeldModelFile &) = delete;
    HeldModelFile(HeldModelFile && other) noexcept { MoveFrom(other); }
    HeldModelFile & operator=(HeldModelFile && other) noexcept {
        if (this != &other) { (void) Close(); MoveFrom(other); }
        return *this;
    }

    template<class FileOps>
    void Bind(FileOps & ops) noexcept {
        operations_ = &ops;
        close_handle_ = [](void * value, HANDLE handle) noexcept {
            return static_cast<FileOps *>(value)->CloseHandleValue(handle);
        };
        close_fd_ = [](void * value, int fd) noexcept {
            return static_cast<FileOps *>(value)->CloseFdValue(fd);
        };
        close_file_ = [](void * value, FILE * file) noexcept {
            return static_cast<FileOps *>(value)->CloseFileValue(file);
        };
    }

    void OwnHandle(HANDLE value) noexcept { raw_ = value; }
    void OwnFd(int value) noexcept { raw_ = INVALID_HANDLE_VALUE; fd_ = value; }
    void OwnFile(FILE * value) noexcept { fd_ = -1; file_ = value; }
    HANDLE Handle() const noexcept {
        if (raw_ != INVALID_HANDLE_VALUE) return raw_;
        if (fd_ != -1) return reinterpret_cast<HANDLE>(_get_osfhandle(fd_));
        if (file_) return reinterpret_cast<HANDLE>(_get_osfhandle(_fileno(file_)));
        return INVALID_HANDLE_VALUE;
    }
    FILE * File() const noexcept { return file_; }
    bool IsOpen() const noexcept { return file_ != nullptr; }
    bool Close() noexcept {
        bool ok = true;
        if (file_) { FILE * value = file_; file_ = nullptr; ok = close_file_ && close_file_(operations_, value); }
        else if (fd_ != -1) { const int value = fd_; fd_ = -1; ok = close_fd_ && close_fd_(operations_, value); }
        else if (raw_ != INVALID_HANDLE_VALUE) { HANDLE value = raw_; raw_ = INVALID_HANDLE_VALUE; ok = close_handle_ && close_handle_(operations_, value); }
        return ok;
    }

private:
    void MoveFrom(HeldModelFile & other) noexcept {
        raw_ = other.raw_; fd_ = other.fd_; file_ = other.file_; operations_ = other.operations_;
        close_handle_ = other.close_handle_; close_fd_ = other.close_fd_; close_file_ = other.close_file_;
        other.raw_ = INVALID_HANDLE_VALUE; other.fd_ = -1; other.file_ = nullptr; other.operations_ = nullptr;
        other.close_handle_ = nullptr; other.close_fd_ = nullptr; other.close_file_ = nullptr;
    }

    HANDLE raw_ = INVALID_HANDLE_VALUE;
    int fd_ = -1;
    FILE * file_ = nullptr;
    void * operations_ = nullptr;
    bool (*close_handle_)(void *, HANDLE) noexcept = nullptr;
    bool (*close_fd_)(void *, int) noexcept = nullptr;
    bool (*close_file_)(void *, FILE *) noexcept = nullptr;
};

struct GgufCloser { void operator()(gguf_context * value) const noexcept { if (value) gguf_free(value); } };
struct ModelCloser { void operator()(llama_model * value) const noexcept { if (value) llama_model_free(value); } };
struct ContextCloser { void operator()(llama_context * value) const noexcept { if (value) llama_free(value); } };
struct SamplerCloser { void operator()(llama_sampler * value) const noexcept { if (value) llama_sampler_free(value); } };
struct BackendLifetime {
    bool active = false;
    ~BackendLifetime() { if (active) llama_backend_free(); }
};

void DiscardLog(ggml_log_level, const char *, void *) {}
[[noreturn]] void AbortWithoutForwarding(const char *) {
    TerminateProcess(GetCurrentProcess(), 111);
    std::abort();
}
bool AbortRequested(StopState & stop) noexcept { return stop.IsStopped(); }
bool ContinueProgress(float, StopState & stop) noexcept { return !stop.IsStopped(); }
bool StopCallback(void * data) { return AbortRequested(*static_cast<StopState *>(data)); }
bool ProgressCallback(float progress, void * data) { return ContinueProgress(progress, *static_cast<StopState *>(data)); }

#if defined(WD_EDIT_NATIVE_TESTS)
thread_local bool gDiagnosticsInstalled = false;
#endif

void InstallDiagnostics() noexcept {
    llama_log_set(DiscardLog, nullptr);
    ggml_log_set(DiscardLog, nullptr);
    ggml_set_abort_callback(AbortWithoutForwarding);
#if defined(WD_EDIT_NATIVE_TESTS)
    gDiagnosticsInstalled = true;
#endif
}

bool ParseHex(std::string_view text, std::uint8_t * output, std::size_t outputBytes) {
    if (text.size() != outputBytes * 2) return false;
    auto nibble = [](char value) -> int {
        if (value >= '0' && value <= '9') return value - '0';
        if (value >= 'a' && value <= 'f') return value - 'a' + 10;
        return -1;
    };
    for (std::size_t i = 0; i < outputBytes; ++i) {
        const auto high = nibble(text[i * 2]); const auto low = nibble(text[i * 2 + 1]);
        if (high < 0 || low < 0) return false;
        output[i] = static_cast<std::uint8_t>((high << 4) | low);
    }
    return true;
}

bool HashBytes(const void * bytes, std::size_t length, std::array<std::uint8_t, 32> & result) {
    if (length > ULONG_MAX) return false;
    BCRYPT_ALG_HANDLE algorithm = nullptr; BCRYPT_HASH_HANDLE hash = nullptr;
    if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0) return false;
    bool ok = BCryptCreateHash(algorithm, &hash, nullptr, 0, nullptr, 0, 0) >= 0 &&
        BCryptHashData(hash, static_cast<PUCHAR>(const_cast<void *>(bytes)), static_cast<ULONG>(length), 0) >= 0 &&
        BCryptFinishHash(hash, result.data(), static_cast<ULONG>(result.size()), 0) >= 0;
    if (hash) BCryptDestroyHash(hash); BCryptCloseAlgorithmProvider(algorithm, 0);
    if (!ok) result.fill(0); return ok;
}

struct RealFileOps {
    HANDLE Open(const wchar_t * path) noexcept {
        return CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    }
    bool HashSeek(HANDLE file) noexcept { LARGE_INTEGER zero{}; return SetFilePointerEx(file, zero, nullptr, FILE_BEGIN) != FALSE; }
    bool HashRead(HANDLE file, void * buffer, DWORD desired, DWORD & read) noexcept {
        return ReadFile(file, buffer, desired, &read, nullptr) != FALSE;
    }
    bool HashOpen(BCRYPT_ALG_HANDLE & algorithm) noexcept {
        return BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) >= 0;
    }
    bool HashCreate(BCRYPT_ALG_HANDLE algorithm, BCRYPT_HASH_HANDLE & hash) noexcept {
        return BCryptCreateHash(algorithm, &hash, nullptr, 0, nullptr, 0, 0) >= 0;
    }
    bool HashUpdate(BCRYPT_HASH_HANDLE hash, std::uint8_t * bytes, DWORD length) noexcept {
        return BCryptHashData(hash, bytes, length, 0) >= 0;
    }
    bool HashFinish(BCRYPT_HASH_HANDLE hash, std::array<std::uint8_t, 32> & digest) noexcept {
        return BCryptFinishHash(hash, digest.data(), static_cast<ULONG>(digest.size()), 0) >= 0;
    }
    bool TransferSeek(HANDLE file) noexcept { LARGE_INTEGER zero{}; return SetFilePointerEx(file, zero, nullptr, FILE_BEGIN) != FALSE; }
    int ToFd(HANDLE file) noexcept { return _open_osfhandle(reinterpret_cast<intptr_t>(file), _O_RDONLY | _O_BINARY); }
    FILE * ToFile(int fd) noexcept { return _fdopen(fd, "rb"); }
    bool Unbuffer(FILE * file) noexcept { return setvbuf(file, nullptr, _IONBF, 0) == 0; }
    bool ParseSeek(FILE * file) noexcept { parse_seek_failed_ = fseek(file, 0, SEEK_SET) != 0; return !parse_seek_failed_; }
    bool LoadSeek(FILE * file) noexcept { load_seek_failed_ = fseek(file, 0, SEEK_SET) != 0; return !load_seek_failed_; }
    bool ParseSeekFailed() const noexcept { return parse_seek_failed_; }
    bool LoadSeekFailed() const noexcept { return load_seek_failed_; }
    bool CloseHandleValue(HANDLE handle) noexcept { return ::CloseHandle(handle) != FALSE; }
    bool CloseFdValue(int fd) noexcept { return _close(fd) == 0; }
    bool CloseFileValue(FILE * file) noexcept { return fclose(file) == 0; }
private:
    bool parse_seek_failed_ = false;
    bool load_seek_failed_ = false;
};

template<class FileOps>
bool HashHeldFile(HANDLE file, std::uint64_t expectedBytes, StopState & stop,
    FileOps & ops, std::array<std::uint8_t, 32> & digest) {
    if (!ops.HashSeek(file)) return false;
    BCRYPT_ALG_HANDLE algorithm = nullptr;
    BCRYPT_HASH_HANDLE hash = nullptr;
    bool ok = ops.HashOpen(algorithm) && ops.HashCreate(algorithm, hash);
    std::array<std::uint8_t, 128 * 1024> buffer{};
    std::uint64_t total = 0;
    while (ok && total < expectedBytes && !stop.IsStopped()) {
        DWORD read = 0;
        const auto desired = static_cast<DWORD>((std::min)(buffer.size(), static_cast<std::size_t>(expectedBytes - total)));
        if (!ops.HashRead(file, buffer.data(), desired, read) || read == 0 || read > desired) { ok = false; break; }
        total += read;
        ok = ops.HashUpdate(hash, buffer.data(), read);
    }
    if (ok && total == expectedBytes && !stop.IsStopped()) {
        std::uint8_t extra = 0;
        DWORD read = 0;
        ok = ops.HashRead(file, &extra, 1, read) && read == 0 && ops.HashFinish(hash, digest);
    } else {
        ok = false;
    }
    if (hash) BCryptDestroyHash(hash);
    if (algorithm) BCryptCloseAlgorithmProvider(algorithm, 0);
    if (!ok) digest.fill(0);
    return ok;
}

bool Utf8ToWide(std::string_view value, std::wstring & wide) {
    if (value.empty() || value.size() > INT_MAX || value.find('\0') != std::string_view::npos) return false;
    const int size = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), static_cast<int>(value.size()), nullptr, 0);
    if (size <= 0) return false;
    wide.resize(size);
    return MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), static_cast<int>(value.size()), wide.data(), size) == size;
}
bool IsDotNetWhitespace(wchar_t value) noexcept {
    return (value >= 0x0009 && value <= 0x000d) || value == 0x0020 || value == 0x0085 || value == 0x00a0 ||
        value == 0x1680 || (value >= 0x2000 && value <= 0x200a) || value == 0x2028 || value == 0x2029 ||
        value == 0x202f || value == 0x205f || value == 0x3000;
}
bool ContainsNonWhitespace(std::string_view value) {
    std::wstring wide; if (!Utf8ToWide(value, wide)) return false;
    return std::any_of(wide.begin(), wide.end(), [](wchar_t character) { return !IsDotNetWhitespace(character); });
}
bool ContainsForbidden(std::string_view value) {
    for (const auto & entry : kQwen35Policy)
        if (value.find(entry.text) != std::string_view::npos) return true;
    return false;
}
bool IsReserved(std::wstring value) {
    const auto dot = value.find(L'.'); if (dot != std::wstring::npos) value.resize(dot);
    std::transform(value.begin(), value.end(), value.begin(), towupper);
    if (value == L"CON" || value == L"PRN" || value == L"AUX" || value == L"NUL") return true;
    if (value.size() == 4 && ((value.rfind(L"COM", 0) == 0) || (value.rfind(L"LPT", 0) == 0)) &&
        value[3] >= L'1' && value[3] <= L'9') return true;
    return false;
}
bool ValidateLocalPathSyntax(const std::wstring & path) {
    if (path.size() < 4 || path[1] != L':' || path[2] != L'\\' ||
        !((path[0] >= L'A' && path[0] <= L'Z') || (path[0] >= L'a' && path[0] <= L'z')) ||
        path.find(L'/') != std::wstring::npos || path.find(L':', 2) != std::wstring::npos) return false;
    std::size_t start = 3;
    while (start < path.size()) {
        const auto end = path.find(L'\\', start); const auto count = (end == std::wstring::npos ? path.size() : end) - start;
        if (count == 0) return false; const auto component = path.substr(start, count);
        if (component == L"." || component == L".." || component.back() == L'.' || component.back() == L' ' || IsReserved(component)) return false;
        for (const auto c : component) if (c < 32 || wcschr(L"<>\"|?*:", c)) return false;
        start = end == std::wstring::npos ? path.size() : end + 1;
    }
    return true;
}
bool ValidateLocalPath(const std::wstring & path) {
    if (!ValidateLocalPathSyntax(path)) return false;
    wchar_t root[4] = {path[0], L':', L'\\', L'\0'};
    if (GetDriveTypeW(root) != DRIVE_FIXED) return false;
    std::wstring current(root); std::size_t start = 3;
    while (start < path.size()) {
        const auto end = path.find(L'\\', start);
        if (end == std::wstring::npos) break;
        current.append(path, start, end - start);
        const auto attributes = GetFileAttributesW(current.c_str());
        if (attributes == INVALID_FILE_ATTRIBUTES || (attributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) != FILE_ATTRIBUTE_DIRECTORY)
            return false;
        current.push_back(L'\\'); start = end + 1;
    }
    return true;
}

bool HeldPathMatches(HANDLE file, const std::wstring & requested) {
    std::vector<wchar_t> buffer(4096);
    const DWORD length = GetFinalPathNameByHandleW(file, buffer.data(), static_cast<DWORD>(buffer.size()), FILE_NAME_NORMALIZED);
    if (length == 0 || length >= buffer.size()) return false;
    std::wstring finalPath(buffer.data(), length);
    constexpr std::wstring_view prefix = L"\\\\?\\";
    if (finalPath.rfind(prefix, 0) == 0) finalPath.erase(0, prefix.size());
    return _wcsicmp(finalPath.c_str(), requested.c_str()) == 0;
}

struct HeldFileSnapshot final {
    DWORD volume = 0;
    DWORD index_high = 0;
    DWORD index_low = 0;
    DWORD links = 0;
    DWORD attributes = 0;
    std::uint64_t bytes = 0;
};

bool SnapshotHeldFile(HANDLE file, HeldFileSnapshot & snapshot) {
    BY_HANDLE_FILE_INFORMATION info{};
    LARGE_INTEGER size{};
    if (GetFileType(file) != FILE_TYPE_DISK || !GetFileInformationByHandle(file, &info) ||
        info.nNumberOfLinks == 0 || (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) != 0 ||
        !GetFileSizeEx(file, &size) || size.QuadPart < 0) return false;
    snapshot.volume = info.dwVolumeSerialNumber;
    snapshot.index_high = info.nFileIndexHigh;
    snapshot.index_low = info.nFileIndexLow;
    snapshot.links = info.nNumberOfLinks;
    snapshot.attributes = info.dwFileAttributes;
    snapshot.bytes = static_cast<std::uint64_t>(size.QuadPart);
    return true;
}

bool SameHeldFile(const HeldFileSnapshot & before, const HeldFileSnapshot & after) {
    return before.volume == after.volume && before.index_high == after.index_high &&
        before.index_low == after.index_low && before.bytes == after.bytes && after.links != 0 &&
        (after.attributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) == 0;
}

template<class FileOps>
FailureCode OpenVerifiedFile(std::wstring_view requestedPath, const FileIdentity & expected,
    StopState & stop, FileOps & ops, HeldModelFile & out) {
    if (stop.IsStopped() || requestedPath.empty() || requestedPath.find(L'\0') != std::wstring_view::npos) {
        return stop.IsStopped() ? FailureCode::GenerationFailed : FailureCode::InvalidRequest;
    }
    std::wstring path(requestedPath);
    if (!ValidateLocalPath(path)) return FailureCode::InvalidRequest;
    out.Bind(ops);
    const HANDLE raw = ops.Open(path.c_str());
    if (raw == INVALID_HANDLE_VALUE) return FailureCode::ModelUnavailable;
    out.OwnHandle(raw);
    HeldFileSnapshot before{};
    if (!HeldPathMatches(raw, path) || !SnapshotHeldFile(raw, before)) {
        (void) out.Close();
        return FailureCode::ModelUnavailable;
    }
    if (before.bytes != expected.bytes) {
        (void) out.Close();
        return FailureCode::ModelIdentityMismatch;
    }
    std::array<std::uint8_t, 32> digest{};
    if (!HashHeldFile(raw, expected.bytes, stop, ops, digest)) {
        (void) out.Close();
        return stop.IsStopped() ? FailureCode::GenerationFailed : FailureCode::ModelUnavailable;
    }
    HeldFileSnapshot after{};
    if (!SnapshotHeldFile(raw, after) || !SameHeldFile(before, after)) {
        (void) out.Close();
        return FailureCode::ModelUnavailable;
    }
    if (digest != expected.sha256) {
        (void) out.Close();
        return FailureCode::ModelIdentityMismatch;
    }
    if (!ops.TransferSeek(raw)) {
        (void) out.Close();
        return FailureCode::ModelUnavailable;
    }
    const int fd = ops.ToFd(raw);
    if (fd == -1) {
        (void) out.Close();
        return FailureCode::ModelUnavailable;
    }
    out.OwnFd(fd);
    FILE * file = ops.ToFile(fd);
    if (!file) {
        (void) out.Close();
        return FailureCode::ModelUnavailable;
    }
    out.OwnFile(file);
    if (!ops.Unbuffer(file)) {
        (void) out.Close();
        return FailureCode::ModelUnavailable;
    }
    return FailureCode::GenerationFailed;
}

template<class FileOps>
gguf_context * ParseBorrowedMetadata(HeldModelFile & held, FileOps & ops, StopState & stop) {
    if (!held.IsOpen() || stop.IsStopped() || !ops.ParseSeek(held.File()) || stop.IsStopped()) return nullptr;
    return gguf_init_from_file_ptr(held.File(), {true, nullptr});
}

bool VerifySplitMetadata(const gguf_context * metadata) {
    if (!metadata) return false;
    const auto count = gguf_find_key(metadata, "split.count");
    if (count >= 0 && (gguf_get_kv_type(metadata, count) != GGUF_TYPE_UINT32 || gguf_get_val_u32(metadata, count) != 1)) return false;
    const auto number = gguf_find_key(metadata, "split.no");
    return number < 0 || (gguf_get_kv_type(metadata, number) == GGUF_TYPE_UINT32 && gguf_get_val_u32(metadata, number) == 0);
}

template<class FileOps, class Loader>
llama_model * LoadBorrowedModel(HeldModelFile & held, const llama_model_params & params,
    FileOps & ops, Loader && loader, StopState & stop) {
    if (!held.IsOpen() || stop.IsStopped() || !ops.LoadSeek(held.File()) || stop.IsStopped()) return nullptr;
    return loader(held.File(), params);
}

bool RegistryIsCpuOnly() {
    return ggml_backend_reg_count() == 1 && ggml_backend_reg_get(0) == ggml_backend_cpu_reg() &&
        ggml_backend_dev_count() == 1 && ggml_backend_dev_get(0) != nullptr &&
        ggml_backend_dev_type(ggml_backend_dev_get(0)) == GGML_BACKEND_DEVICE_TYPE_CPU;
}
bool GgufString(gguf_context * context, const char * key, std::string_view expected) {
    const auto id = gguf_find_key(context, key);
    return id >= 0 && gguf_get_kv_type(context, id) == GGUF_TYPE_STRING &&
        gguf_get_val_str(context, id) && expected == gguf_get_val_str(context, id);
}
bool GgufU32(gguf_context * context, const char * key, std::uint32_t expected, bool optional = false) {
    const auto id = gguf_find_key(context, key);
    return id < 0 ? optional : gguf_get_kv_type(context, id) == GGUF_TYPE_UINT32 && gguf_get_val_u32(context, id) == expected;
}
bool GgufBool(gguf_context * context, const char * key, bool expected) {
    const auto id = gguf_find_key(context, key);
    return id >= 0 && gguf_get_kv_type(context, id) == GGUF_TYPE_BOOL && gguf_get_val_bool(context, id) == expected;
}
bool VerifyMetadata(gguf_context * metadata, std::string & templateText) {
    if (!VerifySplitMetadata(metadata) || !GgufString(metadata, "general.architecture", "qwen35") ||
        !GgufString(metadata, "tokenizer.ggml.model", "gpt2") ||
        !GgufString(metadata, "tokenizer.ggml.pre", "qwen35") ||
        !GgufU32(metadata, "tokenizer.ggml.eos_token_id", 248046) ||
        !GgufBool(metadata, "tokenizer.ggml.add_bos_token", false)) return false;
    const auto tokens = gguf_find_key(metadata, "tokenizer.ggml.tokens");
    if (tokens < 0 || gguf_get_kv_type(metadata, tokens) != GGUF_TYPE_ARRAY ||
        gguf_get_arr_type(metadata, tokens) != GGUF_TYPE_STRING || gguf_get_arr_n(metadata, tokens) != 248320) return false;
    const auto chat = gguf_find_key(metadata, "tokenizer.chat_template");
    if (chat < 0 || gguf_get_kv_type(metadata, chat) != GGUF_TYPE_STRING || !gguf_get_val_str(metadata, chat)) return false;
    templateText = gguf_get_val_str(metadata, chat);
    if (templateText.size() != 7755) return false;
    std::array<std::uint8_t, 32> digest{}, expected{};
    return HashBytes(templateText.data(), templateText.size(), digest) && ParseHex(kExpectedTemplateSha, expected.data(), expected.size()) && digest == expected;
}

bool IsGeneratedAttribute(llama_token_attr attr) noexcept {
    const auto value = static_cast<unsigned>(attr);
    const auto normal = static_cast<unsigned>(LLAMA_TOKEN_ATTR_NORMAL);
    const auto byte = static_cast<unsigned>(LLAMA_TOKEN_ATTR_BYTE);
    return value == normal || value == byte || value == (normal | byte);
}

bool IsOrdinaryAttribute(llama_token_attr attr) noexcept { return IsGeneratedAttribute(attr); }

class RealTokenOps final {
public:
    RealTokenOps(const llama_vocab * vocab, llama_context * context = nullptr, llama_sampler * sampler = nullptr) noexcept
        : vocab_(vocab), context_(context), sampler_(sampler) {}
    int32_t VocabCount() const { return llama_vocab_n_tokens(vocab_); }
    const char * Text(llama_token token) const { return llama_vocab_get_text(vocab_, token); }
    llama_token_attr Attr(llama_token token) const { return llama_vocab_get_attr(vocab_, token); }
    bool IsEog(llama_token token) const { return llama_vocab_is_eog(vocab_, token); }
    int32_t Tokenize(const char * text, int32_t length, llama_token * tokens, int32_t capacity,
        bool addSpecial, bool parseSpecial) { return llama_tokenize(vocab_, text, length, tokens, capacity, addSpecial, parseSpecial); }
    int32_t Piece(llama_token token, char * bytes, int32_t capacity, int32_t lstrip, bool special) {
        return llama_token_to_piece(vocab_, token, bytes, capacity, lstrip, special);
    }
    llama_token Sample() { return llama_sampler_sample(sampler_, context_, -1); }
    int32_t Decode(llama_batch batch) { return llama_decode(context_, batch); }
private:
    const llama_vocab * vocab_;
    llama_context * context_;
    llama_sampler * sampler_;
};

#if defined(WD_EDIT_NATIVE_TESTS)
class TestTokenOps final {
public:
    explicit TestTokenOps(const test::TokenCalls & calls) noexcept : calls_(calls) {}
    bool Valid() const noexcept {
        return calls_.vocab_count && calls_.text && calls_.attr && calls_.is_eog && calls_.tokenize &&
            calls_.piece && calls_.sample && calls_.decode;
    }
    int32_t VocabCount() const { return calls_.vocab_count(calls_.state); }
    const char * Text(llama_token token) const { return calls_.text(calls_.state, token); }
    llama_token_attr Attr(llama_token token) const { return calls_.attr(calls_.state, token); }
    bool IsEog(llama_token token) const { return calls_.is_eog(calls_.state, token); }
    int32_t Tokenize(const char * text, int32_t length, llama_token * tokens, int32_t capacity,
        bool addSpecial, bool parseSpecial) {
        return calls_.tokenize(calls_.state, text, length, tokens, capacity, addSpecial, parseSpecial);
    }
    int32_t Piece(llama_token token, char * bytes, int32_t capacity, int32_t lstrip, bool special) {
        return calls_.piece(calls_.state, token, bytes, capacity, lstrip, special);
    }
    llama_token Sample() { return calls_.sample(calls_.state); }
    int32_t Decode(llama_batch batch) { return calls_.decode(calls_.state, batch); }
    void * BatchState() const noexcept { return calls_.state; }
    void (*BatchReleased() const noexcept)(void *) noexcept { return calls_.batch_released; }
private:
    const test::TokenCalls & calls_;
};
#endif

template<class Ops>
bool VerifyVocabulary(Ops & ops) {
    const int32_t count = ops.VocabCount();
    if (count != 248320) return false;
    bool approvedEog = false;
    for (llama_token id = 0; id < count; ++id) {
        if (ops.IsEog(id) && id == kApprovedEog) approvedEog = true;
    }
    if (!approvedEog) return false;
    for (const auto & entry : kQwen35Policy) {
        const auto * text = ops.Text(entry.id);
        const auto expectedAttr = entry.type == 3 ? LLAMA_TOKEN_ATTR_CONTROL :
            entry.type == 4 ? LLAMA_TOKEN_ATTR_USER_DEFINED : LLAMA_TOKEN_ATTR_UNUSED;
        if (!text || entry.text != text || ops.Attr(entry.id) != expectedAttr) return false;
    }
    return true;
}

enum class TokenizeResult { Success, Invalid, CapacityExceeded };

template<class Ops>
TokenizeResult Tokenize(Ops & ops, std::string_view text, std::vector<llama_token> & tokens) {
    if (text.size() > INT_MAX) return TokenizeResult::Invalid;
    const int32_t needed = ops.Tokenize(text.data(), static_cast<int32_t>(text.size()), nullptr, 0, false, true);
    if (needed == INT32_MIN || needed > 0) return TokenizeResult::Invalid;
    const int32_t count = -needed;
    if (count > 8192) return TokenizeResult::CapacityExceeded;
    tokens.resize(static_cast<std::size_t>(count));
    const int32_t actual = ops.Tokenize(text.data(), static_cast<int32_t>(text.size()), tokens.data(), count, false, true);
    return actual == count ? TokenizeResult::Success : TokenizeResult::Invalid;
}

template<class Ops>
TokenizeResult VerifyPromptBoundaries(Ops & ops, std::string_view prompt, const std::vector<llama_token> & whole) {
    const std::array<std::string_view, 7> controls = {"<|im_start|>","<|im_end|>","<|im_start|>","<|im_end|>","<|im_start|>","<think>","</think>"};
    const std::array<llama_token, 7> ids = {248045,248046,248045,248046,248045,248068,248069};
    std::vector<llama_token> rebuilt; std::size_t offset = 0;
    for (std::size_t index = 0; index < controls.size(); ++index) {
        const auto position = prompt.find(controls[index], offset);
        if (position == std::string_view::npos) return TokenizeResult::Invalid;
        std::vector<llama_token> ordinary;
        const auto tokenized = Tokenize(ops, prompt.substr(offset, position - offset), ordinary);
        if (tokenized != TokenizeResult::Success) return tokenized;
        for (const auto token : ordinary)
            if (token < 0 || token >= ops.VocabCount() || !IsOrdinaryAttribute(ops.Attr(token))) return TokenizeResult::Invalid;
        rebuilt.insert(rebuilt.end(), ordinary.begin(), ordinary.end()); rebuilt.push_back(ids[index]);
        offset = position + controls[index].size();
    }
    std::vector<llama_token> tail;
    const auto tokenized = Tokenize(ops, prompt.substr(offset), tail);
    if (tokenized != TokenizeResult::Success) return tokenized;
    for (const auto token : tail)
        if (token < 0 || token >= ops.VocabCount() || !IsOrdinaryAttribute(ops.Attr(token))) return TokenizeResult::Invalid;
    rebuilt.insert(rebuilt.end(), tail.begin(), tail.end());
    return rebuilt == whole ? TokenizeResult::Success : TokenizeResult::Invalid;
}

template<class Ops>
FailureCode PreparePromptTokens(Ops & ops, std::string_view prompt,
    std::vector<llama_token> & tokens, bool & valid) {
    valid = false;
    const auto whole = Tokenize(ops, prompt, tokens);
    if (whole == TokenizeResult::CapacityExceeded) return FailureCode::ContextLimit;
    if (whole != TokenizeResult::Success || tokens.empty()) return FailureCode::UnsupportedModelOrTemplate;
    const auto boundaries = VerifyPromptBoundaries(ops, prompt, tokens);
    if (boundaries == TokenizeResult::CapacityExceeded) return FailureCode::ContextLimit;
    if (boundaries != TokenizeResult::Success) return FailureCode::UnsupportedModelOrTemplate;
    valid = true;
    return FailureCode::GenerationFailed;
}

FailureCode ValidatePromptCapacity(std::size_t promptTokens, std::uint32_t actualCapacity, bool & valid) noexcept {
    valid = promptTokens <= 7679 && promptTokens + 513 <= actualCapacity;
    return valid ? FailureCode::GenerationFailed : FailureCode::ContextLimit;
}

FailureCode DecodeFailure(int result) {
    if (result == 1) return FailureCode::ContextLimit;
    return FailureCode::GenerationFailed;
}

FailureCode ValidateInput(const BeginRequest & request, bool & valid) {
    valid = false;
    if (request.source_utf8.size() > 16384 || request.instruction_utf8.size() > 4096 ||
        request.model_path_utf8.size() > 4096) return FailureCode::InputTooLarge;
    if (request.template_profile != 1) return FailureCode::UnsupportedModelOrTemplate;
    std::wstring source, instruction, path;
    if (request.context_tokens != 8192 || request.content_tokens != 512 || request.candidate_bytes != 8192 ||
        request.requested_device != 1 || request.source_utf8.empty() || request.instruction_utf8.empty() ||
        !Utf8ToWide(request.source_utf8, source) || !Utf8ToWide(request.instruction_utf8, instruction) ||
        !ContainsNonWhitespace(request.instruction_utf8) || !Utf8ToWide(request.model_path_utf8, path) ||
        !ValidateLocalPathSyntax(path)) return FailureCode::InvalidRequest;
    std::array<std::uint8_t, 32> expectedModel{};
    if (!ParseHex(kExpectedModelSha, expectedModel.data(), expectedModel.size())) return FailureCode::GenerationFailed;
    if (request.model_bytes != kExpectedModelBytes || request.model_sha256 != expectedModel)
        return FailureCode::ModelIdentityMismatch;
    if (ContainsForbidden(request.source_utf8) || ContainsForbidden(request.instruction_utf8))
        return FailureCode::UnsupportedControlContent;
    valid = true;
    return FailureCode::GenerationFailed;
}

class BatchOwner final {
public:
    template<class Ops>
    explicit BatchOwner(Ops &) : batch_(llama_batch_init(512, 0, 1)) {}
#if defined(WD_EDIT_NATIVE_TESTS)
    explicit BatchOwner(TestTokenOps & ops)
        : batch_(llama_batch_init(512, 0, 1)), state_(ops.BatchState()), released_(ops.BatchReleased()) {}
#endif
    ~BatchOwner() {
        llama_batch_free(batch_);
#if defined(WD_EDIT_NATIVE_TESTS)
        if (released_) released_(state_);
#endif
    }
    BatchOwner(const BatchOwner &) = delete;
    BatchOwner & operator=(const BatchOwner &) = delete;
    llama_batch & Get() noexcept { return batch_; }
    bool Valid() const noexcept {
        return batch_.token && batch_.pos && batch_.n_seq_id && batch_.seq_id && batch_.logits;
    }
private:
    llama_batch batch_{};
#if defined(WD_EDIT_NATIVE_TESTS)
    void * state_ = nullptr;
    void (*released_)(void *) noexcept = nullptr;
#endif
};

template<class Ops>
AttemptResult GenerateTokens(Ops & ops, const std::vector<llama_token> & prompt,
    std::uint32_t actualCapacity, StopState & stop) {
    AttemptResult result{};
    BatchOwner batchOwner(ops);
    if (!batchOwner.Valid()) return result;
    llama_batch & batch = batchOwner.Get();
    if (prompt.empty()) { result.failure = FailureCode::UnsupportedModelOrTemplate; return result; }
    bool capacityValid = false;
    result.failure = ValidatePromptCapacity(prompt.size(), actualCapacity, capacityValid);
    if (!capacityValid) return result;
    std::size_t submitted = 0;
    while (submitted < prompt.size()) {
        if (stop.IsStopped()) return result;
        const std::size_t count = (std::min<std::size_t>)(512, prompt.size() - submitted);
        batch.n_tokens = static_cast<int32_t>(count);
        for (std::size_t index = 0; index < count; ++index) {
            batch.token[index] = prompt[submitted + index];
            batch.pos[index] = static_cast<llama_pos>(submitted + index);
            batch.n_seq_id[index] = 1;
            batch.seq_id[index][0] = 0;
            batch.logits[index] = index + 1 == count ? 1 : 0;
        }
        const int32_t decoded = ops.Decode(batch);
        if (stop.IsStopped()) return result;
        if (decoded != 0) { result.failure = DecodeFailure(decoded); return result; }
        submitted += count;
    }

    std::string candidate;
    std::uint32_t generated = 0;
    while (!stop.IsStopped()) {
        const llama_token token = ops.Sample();
        if (stop.IsStopped()) return AttemptResult{};
        const int32_t vocabCount = ops.VocabCount();
        if (token < 0 || token >= vocabCount) return result;
        if (ops.IsEog(token)) {
            if (token != kApprovedEog) result.failure = FailureCode::UnsupportedModelOrTemplate;
            else if (generated == 0) result.failure = FailureCode::EmptyCandidate;
            else result.succeeded = true;
            break;
        }
        if (generated == 512) { result.failure = FailureCode::OutputLimit; break; }
        if (!IsGeneratedAttribute(ops.Attr(token))) {
            result.failure = FailureCode::UnsupportedControlContent;
            break;
        }
        std::array<char, 512> piece{};
        int32_t bytes = ops.Piece(token, piece.data(), static_cast<int32_t>(piece.size()), 0, false);
        if (stop.IsStopped()) return AttemptResult{};
        std::vector<char> expanded;
        if (bytes < 0) {
            if (bytes == INT32_MIN || -bytes > 8192) return result;
            expanded.resize(static_cast<std::size_t>(-bytes));
            const int32_t capacity = static_cast<int32_t>(expanded.size());
            bytes = ops.Piece(token, expanded.data(), capacity, 0, false);
            if (stop.IsStopped()) return AttemptResult{};
            if (bytes < 0 || bytes > capacity) return result;
        } else if (bytes > static_cast<int32_t>(piece.size())) {
            return result;
        }
        if (bytes <= 0) { result.failure = FailureCode::EmptyCandidate; break; }
        if (candidate.size() + static_cast<std::size_t>(bytes) > 8192) {
            result.failure = FailureCode::OutputLimit;
            break;
        }
        candidate.append(expanded.empty() ? piece.data() : expanded.data(), static_cast<std::size_t>(bytes));
        batch.n_tokens = 1;
        batch.token[0] = token;
        batch.pos[0] = static_cast<llama_pos>(prompt.size() + generated);
        batch.n_seq_id[0] = 1;
        batch.seq_id[0][0] = 0;
        batch.logits[0] = 1;
        const int32_t decoded = ops.Decode(batch);
        if (stop.IsStopped()) return AttemptResult{};
        if (decoded != 0) { result.failure = DecodeFailure(decoded); break; }
        ++generated;
    }
    if (stop.IsStopped()) return AttemptResult{};
    if (!result.succeeded) return result;
    std::wstring candidateWide;
    if (!Utf8ToWide(candidate, candidateWide)) {
        result.succeeded = false;
        result.failure = FailureCode::GenerationFailed;
    } else if (ContainsForbidden(candidate)) {
        result.succeeded = false;
        result.failure = FailureCode::UnsupportedControlContent;
    } else if (!std::any_of(candidateWide.begin(), candidateWide.end(),
        [](wchar_t character) { return !IsDotNetWhitespace(character); })) {
        result.succeeded = false;
        result.failure = FailureCode::EmptyCandidate;
    }
    if (result.succeeded) {
        result.candidate_utf8 = std::move(candidate);
        result.evidence.generated_tokens = generated;
    }
    return result;
}

#if defined(WD_EDIT_NATIVE_TESTS)
class TestFileOps final {
public:
    explicit TestFileOps(test::FileHooks & hooks) noexcept : hooks_(hooks) {}

    HANDLE Open(const wchar_t * path) noexcept {
        if (Injected(test::FileOp::Open)) { Observe(test::FileOp::Open, 0, false); return INVALID_HANDLE_VALUE; }
        const HANDLE value = real_.Open(path);
        open_completed_ = value != INVALID_HANDLE_VALUE;
        Observe(test::FileOp::Open, reinterpret_cast<intptr_t>(value), value != INVALID_HANDLE_VALUE);
        return value;
    }
    bool HashSeek(HANDLE file) noexcept { return Forward(test::FileOp::HashSeek, reinterpret_cast<intptr_t>(file), [&] { return real_.HashSeek(file); }); }
    bool HashRead(HANDLE file, void * buffer, DWORD desired, DWORD & read) noexcept {
        if (Injected(test::FileOp::HashRead)) { read = 0; Observe(test::FileOp::HashRead, reinterpret_cast<intptr_t>(file), false); return false; }
        const bool ok = real_.HashRead(file, buffer, desired, read);
        Observe(test::FileOp::HashRead, reinterpret_cast<intptr_t>(file), ok);
        return ok;
    }
    bool HashOpen(BCRYPT_ALG_HANDLE & value) noexcept {
        if (Injected(test::FileOp::HashOpen)) { value = nullptr; Observe(test::FileOp::HashOpen, 0, false); return false; }
        const bool ok = real_.HashOpen(value); Observe(test::FileOp::HashOpen, reinterpret_cast<intptr_t>(value), ok); return ok;
    }
    bool HashCreate(BCRYPT_ALG_HANDLE algorithm, BCRYPT_HASH_HANDLE & value) noexcept {
        if (Injected(test::FileOp::HashCreate)) { value = nullptr; Observe(test::FileOp::HashCreate, 0, false); return false; }
        const bool ok = real_.HashCreate(algorithm, value); Observe(test::FileOp::HashCreate, reinterpret_cast<intptr_t>(value), ok); return ok;
    }
    bool HashUpdate(BCRYPT_HASH_HANDLE hash, std::uint8_t * bytes, DWORD length) noexcept {
        return Forward(test::FileOp::HashUpdate, reinterpret_cast<intptr_t>(hash), [&] { return real_.HashUpdate(hash, bytes, length); });
    }
    bool HashFinish(BCRYPT_HASH_HANDLE hash, std::array<std::uint8_t, 32> & digest) noexcept {
        return Forward(test::FileOp::HashFinish, reinterpret_cast<intptr_t>(hash), [&] { return real_.HashFinish(hash, digest); });
    }
    bool TransferSeek(HANDLE file) noexcept { return Forward(test::FileOp::TransferSeek, reinterpret_cast<intptr_t>(file), [&] { return real_.TransferSeek(file); }); }
    int ToFd(HANDLE file) noexcept {
        if (Injected(test::FileOp::ToFd)) { Observe(test::FileOp::ToFd, reinterpret_cast<intptr_t>(file), false); return -1; }
        const int value = real_.ToFd(file); Observe(test::FileOp::ToFd, value, value != -1); return value;
    }
    FILE * ToFile(int fd) noexcept {
        if (Injected(test::FileOp::ToFile)) { Observe(test::FileOp::ToFile, fd, false); return nullptr; }
        FILE * value = real_.ToFile(fd); Observe(test::FileOp::ToFile, reinterpret_cast<intptr_t>(value), value != nullptr); return value;
    }
    bool Unbuffer(FILE * file) noexcept { return Forward(test::FileOp::Unbuffer, reinterpret_cast<intptr_t>(file), [&] { return real_.Unbuffer(file); }); }
    bool ParseSeek(FILE * file) noexcept {
        parse_seek_failed_ = !Forward(test::FileOp::ParseSeek, reinterpret_cast<intptr_t>(file), [&] { return real_.ParseSeek(file); });
        return !parse_seek_failed_;
    }
    bool LoadSeek(FILE * file) noexcept {
        load_seek_failed_ = !Forward(test::FileOp::LoadSeek, reinterpret_cast<intptr_t>(file), [&] { return real_.LoadSeek(file); });
        return !load_seek_failed_;
    }
    bool ParseSeekFailed() const noexcept { return parse_seek_failed_; }
    bool LoadSeekFailed() const noexcept { return load_seek_failed_; }
    bool CloseHandleValue(HANDLE value) noexcept { return Close(test::FileOp::CloseHandle, reinterpret_cast<intptr_t>(value), [&] { return real_.CloseHandleValue(value); }); }
    bool CloseFdValue(int value) noexcept { return Close(test::FileOp::CloseFd, value, [&] { return real_.CloseFdValue(value); }); }
    bool CloseFileValue(FILE * value) noexcept { return Close(test::FileOp::CloseFile, reinterpret_cast<intptr_t>(value), [&] { return real_.CloseFileValue(value); }); }
    bool AnyCloseCompleted() const noexcept { return close_completed_; }
    bool CloseReportedFailure() const noexcept { return close_reported_failure_; }
    bool OpenCompleted() const noexcept { return open_completed_; }

private:
    bool Injected(test::FileOp op) noexcept {
        const auto index = static_cast<std::size_t>(op);
        const auto occurrence = ++occurrences_[index];
        return (hooks_.fail_occurrence != 0 && hooks_.fail_op == op && occurrence == hooks_.fail_occurrence) ||
            (hooks_.second_fail_occurrence != 0 && hooks_.second_fail_op == op && occurrence == hooks_.second_fail_occurrence);
    }
    void Observe(test::FileOp op, intptr_t resource, bool completed) noexcept {
        if (hooks_.observe) hooks_.observe(hooks_.state, op, resource, completed);
    }
    template<class Action>
    bool Forward(test::FileOp op, intptr_t resource, Action && action) noexcept {
        if (Injected(op)) { Observe(op, resource, false); return false; }
        const bool ok = action(); Observe(op, resource, ok); return ok;
    }
    template<class Action>
    bool Close(test::FileOp op, intptr_t resource, Action && action) noexcept {
        const bool injected = Injected(op);
        const bool actual = action();
        close_completed_ = close_completed_ || actual;
        close_reported_failure_ = close_reported_failure_ || injected || !actual;
        Observe(op, resource, actual);
        return actual && !injected;
    }

    test::FileHooks & hooks_;
    RealFileOps real_{};
    std::array<std::uint32_t, 16> occurrences_{};
    bool open_completed_ = false;
    bool close_completed_ = false;
    bool close_reported_failure_ = false;
    bool parse_seek_failed_ = false;
    bool load_seek_failed_ = false;
};

bool FixtureIdentity(test::FileFixture fixture, FileIdentity & identity) {
    std::string_view digest;
    switch (fixture) {
        case test::FileFixture::Bytes: identity.bytes = 131073; digest = "9362cbf2dcfa9b69745d5afc3042ceaf2f88a01f0c1ea3d8234a685b984722c3"; break;
        case test::FileFixture::TinyGguf: identity.bytes = 24; digest = "a4e5e156ddec27e286f75328784d7106b60a4eb1d246e950a001a3f944fbda99"; break;
        case test::FileFixture::SplitCountTwo: identity.bytes = 51; digest = "9f8f97b580e1e5daa168dbf795942adeec4ef7fcf3d19381d2149cd2b79ac8e6"; break;
        case test::FileFixture::SplitContinuation: identity.bytes = 48; digest = "bcca5ef457a95e72d0e6cfb869835f1735d5a5a11d5f55d51e02ac13f78634fd"; break;
        case test::FileFixture::SplitWrongType: identity.bytes = 56; digest = "4159cc47556f7ede8f65116c07c7b9e9f6abfbc609df47ed6c4c9a62051e4b4c"; break;
        default: return false;
    }
    return ParseHex(digest, identity.sha256.data(), identity.sha256.size());
}

bool FullPath(std::wstring_view value, std::wstring & result) {
    if (value.empty() || value.find(L'\0') != std::wstring_view::npos) return false;
    const std::wstring input(value);
    const DWORD needed = GetFullPathNameW(input.c_str(), 0, nullptr, nullptr);
    if (needed == 0) return false;
    std::vector<wchar_t> buffer(static_cast<std::size_t>(needed));
    const DWORD written = GetFullPathNameW(input.c_str(), needed, buffer.data(), nullptr);
    if (written == 0 || written >= needed) return false;
    result.assign(buffer.data(), written);
    return true;
}

bool EnvironmentValue(const wchar_t * name, std::wstring & result) {
    const DWORD needed = GetEnvironmentVariableW(name, nullptr, 0);
    if (needed <= 1) return false;
    std::vector<wchar_t> buffer(static_cast<std::size_t>(needed));
    const DWORD written = GetEnvironmentVariableW(name, buffer.data(), needed);
    if (written == 0 || written >= needed) return false;
    result.assign(buffer.data(), written);
    return true;
}

bool StartsWithPath(const std::wstring & value, const std::wstring & prefix) {
    return value.size() >= prefix.size() && _wcsnicmp(value.c_str(), prefix.c_str(), prefix.size()) == 0;
}

bool IsTaskOwnedProbePath(std::wstring_view value) {
    std::wstring rootValue, recordValue, root, record, path;
    if (!EnvironmentValue(L"WD_EDIT_TASK_ARTIFACT_DIR", rootValue) ||
        !EnvironmentValue(L"WD_EDIT_ACCEPTED_RECORD", recordValue) ||
        !FullPath(rootValue, root) || !FullPath(recordValue, record) || !FullPath(value, path)) return false;
    const auto slash = record.find_last_of(L"\\/");
    if (slash == std::wstring::npos) return false;
    std::wstring runs = record.substr(0, slash);
    runs.append(L"\\runs\\");
    if (root.back() != L'\\') root.push_back(L'\\');
    if (!StartsWithPath(root, runs) || root.size() <= runs.size()) return false;
    const auto runName = root.substr(runs.size(), root.size() - runs.size() - 1);
    if (runName.empty() || runName.find_first_of(L"\\/") != std::wstring::npos) return false;
    return path.size() > root.size() && StartsWithPath(path, root) && ValidateLocalPath(path);
}
#endif

} // namespace

#if defined(WD_EDIT_NATIVE_TESTS)
namespace test {

FileProbeResult ProbeHeldFile(std::wstring_view taskPath, FileFixture fixture,
    StopState & stop, FileHooks & hooks, BorrowedLoad load, void * loadState) noexcept {
    FileProbeResult result{};
#if defined(WD_EDIT_NATIVE_TESTS)
    gDiagnosticsInstalled = false;
#endif
    TestFileOps ops(hooks);
    HeldModelFile held;
    try {
        FileIdentity expected{};
        if (!IsTaskOwnedProbePath(taskPath) || !FixtureIdentity(fixture, expected) || !load) {
            result.failure = FailureCode::InvalidRequest;
            return result;
        }
        result.failure = OpenVerifiedFile(taskPath, expected, stop, ops, held);
        result.opened = ops.OpenCompleted();
        if (!held.IsOpen()) {
            result.closed = ops.AnyCloseCompleted();
            result.close_reported_failure = ops.CloseReportedFailure();
            return result;
        }
        InstallDiagnostics();
#if defined(WD_EDIT_NATIVE_TESTS)
        result.diagnostics_installed_before_parse = gDiagnosticsInstalled;
#endif
        std::unique_ptr<gguf_context, GgufCloser> metadata(ParseBorrowedMetadata(held, ops, stop));
        if (!metadata) {
            result.failure = stop.IsStopped() ? FailureCode::GenerationFailed :
                ops.ParseSeekFailed() ? FailureCode::ModelUnavailable : FailureCode::UnsupportedModelOrTemplate;
            (void) held.Close();
            result.closed = ops.AnyCloseCompleted();
            result.close_reported_failure = ops.CloseReportedFailure();
            return result;
        }
        result.parsed = true;
        result.split_valid = VerifySplitMetadata(metadata.get());
        metadata.reset();
        if (!result.split_valid) {
            result.failure = FailureCode::UnsupportedModelOrTemplate;
            (void) held.Close();
            result.closed = ops.AnyCloseCompleted();
            result.close_reported_failure = ops.CloseReportedFailure();
            return result;
        }
        ggml_backend_dev_t devices[] = {nullptr};
        auto params = llama_model_default_params();
        params.devices = devices;
        params.n_gpu_layers = 0;
        params.split_mode = LLAMA_SPLIT_MODE_NONE;
        params.load_mode = LLAMA_LOAD_MODE_NONE;
        params.lazy_mode = LLAMA_LAZY_MODE_OFF;
        params.progress_callback = ProgressCallback;
        params.progress_callback_user_data = &stop;
        params.vocab_only = false;
        params.no_alloc = false;
        params.load_mtp = false;
        auto invoke = [&](FILE * borrowed, const llama_model_params & actual) noexcept -> llama_model * {
            result.load_called = true;
            return load(loadState, borrowed, actual);
        };
        llama_model * unexpected = LoadBorrowedModel(held, params, ops, invoke, stop);
        result.failure = unexpected ? FailureCode::RuntimeUnavailable :
            ops.LoadSeekFailed() ? FailureCode::ModelUnavailable : FailureCode::GenerationFailed;
        const bool closeOk = held.Close();
        result.closed = ops.AnyCloseCompleted();
        result.close_reported_failure = ops.CloseReportedFailure();
        if (!closeOk) result.failure = FailureCode::RuntimeUnavailable;
        return result;
    } catch (...) {
        (void) held.Close();
        result.closed = ops.AnyCloseCompleted();
        result.close_reported_failure = ops.CloseReportedFailure();
        result.failure = FailureCode::GenerationFailed;
        return result;
    }
}

AttemptResult ProbeTokens(const TokenCalls & calls, const std::vector<llama_token> & prompt,
    std::uint32_t actualCapacity, StopState & stop) noexcept {
    try {
        TestTokenOps ops(calls);
        if (!ops.Valid()) return {};
        return GenerateTokens(ops, prompt, actualCapacity, stop);
    } catch (...) {
        return {};
    }
}

bool ProbeVocabulary(const TokenCalls & calls) noexcept {
    try {
        TestTokenOps ops(calls);
        return ops.Valid() && VerifyVocabulary(ops);
    } catch (...) {
        return false;
    }
}

bool ProbePrompt(const TokenCalls & calls, std::string_view prompt) noexcept {
    try {
        TestTokenOps ops(calls);
        std::vector<llama_token> whole;
        bool valid = false;
        return ops.Valid() && PreparePromptTokens(ops, prompt, whole, valid) == FailureCode::GenerationFailed && valid;
    } catch (...) {
        return false;
    }
}

FailureCode ProbePromptStatus(const TokenCalls & calls, std::string_view prompt, bool & valid) noexcept {
    valid = false;
    try {
        TestTokenOps ops(calls);
        if (!ops.Valid()) return FailureCode::GenerationFailed;
        std::vector<llama_token> whole;
        const auto prepared = PreparePromptTokens(ops, prompt, whole, valid);
        if (!valid) return prepared;
        return ValidatePromptCapacity(whole.size(), 8192, valid);
    } catch (...) {
        valid = false;
        return FailureCode::GenerationFailed;
    }
}

FailureCode ProbeInput(const BeginRequest & request, bool & valid) noexcept {
    try {
        return ValidateInput(request, valid);
    } catch (...) {
        valid = false;
        return FailureCode::GenerationFailed;
    }
}

bool ProbeProgress(float progress, StopState & stop) noexcept { return ContinueProgress(progress, stop); }
bool ProbeAbort(StopState & stop) noexcept { return AbortRequested(stop); }

} // namespace test
#endif

AttemptResult RunQwen35Edit(const BeginRequest & request, StopState & stop) noexcept {
    InstallDiagnostics();
    AttemptResult result{};
    BackendLifetime backend;
    RealFileOps fileOps;
    HeldModelFile file;
    try {
        if (stop.IsStopped()) return result;
        bool inputValid = false;
        result.failure = ValidateInput(request, inputValid);
        if (!inputValid) return result;
        std::array<std::uint8_t, 32> expectedModel{};
        if (!ParseHex(kExpectedModelSha, expectedModel.data(), expectedModel.size())) return result;
        std::wstring path; if (!Utf8ToWide(request.model_path_utf8, path)) return result;
        const FileIdentity modelIdentity{kExpectedModelBytes, expectedModel};
        result.failure = OpenVerifiedFile(path, modelIdentity, stop, fileOps, file);
        if (!file.IsOpen()) return result;
        const auto modelDigest = expectedModel;
        std::unique_ptr<gguf_context, GgufCloser> metadata(ParseBorrowedMetadata(file, fileOps, stop));
        if (!metadata) {
            result.failure = stop.IsStopped() ? FailureCode::GenerationFailed :
                fileOps.ParseSeekFailed() ? FailureCode::ModelUnavailable : FailureCode::UnsupportedModelOrTemplate;
            return result;
        }
        std::string templateText;
        if (!VerifyMetadata(metadata.get(), templateText)) { result.failure = FailureCode::UnsupportedModelOrTemplate; return result; }
        metadata.reset();

        llama_backend_init();
        backend.active = true;
        if (!RegistryIsCpuOnly()) { result.failure = FailureCode::RuntimeUnavailable; return result; }
        ggml_backend_dev_t devices[] = {nullptr};
        auto modelParams = llama_model_default_params();
        modelParams.devices = devices; modelParams.tensor_buft_overrides = nullptr; modelParams.n_gpu_layers = 0;
        modelParams.split_mode = LLAMA_SPLIT_MODE_NONE; modelParams.load_mode = LLAMA_LOAD_MODE_NONE;
        modelParams.lazy_mode = LLAMA_LAZY_MODE_OFF; modelParams.tensor_split = nullptr;
        modelParams.progress_callback = ProgressCallback; modelParams.progress_callback_user_data = &stop;
        modelParams.kv_overrides = nullptr; modelParams.vocab_only = false; modelParams.check_tensors = false;
        modelParams.use_extra_bufts = false; modelParams.no_host = false; modelParams.no_alloc = false; modelParams.load_mtp = false;
        std::unique_ptr<llama_model, ModelCloser> model(LoadBorrowedModel(file, modelParams, fileOps,
            [](FILE * borrowed, const llama_model_params & params) { return llama_model_load_from_file_ptr(borrowed, params); }, stop));
        if (!model || stop.IsStopped()) {
            result.failure = fileOps.LoadSeekFailed() ? FailureCode::ModelUnavailable : FailureCode::GenerationFailed;
            return result;
        }
        const auto * vocab = llama_model_get_vocab(model.get());
        RealTokenOps vocabularyOps(vocab);
        if (!VerifyVocabulary(vocabularyOps)) { model.reset(); result.failure = FailureCode::UnsupportedModelOrTemplate; return result; }
        const auto * actualTemplate = llama_model_chat_template(model.get(), nullptr);
        if (!actualTemplate || templateText != actualTemplate) { model.reset(); result.failure = FailureCode::UnsupportedModelOrTemplate; return result; }
        auto rendered = RenderQwen35Edit(templateText, request.source_utf8, request.instruction_utf8);
        InstallDiagnostics();
        if (rendered.status != TemplateStatus::Rendered) {
            model.reset();
            result.failure = rendered.status == TemplateStatus::LimitExceeded ? FailureCode::InputTooLarge :
                rendered.status == TemplateStatus::InvalidInput ? FailureCode::InvalidRequest :
                rendered.status == TemplateStatus::UnsupportedProfile || rendered.status == TemplateStatus::TemplateRejected
                    ? FailureCode::UnsupportedModelOrTemplate : FailureCode::GenerationFailed;
            return result;
        }
        std::vector<llama_token> promptTokens;
        bool promptValid = false;
        result.failure = PreparePromptTokens(vocabularyOps, rendered.prompt_utf8, promptTokens, promptValid);
        if (!promptValid) { model.reset(); return result; }
        result.failure = ValidatePromptCapacity(promptTokens.size(), 8192, promptValid);
        if (!promptValid) { model.reset(); return result; }
        auto contextParams = llama_context_default_params();
        contextParams.n_ctx = 8192; contextParams.n_seq_max = 1; contextParams.n_batch = 512; contextParams.n_ubatch = 128;
        contextParams.n_threads = 4; contextParams.n_threads_batch = 4; contextParams.flash_attn_type = LLAMA_FLASH_ATTN_TYPE_DISABLED;
        contextParams.abort_callback = StopCallback; contextParams.abort_callback_data = &stop;
        contextParams.embeddings = false; contextParams.offload_kqv = false; contextParams.op_offload = false;
        contextParams.no_perf = true; contextParams.samplers = nullptr; contextParams.n_samplers = 0;
        std::unique_ptr<llama_context, ContextCloser> context(llama_init_from_model(model.get(), contextParams));
        if (!context) { model.reset(); result.failure = FailureCode::RuntimeUnavailable; return result; }
        const std::uint32_t capacity = (std::min)({8192U, llama_n_ctx(context.get()), llama_n_ctx_seq(context.get())});
        std::unique_ptr<llama_sampler, SamplerCloser> sampler(llama_sampler_init_greedy());
        if (!sampler) { context.reset(); model.reset(); result.failure = FailureCode::GenerationFailed; return result; }
        RealTokenOps generationOps(vocab, context.get(), sampler.get());
        result = GenerateTokens(generationOps, promptTokens, capacity, stop);
        sampler.reset(); context.reset();
        const bool registryAfter = RegistryIsCpuOnly(); model.reset();
        const bool closeResult = file.Close();
        if (!registryAfter || !closeResult) { result.succeeded = false; result.failure = FailureCode::RuntimeUnavailable; }
        if (result.succeeded) {
            result.evidence.actual_model_bytes = kExpectedModelBytes;
            result.evidence.actual_model_sha256 = modelDigest; ParseHex(kExpectedTemplateSha, result.evidence.template_sha256.data(), 32);
            result.evidence.template_profile = 1; result.evidence.prompt_tokens = static_cast<std::uint32_t>(promptTokens.size());
            result.evidence.finish_reason = 1;
            result.evidence.requested_device = 1; result.evidence.reported_device = 1;
        }
        return result;
    } catch (...) {
        result.succeeded = false; result.failure = FailureCode::GenerationFailed; result.candidate_utf8.clear(); return result;
    }
}

} // namespace wdedit
