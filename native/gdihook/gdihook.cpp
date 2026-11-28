// rpa-gdihook-{x86,x64}.dll
//
// Injected into a target process. It hooks the GDI text APIs, so the robot learns every string the
// app paints and where, including inside windowless and owner-drawn controls that have no HWND.
//
// Phase 0 (this file): the build/link pipeline. The ExtTextOutW hook is installed and records text runs
// in-process, and runs can be watched with DebugView (OutputDebugString).
// Phase 2: more APIs (ExtTextOutA, DrawTextA/W, DrawTextExW, TextOutA/W, PolyTextOutW), map DC coordinates
// to the window (memory DCs, WindowOrgEx, mapping modes), keep a text map for each HWND, and serve it on the
// named pipe \\.\pipe\rpa-gdihook-<pid>.

#include <windows.h>
#include <MinHook.h>
#include <atomic>
#include <cstdio>

namespace {

using ExtTextOutW_t = BOOL(WINAPI*)(HDC, int, int, UINT, const RECT*, LPCWSTR, UINT, const INT*);
ExtTextOutW_t g_origExtTextOutW = nullptr;
std::atomic<bool> g_installed{false};
thread_local bool t_inHook = false;   // guard against re-entrancy (e.g. text drawn while we log)

BOOL WINAPI HookExtTextOutW(HDC dc, int x, int y, UINT options, const RECT* rc, LPCWSTR text, UINT count, const INT* dx) {
    BOOL ok = g_origExtTextOutW(dc, x, y, options, rc, text, count, dx);
    // ETO_GLYPH_INDEX means 'text' holds glyph ids, not characters. Phase 2 will map them back.
    if (!t_inHook && text && count > 0 && !(options & ETO_GLYPH_INDEX)) {
        t_inHook = true;
        HWND hwnd = WindowFromDC(dc);   // null for memory DCs; handled in Phase 2
        POINT pt{x, y};
        LPtoDP(dc, &pt, 1);
        wchar_t line[512];
        _snwprintf(line, 511, L"[rpa-gdihook] hwnd=%p (%ld,%ld) \"%.*s\"\n", static_cast<void*>(hwnd), pt.x, pt.y,
                   static_cast<int>(count < 400 ? count : 400), text);
        line[511] = 0;
        OutputDebugStringW(line);
        t_inHook = false;
    }
    return ok;
}

}  // namespace

extern "C" {

/// Interface version. The robot refuses a DLL whose version differs from what it expects.
__declspec(dllexport) int __cdecl GdiHook_Version() { return 1; }

/// Installs the hooks. Returns 0 on success, otherwise a MH_STATUS code.
__declspec(dllexport) int __cdecl GdiHook_Install() {
    if (g_installed.exchange(true)) return 0;
    MH_STATUS s = MH_Initialize();
    if (s != MH_OK && s != MH_ERROR_ALREADY_INITIALIZED) return s;
    s = MH_CreateHookApi(L"gdi32", "ExtTextOutW", reinterpret_cast<LPVOID>(&HookExtTextOutW),
                         reinterpret_cast<LPVOID*>(&g_origExtTextOutW));
    if (s != MH_OK) return s;
    return MH_EnableHook(MH_ALL_HOOKS);
}

__declspec(dllexport) int __cdecl GdiHook_Uninstall() {
    if (!g_installed.exchange(false)) return 0;
    MH_DisableHook(MH_ALL_HOOKS);
    return MH_Uninitialize();
}

}  // extern "C"

BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(inst);
    // Hooks are installed by an explicit GdiHook_Install call from the injector, never in DllMain (loader lock).
    return TRUE;
}
