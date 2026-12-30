#include "official_launch.hpp"
#include "win_util.hpp"
#include <TlHelp32.h>
#include <bcrypt.h>
#include <shellapi.h>
#include <array>
#include <iostream>
#include <vector>

namespace zml {
namespace {
namespace fs = std::filesystem;

[[noreturn]] void repair() {
    throw std::runtime_error("ZML_OFFICIAL_REPAIR: install/repair the official launcher integration.");
}
[[noreturn]] void denied() {
    throw std::runtime_error("ZML_OFFICIAL_DENIED: check launcher permissions or UAC cancellation.");
}
[[noreturn]] void busy() {
    throw std::runtime_error("ZML_OFFICIAL_BUSY: a launch is already in progress.");
}
[[noreturn]] void unavailable() {
    throw std::runtime_error("ZML_OFFICIAL_NOT_READY: select Endfield and complete login or updates in the official launcher.");
}

bool same(const fs::path& a, const fs::path& b) {
    return CompareStringOrdinal(a.c_str(), -1, b.c_str(), -1, TRUE) == CSTR_EQUAL;
}
void verify_bridge(const fs::path& root, HANDLE file) {
    wchar_t registered[128]{};
    if (GetPrivateProfileStringW(L"loader", L"bridge_sha256", L"", registered, 128,
                                  (root / L"loader.ini").c_str()) != 64) repair();
    LARGE_INTEGER size{};
    if (!GetFileSizeEx(file, &size) || size.QuadPart <= 0 || size.QuadPart > 64 * 1024 * 1024) repair();
    std::vector<UCHAR> bytes(static_cast<size_t>(size.QuadPart));
    DWORD count = 0;
    if (!ReadFile(file, bytes.data(), static_cast<DWORD>(bytes.size()), &count, nullptr)
        || count != bytes.size()) repair();
    BCRYPT_ALG_HANDLE sha{};
    if (BCryptOpenAlgorithmProvider(&sha, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0) repair();
    std::array<UCHAR, 32> digest{};
    auto status = BCryptHash(sha, nullptr, 0, bytes.data(), count, digest.data(), static_cast<ULONG>(digest.size()));
    BCryptCloseAlgorithmProvider(sha, 0);
    if (status < 0) repair();
    constexpr auto hex = L"0123456789abcdef";
    for (size_t i = 0; i < digest.size(); ++i)
        if (registered[i*2] != hex[digest[i] >> 4] || registered[i*2+1] != hex[digest[i] & 15]) repair();
}

bool belongs(DWORD pid, const fs::path& expected) {
    DWORD session{}, ours{};
    if (!ProcessIdToSessionId(pid, &session) || !ProcessIdToSessionId(GetCurrentProcessId(), &ours) || session != ours)
        return false;
    Handle process(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
    std::wstring path(32768, L'\0');
    DWORD length = static_cast<DWORD>(path.size());
    if (!process || !QueryFullProcessImageNameW(process.h, 0, path.data(), &length)) return false;
    path.resize(length);
    return same(expected, path);
}

DWORD find_bridge(const fs::path& exe) {
    Handle snapshot(CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0));
    if (!snapshot) denied();
    PROCESSENTRY32W entry{};
    entry.dwSize = sizeof(entry);
    for (BOOL ok = Process32FirstW(snapshot.h, &entry); ok; ok = Process32NextW(snapshot.h, &entry))
        if (!_wcsicmp(entry.szExeFile, L"Launcher.exe") && belongs(entry.th32ProcessID, exe))
            return entry.th32ProcessID;
    return 0;
}

void open_launcher(const fs::path& exe) {
    const auto home = exe.parent_path();
    SHELLEXECUTEINFOW start{ sizeof(start) };
    start.fMask = SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI;
    start.lpFile = exe.c_str();
    start.lpDirectory = home.c_str();
    start.nShow = SW_SHOWNORMAL;
    // Honor the standard manifest/UAC. Do not pass game, user or auth arguments.
    if (!ShellExecuteExW(&start)) denied();
}

void request(DWORD server, HANDLE pipe, const fs::path& game) {
    ULONG actual{};
    if (!GetNamedPipeServerProcessId(pipe, &actual) || actual != server) denied();
    // A single message, no caller-controlled paths or commands.
    constexpr char message[] = "ZML-OFFICIAL-1\n";
    DWORD written{};
    if (!WriteFile(pipe, message, sizeof(message)-1, &written, nullptr) || written != sizeof(message)-1)
        throw std::runtime_error("ZML_OFFICIAL_FAILED: launcher disconnected.");
    const auto deadline = GetTickCount64() + 165000;
    std::array<DWORD, 2> result{};
    for (;;) {
        DWORD available{};
        if (!PeekNamedPipe(pipe, nullptr, 0, nullptr, &available, nullptr))
            throw std::runtime_error("ZML_OFFICIAL_FAILED: launcher disconnected.");
        if (available >= sizeof(result)) break;
        if (GetTickCount64() >= deadline) unavailable();
        Sleep(125);
    }
    DWORD received{};
    if (!ReadFile(pipe, result.data(), sizeof(result), &received, nullptr) || received != sizeof(result)) denied();
    if (result[0] == 1) busy();
    if (result[0] == 2) unavailable();
    if (result[0] == 3) repair();
    if (result[0] != 0 || !result[1] || !belongs(result[1], game))
        throw std::runtime_error("ZML_OFFICIAL_FAILED: no matching game was confirmed by the launcher.");
    std::cout << "Official runtime loaded into PID " << result[1] << ".\n";
}
}

void official_launch(const fs::path& root, const fs::path& game, bool dry) {
    const auto exe = root.parent_path() / L"Launcher.exe";
    wchar_t configured[32768]{};
    if (_wcsicmp(root.filename().c_str(), L"ZML") || !fs::is_regular_file(root / L"launcher-state.json")
        || !GetPrivateProfileStringW(L"loader", L"game", L"", configured, 32768, (root / L"loader.ini").c_str())
        || !same(configured, game) || !fs::is_regular_file(exe) || !same(fs::canonical(exe), exe)) repair();
    // Pin and hold the exact entry while resolving/starting it, not an arbitrary binary
    // in the parent directory or an official update that replaced the bridge.
    Handle entry(CreateFileW(exe.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                             FILE_ATTRIBUTE_NORMAL, nullptr));
    if (!entry) repair();
    verify_bridge(root, entry.h);
    if (dry) {
        std::cout << "Official launch v1 ready.\n";
        return;
    }
    BY_HANDLE_FILE_INFORMATION file{};
    if (!GetFileInformationByHandle(entry.h, &file)) repair();
    auto lockName = L"Local\\ZML.Official.Request." + std::to_wstring(file.dwVolumeSerialNumber) + L"."
        + std::to_wstring(file.nFileIndexHigh) + L"." + std::to_wstring(file.nFileIndexLow);
    Handle mutex(CreateMutexW(nullptr, FALSE, lockName.c_str()));
    if (!mutex || GetLastError() == ERROR_ALREADY_EXISTS) busy();
    if (!find_bridge(exe)) open_launcher(exe);
    const auto deadline = GetTickCount64() + 30000;
    while (GetTickCount64() < deadline) {
        if (auto pid = find_bridge(exe)) {
            auto name = L"\\\\.\\pipe\\ZML.Official.v1." + std::to_wstring(pid);
            Handle pipe(CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
                OPEN_EXISTING, SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr));
            if (pipe) {
                if (!belongs(pid, exe)) denied();
                request(pid, pipe.h, game);
                return;
            }
            if (GetLastError() == ERROR_ACCESS_DENIED) denied();
        }
        Sleep(250);
    }
    repair();
}
}
