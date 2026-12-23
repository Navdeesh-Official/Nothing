#include <windows.h>
#include <strsafe.h>
#include <wchar.h>

typedef BOOL (WINAPI *IsWow64Process2Ptr)(HANDLE, USHORT *, USHORT *);

static const wchar_t *native_app(void)
{
    HMODULE kernel = GetModuleHandleW(L"kernel32.dll");
    IsWow64Process2Ptr identify = (IsWow64Process2Ptr)GetProcAddress(kernel, "IsWow64Process2");
    USHORT guest = 0, host = 0;
    if (identify && identify(GetCurrentProcess(), &guest, &host)) {
        if (host == IMAGE_FILE_MACHINE_ARM64) return L"app\\arm64\\Nothing.exe";
        if (host == IMAGE_FILE_MACHINE_AMD64) return L"app\\x64\\Nothing.exe";
        return NULL;
    }

    SYSTEM_INFO info;
    GetNativeSystemInfo(&info);
    if (info.wProcessorArchitecture == PROCESSOR_ARCHITECTURE_AMD64) return L"app\\x64\\Nothing.exe";
    if (info.wProcessorArchitecture == PROCESSOR_ARCHITECTURE_ARM64) return L"app\\arm64\\Nothing.exe";
    return NULL;
}

static INT_PTR CALLBACK error_dialog(HWND window, UINT message, WPARAM value, LPARAM data)
{
    switch (message) {
    case WM_INITDIALOG:
        SetDlgItemTextW(window, 202, (const wchar_t *)data);
        SetFocus(GetDlgItem(window, IDOK));
        return FALSE;
    case WM_CTLCOLORDLG:
        return (INT_PTR)GetStockObject(BLACK_BRUSH);
    case WM_ERASEBKGND: {
        RECT background;
        GetClientRect(window, &background);
        FillRect((HDC)value, &background, GetStockObject(BLACK_BRUSH));
        return TRUE;
    }
    case WM_CTLCOLORSTATIC:
        SetTextColor((HDC)value, RGB(255, 255, 255));
        SetBkMode((HDC)value, TRANSPARENT);
        return (INT_PTR)GetStockObject(BLACK_BRUSH);
    case WM_DRAWITEM: {
        DRAWITEMSTRUCT *item = (DRAWITEMSTRUCT *)data;
        FillRect(item->hDC, &item->rcItem, GetStockObject(WHITE_BRUSH));
        RECT text = item->rcItem;
        SetTextColor(item->hDC, RGB(0, 0, 0));
        SetBkMode(item->hDC, TRANSPARENT);
        DrawTextW(item->hDC, L"Close", -1, &text, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
        if (item->itemState & ODS_FOCUS) {
            InflateRect(&text, -2, -2);
            DrawFocusRect(item->hDC, &text);
        }
        return TRUE;
    }
    case WM_COMMAND:
        if (LOWORD(value) == IDOK || LOWORD(value) == IDCANCEL) {
            EndDialog(window, 0);
            return TRUE;
        }
        break;
    case WM_CLOSE:
        EndDialog(window, 0);
        return TRUE;
    }
    return FALSE;
}

static int show_error(const wchar_t *message)
{
    DialogBoxParamW(GetModuleHandleW(NULL), MAKEINTRESOURCEW(103), NULL, error_dialog, (LPARAM)message);
    return 1;
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR arguments, int show)
{
    UNREFERENCED_PARAMETER(instance);
    UNREFERENCED_PARAMETER(previous);
    UNREFERENCED_PARAMETER(show);
    const wchar_t *app = native_app();
    if (!app) return show_error(L"Nothing requires a 64-bit edition of Windows 10 or 11.");

    wchar_t folder[32768], executable[32768], command[32768];
    DWORD length = GetModuleFileNameW(NULL, folder, ARRAYSIZE(folder));
    if (length == 0 || length >= ARRAYSIZE(folder)) return show_error(L"Couldn't locate the Nothing folder.");
    wchar_t *filename = wcsrchr(folder, L'\\');
    if (!filename) return show_error(L"Couldn't locate the Nothing folder.");
    filename[1] = L'\0';
    if (FAILED(StringCchPrintfW(executable, ARRAYSIZE(executable), L"%ls%ls", folder, app)) ||
        FAILED(StringCchPrintfW(command, ARRAYSIZE(command), L"\"%ls\" %ls", executable, arguments)))
        return show_error(L"The Nothing folder path is too long.");

    STARTUPINFOW startup = { 0 };
    PROCESS_INFORMATION process = { 0 };
    startup.cb = sizeof(startup);
    if (!CreateProcessW(executable, command, NULL, NULL, FALSE, 0, NULL, folder, &startup, &process)) {
        wchar_t message[220];
        StringCchPrintfW(message, ARRAYSIZE(message),
            L"Couldn't start Nothing (Windows error %lu). Keep Nothing.exe and its app, engine and Models folders together.",
            GetLastError());
        return show_error(message);
    }
    AllowSetForegroundWindow(process.dwProcessId);
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    return 0;
}
