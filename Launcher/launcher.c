// The CoreCLR CET check runs before managed code. Select an unmodified SDK
// publish here, without starting a second player or changing system policy.
#define WIN32_LEAN_AND_MEAN
#define UNICODE
#undef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#include <windows.h>
#include <shellapi.h>
#include <bcrypt.h>
#include <strsafe.h>
#include "build.h"
#define PATH_CAP 32768

static BOOL wantsCompatibility(void)
{
    if (!GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "QueueUserAPC2"))
        return TRUE;
    int count = 0;
    LPWSTR *args = CommandLineToArgvW(GetCommandLineW(), &count);
    BOOL manual = FALSE;
    if (args) {
        for (int i = 1; i < count; ++i)
            if (!lstrcmpiW(args[i], L"--compat")) manual = TRUE;
        LocalFree(args);
    }
    return manual;
}

static BOOL directory(WCHAR *path, const WCHAR *suffix)
{
    if (FAILED(StringCchCatW(path, PATH_CAP, suffix))) return FALSE;
    if (CreateDirectoryW(path, NULL)) return TRUE;
    DWORD attributes = GetFileAttributesW(path);
    return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY)
        && !(attributes & FILE_ATTRIBUTE_REPARSE_POINT);
}

// Keep this read handle through CreateProcess so the checked file cannot be
// modified or replaced between verification and launch.
static HANDLE verifiedHost(const WCHAR *path, const BYTE *expected)
{
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING,
                              FILE_FLAG_OPEN_REPARSE_POINT, NULL);
    if (file == INVALID_HANDLE_VALUE) return NULL;
    BY_HANDLE_FILE_INFORMATION info;
    BOOL valid = FALSE;
    if (GetFileInformationByHandle(file, &info) && !(info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)
        && info.nFileSizeHigh == 0 && info.nFileSizeLow == PLAYER_SIZE) {
        HANDLE mapping = CreateFileMappingW(file, NULL, PAGE_READONLY, 0, 0, NULL);
        if (mapping) {
            BYTE *data = MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, 0);
            if (data) {
                BCRYPT_ALG_HANDLE sha;
                BYTE hash[32];
                if (BCryptOpenAlgorithmProvider(&sha, BCRYPT_SHA256_ALGORITHM, NULL, 0) >= 0) {
                    valid = BCryptHash(sha, NULL, 0, data, PLAYER_SIZE, hash, sizeof hash) >= 0 &&
                            memcmp(hash, expected, sizeof hash) == 0;
                    BCryptCloseAlgorithmProvider(sha, 0);
                }
                UnmapViewOfFile(data);
            }
            CloseHandle(mapping);
        }
    }
    if (valid) return file;
    CloseHandle(file);
    return NULL;
}

static BOOL writePart(HANDLE file, WORD id)
{
    HRSRC resource = FindResourceW(NULL, MAKEINTRESOURCEW(id), RT_RCDATA);
    if (!resource) return FALSE;
    HGLOBAL loaded = LoadResource(NULL, resource);
    const void *data = loaded ? LockResource(loaded) : NULL;
    DWORD size = SizeofResource(NULL, resource), written;
    return data && WriteFile(file, data, size, &written, NULL) && written == size;
}

static HANDLE prepareHost(const WCHAR *path, BOOL compat)
{
    const BYTE *hash = compat ? compatibleHash : standardHash;
    HANDLE existing = verifiedHost(path, hash);
    if (existing) return existing;

    WCHAR temp[PATH_CAP];
    if (FAILED(StringCchPrintfW(temp, PATH_CAP, L"%s.%lu.%llu.tmp", path,
                               GetCurrentProcessId(), GetTickCount64()))) return NULL;
    HANDLE output = CreateFileW(temp, GENERIC_WRITE, 0, NULL, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
    if (output == INVALID_HANDLE_VALUE) return NULL;
    BOOL ok = writePart(output, 101) && writePart(output, compat ? 103 : 102) && writePart(output, 104);
    CloseHandle(output);
    HANDLE verified = ok ? verifiedHost(temp, hash) : NULL;
    if (verified) {
        CloseHandle(verified);
        ok = MoveFileExW(temp, path, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH);
    }
    if (!verified || !ok) DeleteFileW(temp);
    // A concurrent launch may have populated the cache first.
    return verifiedHost(path, hash);
}

// Relative overrides stay relative to the portable launcher even when it
// is invoked by a shortcut with a different working directory.
static BOOL dataPath(WCHAR *path) {
    WCHAR override[PATH_CAP] = L"Data", absolute[PATH_CAP], sidecar[PATH_CAP];
    if (FAILED(StringCchPrintfW(sidecar, PATH_CAP, L"%s\\data.path", path))) return FALSE;
    HANDLE f = CreateFileW(sidecar, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    if (f != INVALID_HANDLE_VALUE) {
        char buffer[3 * PATH_CAP];
        DWORD count;
        BOOL ok = ReadFile(f, buffer, sizeof buffer - 1, &count, NULL);
        CloseHandle(f);
        if (!ok || count >= sizeof buffer - 1) return FALSE;
        buffer[count] = 0;
        buffer[strcspn(buffer, "\r\n")] = 0;
        if (!MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, buffer, -1, override, PATH_CAP)) return FALSE;
    }
    int count = 0;
    LPWSTR *argv = CommandLineToArgvW(GetCommandLineW(), &count);
    BOOL valid = argv != NULL;
    for (int i = 1; i < count && valid; ++i) {
        if (lstrcmpiW(argv[i], L"--data-dir") == 0)
            valid = ++i < count && SUCCEEDED(StringCchCopyW(override, PATH_CAP, argv[i]));
    }
    if (argv) LocalFree(argv);
    if (!valid || !*override) return FALSE;
    if (override[1] == L':' || override[0] == L'\\') {
        if (FAILED(StringCchCopyW(absolute, PATH_CAP, override))) return FALSE;
    } else if (FAILED(StringCchPrintfW(absolute, PATH_CAP, L"%s\\%s", path, override))) return FALSE;
    DWORD len = GetFullPathNameW(absolute, PATH_CAP, path, NULL);
    if (!len || len >= PATH_CAP - 120 || path[1] != L':' || path[2] != L'\\' || len <= 3) return FALSE;
    for (WCHAR *p = path + 3; *p; ++p) {
        if (*p != L'\\') continue;
        *p = 0;
        BOOL ok = directory(path, L"");
        *p = L'\\';
        if (!ok) return FALSE;
    }
    return directory(path, L"") && SetEnvironmentVariableW(L"PURETUNE_DATA", path);
}

static int report(const WCHAR *message)
{
    if (GetEnvironmentVariableW(L"PURETUNE_SETUP_CHECK", NULL, 0)) return 1;
    MessageBoxW(NULL, message, L"PureTune", MB_OK | MB_ICONERROR);
    return 1;
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR args, int show)
{
    WCHAR entry[PATH_CAP], host[PATH_CAP];
    DWORD length = GetModuleFileNameW(NULL, entry, PATH_CAP);
    if (!length || length >= PATH_CAP || FAILED(StringCchCopyW(host, PATH_CAP, entry)))
        return report(L"安装路径过长。请将 PureTune 移至路径较短的文件夹。");
    WCHAR *name = wcsrchr(host, L'\\');
    if (!name) return report(L"无法定位 PureTune 的安装目录。");
    *name = 0;

    BOOL compat = wantsCompatibility();
    if (!dataPath(host) || !directory(host, L"\\Runtime") ||
        !SetEnvironmentVariableW(L"DOTNET_BUNDLE_EXTRACT_BASE_DIR", host) ||
        !directory(host, compat ? L"\\Compatible" : L"\\Standard") ||
        FAILED(StringCchCatW(host, PATH_CAP, L"\\PureTune.exe")) ||
        !SetEnvironmentVariableW(L"PURETUNE_LAUNCHER", entry))
        return report(L"无法准备运行目录。请将 PureTune 放到路径较短、可写的文件夹后再试。");

    HANDLE player = prepareHost(host, compat);
    if (!player)
        return report(L"无法更新或校验播放器。请先从托盘退出旧版，再检查安装目录权限和磁盘空间。");

    STARTUPINFOW startup = { .cb = sizeof(STARTUPINFOW) };
    PROCESS_INFORMATION child = {0};
    WCHAR command[32768];
    BOOL started = SUCCEEDED(StringCchCopyW(command, ARRAYSIZE(command), GetCommandLineW())) &&
        CreateProcessW(host, command, NULL, NULL, FALSE, 0, NULL, NULL, &startup, &child);
    DWORD error = GetLastError();
    CloseHandle(player);
    if (!started) {
        WCHAR message[180];
        StringCchPrintfW(message, ARRAYSIZE(message), L"播放器无法启动，Windows 错误代码 %lu。", error);
        return report(message);
    }
    CloseHandle(child.hThread);
    // Only the silent, isolated installer probe needs the managed exit code.
    if (GetEnvironmentVariableW(L"PURETUNE_SETUP_CHECK", NULL, 0) && wcsstr(GetCommandLineW(), L"--setup-check")) {
        DWORD code = 1;
        if (WaitForSingleObject(child.hProcess, 40000) == WAIT_OBJECT_0)
            GetExitCodeProcess(child.hProcess, &code);
        CloseHandle(child.hProcess);
        return (int)code;
    }
    CloseHandle(child.hProcess);
    return 0;
}
