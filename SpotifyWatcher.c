#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <tlhelp32.h>
#include <appmodel.h>
#include <wchar.h>
#include <winver.h>

/* Only the small watcher runs at sign-in. While Spotify is open, wait on its
   process handle. Shell notifications accelerate discovery of a newly opened
   window; the occasional snapshot also covers hidden launches and shell restarts. */
static const DWORD discoveryMs = 5000;
static const DWORD restartGraceMs = 1200;
static UINT shellMessage;
static BOOL shellHint;
static DWORD currentSession;
typedef struct { TOKEN_USER user; BYTE sid[SECURITY_MAX_SID_SIZE]; } UserInfo;
static UserInfo currentUser;

static BOOL readUser(HANDLE process, UserInfo *user)
{
    HANDLE token;
    DWORD used;
    BOOL ok;
    if (!OpenProcessToken(process, TOKEN_QUERY, &token)) return FALSE;
    ok = GetTokenInformation(token, TokenUser, user, sizeof(*user), &used);
    CloseHandle(token);
    return ok;
}

typedef struct { WORD language, codepage; } Translation;

static const WCHAR *fileString(void *resource, Translation language, const WCHAR *field)
{
    WCHAR key[80];
    void *value = NULL;
    UINT length;
    if (swprintf(key, ARRAYSIZE(key), L"\\StringFileInfo\\%04x%04x\\%ls",
        language.language, language.codepage, field) < 0) return L"";
    return VerQueryValueW(resource, key, &value, &length) && length ? (const WCHAR *)value : L"";
}

/* Portable/custom classic installations can be identified by both version
   strings in the executable. Unrelated processes sharing the filename are ignored. */
static BOOL hasSpotifyVersion(const WCHAR *path)
{
    DWORD ignored, size = GetFileVersionInfoSizeW(path, &ignored);
    BYTE *resource;
    Translation *languages;
    UINT length, i;
    BOOL found = FALSE;
    if (!size || size > 1024 * 1024) return FALSE;
    resource = (BYTE *)HeapAlloc(GetProcessHeap(), 0, size);
    if (!resource) return FALSE;
    if (GetFileVersionInfoW(path, 0, size, resource) &&
        VerQueryValueW(resource, L"\\VarFileInfo\\Translation", (void **)&languages, &length)) {
        for (i = 0; i < length / sizeof(*languages); ++i) {
            const WCHAR *company = fileString(resource, languages[i], L"CompanyName");
            const WCHAR *product = fileString(resource, languages[i], L"ProductName");
            if ((_wcsicmp(product, L"Spotify") == 0 || _wcsicmp(product, L"Spotify Music") == 0) &&
                (_wcsicmp(company, L"Spotify AB") == 0 || _wcsicmp(company, L"Spotify Ltd") == 0 ||
                 _wcsicmp(company, L"Spotify Ltd.") == 0 || _wcsicmp(company, L"Spotify USA Inc.") == 0)) {
                found = TRUE;
                break;
            }
        }
    }
    HeapFree(GetProcessHeap(), 0, resource);
    return found;
}

static BOOL isSpotifyInstall(HANDLE process)
{
    static const WCHAR *const roots[] = {
        L"APPDATA", L"LOCALAPPDATA", L"ProgramFiles", L"ProgramW6432", L"ProgramFiles(x86)"
    };
    WCHAR family[256], path[32768], root[32768];
    UINT32 familySize = ARRAYSIZE(family);
    DWORD i, length = ARRAYSIZE(path);
    if (GetPackageFamilyName(process, &familySize, family) == ERROR_SUCCESS)
        return _wcsicmp(family, L"SpotifyAB.SpotifyMusic_zpdnekdrzrea0") == 0;
    if (!QueryFullProcessImageNameW(process, 0, path, &length)) return FALSE;
    for (i = 0; i < ARRAYSIZE(roots); ++i) {
        DWORD n = GetEnvironmentVariableW(roots[i], root, ARRAYSIZE(root));
        if (n && n < length && CompareStringOrdinal(path, n, root, n, TRUE) == CSTR_EQUAL &&
            _wcsicmp(path + n, L"\\Spotify\\Spotify.exe") == 0) return TRUE;
    }
    return hasSpotifyVersion(path);
}

typedef struct Candidate {
    DWORD pid, parent;
    HANDLE process;
    struct Candidate *next;
} Candidate;

typedef struct { DWORD pid; BOOL found; } WindowSearch;

static BOOL CALLBACK findAppWindow(HWND window, LPARAM context)
{
    static const WCHAR widgetClass[] = L"Chrome_WidgetWin_";
    WindowSearch *search = (WindowSearch *)context;
    WCHAR name[64];
    DWORD pid;
    GetWindowThreadProcessId(window, &pid);
    if (pid == search->pid && !GetWindow(window, GW_OWNER) && GetClassNameW(window, name, ARRAYSIZE(name)) &&
        wcsncmp(name, widgetClass, ARRAYSIZE(widgetClass) - 1) == 0) {
        search->found = TRUE;
        return FALSE;
    }
    return TRUE;
}

/* A helper can outlive the browser process. Use the process tree even when the
   app lives in the notification area. A relaunched browser with the old browser
   as parent is also eligible once it owns its app window. */
static HANDLE findMainProcess(DWORD retiredPid, BOOL *complete)
{
    HANDLE snapshot, result = NULL;
    PROCESSENTRY32W entry = {0};
    Candidate *list = NULL, *item;
    BOOL more;
    *complete = FALSE;
    snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snapshot == INVALID_HANDLE_VALUE) return NULL;
    entry.dwSize = sizeof(entry);
    for (more = Process32FirstW(snapshot, &entry); more; more = Process32NextW(snapshot, &entry)) {
        DWORD session;
        HANDLE process;
        UserInfo owner;
        if (_wcsicmp(entry.szExeFile, L"Spotify.exe") != 0 ||
            !ProcessIdToSessionId(entry.th32ProcessID, &session) || session != currentSession) continue;
        process = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, entry.th32ProcessID);
        if (!process) continue;
        if (WaitForSingleObject(process, 0) != WAIT_TIMEOUT || !readUser(process, &owner) ||
            !EqualSid(currentUser.user.User.Sid, owner.user.User.Sid) || !isSpotifyInstall(process)) {
            CloseHandle(process);
            continue;
        }
        item = (Candidate *)HeapAlloc(GetProcessHeap(), 0, sizeof(*item));
        if (!item) { CloseHandle(process); break; }
        item->pid = entry.th32ProcessID;
        item->parent = entry.th32ParentProcessID;
        item->process = process;
        item->next = list;
        list = item;
    }
    *complete = !more && GetLastError() == ERROR_NO_MORE_FILES;
    CloseHandle(snapshot);
    for (item = list; *complete && item && !result; item = item->next) {
        Candidate *parent;
        WindowSearch window;
        for (parent = list; parent && parent->pid != item->parent; parent = parent->next) {}
        if (parent) continue;
        if (retiredPid && item->parent == retiredPid) {
            window.pid = item->pid;
            window.found = FALSE;
            EnumWindows(findAppWindow, (LPARAM)&window);
            if (!window.found) continue;
        }
        result = item->process;
        item->process = NULL;
    }
    while (list) {
        item = list;
        list = list->next;
        if (item->process) CloseHandle(item->process);
        HeapFree(GetProcessHeap(), 0, item);
    }
    return result;
}

static LRESULT CALLBACK windowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam)
{
    if (message == shellMessage && wParam == HSHELL_WINDOWCREATED) shellHint = TRUE;
    return DefWindowProcW(window, message, wParam, lParam);
}

static HWND createShellListener(HINSTANCE instance)
{
    WNDCLASSW wc = {0};
    HWND window;
    wc.lpfnWndProc = windowProc;
    wc.hInstance = instance;
    wc.lpszClassName = L"SportifyLyrics.Watcher.Window";
    shellMessage = RegisterWindowMessageW(L"SHELLHOOK");
    if (!shellMessage || !RegisterClassW(&wc)) return NULL;
    window = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, wc.lpszClassName,
        L"", WS_POPUP, 0, 0, 0, 0, NULL, NULL, instance, NULL);
    if (window) RegisterShellHookWindow(window);
    return window;
}

static void launchOverlay(void)
{
    WCHAR target[32768], command[] = L"SpotifyLyrics.exe --follow";
    const WCHAR file[] = L"SpotifyLyrics.exe";
    WCHAR *name;
    DWORD length = GetModuleFileNameW(NULL, target, ARRAYSIZE(target));
    STARTUPINFOW startup = {0};
    PROCESS_INFORMATION child;
    if (!length || length >= ARRAYSIZE(target)) return;
    name = wcsrchr(target, L'\\');
    if (!name || (name + 1 - target) + ARRAYSIZE(file) > ARRAYSIZE(target)) return;
    memcpy(name + 1, file, sizeof(file));
    startup.cb = sizeof(startup);
    if (CreateProcessW(target, command, NULL, NULL, FALSE, 0, NULL, NULL, &startup, &child)) {
        CloseHandle(child.hThread);
        CloseHandle(child.hProcess);
    }
}

static void monitor(HWND window, HANDLE stop, HANDLE ended)
{
    HANDLE active = NULL, waits[2];
    DWORD retiredPid = 0;
    ULONGLONG nextScan = 0, earliestHint = 0, closeAfter = 0;
    waits[0] = stop;
    for (;;) {
        ULONGLONG now = GetTickCount64();
        DWORD timeout = INFINITE, count, result;
        if (WaitForSingleObject(stop, 0) == WAIT_OBJECT_0) break;
        if (!active && (now >= nextScan || (shellHint && now >= earliestHint))) {
            BOOL complete;
            active = findMainProcess(retiredPid, &complete);
            earliestHint = now + 350;
            nextScan = now + discoveryMs;
            if (active) {
                if (window) DeregisterShellHookWindow(window);
                if (!closeAfter) {
                    ResetEvent(ended);
                    launchOverlay();
                }
                closeAfter = 0;
            } else if (closeAfter) {
                if (complete && now >= closeAfter) {
                    SetEvent(ended);
                    closeAfter = 0;
                } else if (now < closeAfter) nextScan = closeAfter;
            }
            shellHint = FALSE;
        }
        if (!active) {
            ULONGLONG due = shellHint && earliestHint < nextScan ? earliestHint : nextScan;
            now = GetTickCount64();
            timeout = now < due ? (DWORD)(due - now) : 0;
        }
        count = active ? 2 : 1;
        waits[1] = active;
        result = MsgWaitForMultipleObjectsEx(count, waits, timeout, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
        if (result == WAIT_OBJECT_0 || result == WAIT_FAILED) break;
        if (active && result == WAIT_OBJECT_0 + 1) {
            retiredPid = GetProcessId(active);
            CloseHandle(active);
            active = NULL;
            if (window) RegisterShellHookWindow(window);
            closeAfter = GetTickCount64() + restartGraceMs;
            nextScan = closeAfter;
        } else if (result == WAIT_OBJECT_0 + count) {
            MSG message;
            while (PeekMessageW(&message, NULL, 0, 0, PM_REMOVE)) {
                if (message.message == WM_QUIT) goto done;
                DispatchMessageW(&message);
            }
            if (active) shellHint = FALSE;
        }
    }
done:
    if (active) CloseHandle(active);
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR arguments, int show)
{
    HANDLE singleton, stop, ended;
    HWND window;
    (void)previous; (void)arguments; (void)show;
    singleton = CreateMutexW(NULL, FALSE, L"Local\\SportifyLyrics.Watcher.Instance");
    if (!singleton) return 1;
    if (GetLastError() == ERROR_ALREADY_EXISTS) { CloseHandle(singleton); return 0; }
    stop = CreateEventW(NULL, TRUE, FALSE, L"Local\\SportifyLyrics.Watcher.Stop");
    ended = CreateEventW(NULL, FALSE, FALSE, L"Local\\SportifyLyrics.SpotifyEnded");
    if (stop && ended && readUser(GetCurrentProcess(), &currentUser) &&
        ProcessIdToSessionId(GetCurrentProcessId(), &currentSession)) {
        window = createShellListener(instance);
        monitor(window, stop, ended);
        if (window) { DeregisterShellHookWindow(window); DestroyWindow(window); }
    }
    if (ended) CloseHandle(ended);
    if (stop) CloseHandle(stop);
    CloseHandle(singleton);
    return 0;
}
