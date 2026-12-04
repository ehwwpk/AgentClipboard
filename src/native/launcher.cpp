#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <string>

namespace fs = std::filesystem;
using HostMain = int(__cdecl*)(int, const wchar_t**, const wchar_t*, const wchar_t*, const wchar_t*);

// Existing sessions retain their loaded runtime. New processes follow the installed version pointer.
int wmain(int argc, const wchar_t** argv) {
    wchar_t location[32768];
    DWORD count = GetModuleFileNameW(nullptr, location, static_cast<DWORD>(std::size(location)));
    if (count == 0 || count >= std::size(location)) return 1;
    const fs::path bin = fs::path(location).parent_path();
    char buffer[32]{};
    HANDLE pointer = CreateFileW((bin / L"current.txt").c_str(), GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    DWORD length = 0;
    if (pointer != INVALID_HANDLE_VALUE) {
        if (!ReadFile(pointer, buffer, sizeof(buffer), &length, nullptr)) length = 0;
        CloseHandle(pointer);
    }
    std::string version(buffer, length);
    if (version.empty() || length == sizeof(buffer) || version.front() == '.' || version.back() == '.' ||
        version.find("..") != std::string::npos || version.find_first_not_of("0123456789.") != std::string::npos) {
        std::fputs("AgentClipboard has no valid installed version. Rerun the installer.\n", stderr);
        return 1;
    }
    const fs::path runtime = bin.parent_path() / fs::path(version);
    const fs::path library = runtime / L"hostfxr.dll";
    const fs::path app = runtime / L"agentclip.dll";
    HMODULE host = LoadLibraryExW(library.c_str(), nullptr,
        LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!host) {
        std::fputs("AgentClipboard could not load its installed runtime. Rerun the installer.\n", stderr);
        return 1;
    }
    HostMain run{};
    FARPROC entry = GetProcAddress(host, "hostfxr_main_startupinfo");
    static_assert(sizeof(run) == sizeof(entry));
    std::memcpy(&run, &entry, sizeof(run));
    if (!run) { std::fputs("The installed .NET host is incompatible.\n", stderr); return 1; }
    return run(argc, argv, location, runtime.c_str(), app.c_str());
}
