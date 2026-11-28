// rpa-gdihook-{x86,x64}.dll
//
// Injected into a target process (see native/inject). It hooks the GDI/USER text APIs, so the robot
// knows every string the app paints and where, including inside windowless and owner-drawn
// controls that have no HWND (VB6 Label, Delphi TLabel, MFC owner-drawn grids, ...).
//
// Hooked: ExtTextOutW/A, TextOutW/A          (gdi32 and gdi32full)
//         DrawTextW/A, DrawTextExW/A         (user32; fallback when nothing nested was captured)
//         BitBlt, StretchBlt                 (memory DC -> window: double buffering, AutoRedraw)
//         BeginPaint, FillRect, DeleteDC     (keep the map in sync with what is on screen)
//
// The map is served on the named pipe \\.\pipe\rpa-gdihook-<pid> with a line protocol:
//   PING            -> PONG <version> <pid> <arch>
//   SNAPSHOT        -> one JSON object per line {"h":"0x..","l":..,"t":..,"r":..,"b":..,"s":"..."}, then END
//                      (coordinates are client coordinates of window h)
//   CLEAR <hwnd>    -> OK   (forget a window's text, e.g. before forcing a repaint)
//   STATS           -> STATS surfaces=<n> runs=<n> hooks=<n>
//
// Known limits: PolyTextOut, GDI+ and DirectWrite text are not captured. Apps that draw text that
// way usually expose UIA, or need the vision driver.

#include <windows.h>
#include <MinHook.h>

#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <unordered_map>
#include <vector>

#include "textmap.hpp"

namespace {

constexpr int kVersion = 2;
#if defined(_WIN64)
constexpr const char* kArch = "x64";
#else
constexpr const char* kArch = "x86";
#endif

rpa::TextMap g_map;
std::atomic<bool> g_installed{false};
std::atomic<int> g_hookCount{0};

// Re-entrancy: ExtTextOutA calls ExtTextOutW, the gdi32 stub calls gdi32full, and our own
// measuring calls draw nothing but run on the same thread. Only the outermost text call records.
thread_local int t_textDepth = 0;
thread_local int t_drawTextDepth = 0;
thread_local int t_capturedInDrawText = 0;
thread_local bool t_internal = false;   // set while the hook itself calls GDI

struct Internal {
    Internal() { t_internal = true; }
    ~Internal() { t_internal = false; }
};

// ---------------------------------------------------------------- coordinate helpers

/// Surface and offset that turn this DC's device coordinates into surface coordinates.
struct Target {
    rpa::SurfaceKey surface = 0;
    int dx = 0, dy = 0;
    bool ok = false;
};

Target TargetOf(HDC dc) {
    Target t;
    const DWORD type = GetObjectType(dc);
    if (type == OBJ_MEMDC) {
        t.surface = rpa::MemorySurface(reinterpret_cast<std::uintptr_t>(dc));
        t.ok = true;
        return t;
    }
    HWND hwnd = WindowFromDC(dc);
    if (!hwnd) return t;   // screen, printer or metafile DC
    POINT dcOrigin{}, clientOrigin{};
    GetDCOrgEx(dc, &dcOrigin);   // screen position of device (0,0)
    ClientToScreen(hwnd, &clientOrigin);
    t.surface = rpa::WindowSurface(reinterpret_cast<std::uintptr_t>(hwnd));
    t.dx = dcOrigin.x - clientOrigin.x;
    t.dy = dcOrigin.y - clientOrigin.y;
    t.ok = true;
    return t;
}

/// Logical rectangle on dc -> surface box.
rpa::Box ToSurface(HDC dc, const Target& t, int x1, int y1, int x2, int y2) {
    POINT p[2] = {{x1, y1}, {x2, y2}};
    LPtoDP(dc, p, 2);
    return rpa::Box::normalized(p[0].x, p[0].y, p[1].x, p[1].y).offset(t.dx, t.dy);
}

// ---------------------------------------------------------------- glyph-index decoding

/// ETO_GLYPH_INDEX text (Uniscribe, some DrawText paths) holds glyph ids. Map them back to characters
/// with a per-font reverse table built from GetGlyphIndicesW over common ranges.
std::wstring DecodeGlyphs(HDC dc, const WORD* glyphs, UINT count) {
    static std::mutex mu;
    static std::unordered_map<HFONT, std::unordered_map<WORD, wchar_t>> cache;

    HFONT font = static_cast<HFONT>(GetCurrentObject(dc, OBJ_FONT));
    std::lock_guard lock(mu);
    auto it = cache.find(font);
    if (it == cache.end()) {
        if (cache.size() > 64) cache.clear();
        std::unordered_map<WORD, wchar_t> reverse;
        std::wstring chars;
        for (wchar_t c = 0x20; c < 0x250; ++c) chars.push_back(c);          // Basic Latin .. Latin Extended-B
        for (wchar_t c = 0x2010; c < 0x2050; ++c) chars.push_back(c);       // dashes, quotes, bullets
        chars.push_back(0x20AC);                                            // euro
        std::vector<WORD> idx(chars.size());
        if (GetGlyphIndicesW(dc, chars.c_str(), static_cast<int>(chars.size()), idx.data(), GGI_MARK_NONEXISTING_GLYPHS) != GDI_ERROR) {
            for (size_t i = 0; i < chars.size(); ++i)
                if (idx[i] != 0xFFFF && !reverse.contains(idx[i])) reverse[idx[i]] = chars[i];
        }
        it = cache.emplace(font, std::move(reverse)).first;
    }
    std::wstring out;
    out.reserve(count);
    for (UINT i = 0; i < count; ++i) {
        auto g = it->second.find(glyphs[i]);
        out.push_back(g == it->second.end() ? L'?' : g->second);
    }
    return out;
}

// ---------------------------------------------------------------- recording

void RecordText(HDC dc, int x, int y, UINT options, const wchar_t* text, UINT count, const INT* dx, bool glyphs) {
    if (!text || count == 0 || t_internal) return;
    Internal guard;
    Target t = TargetOf(dc);
    if (!t.ok) return;

    std::wstring s = glyphs ? DecodeGlyphs(dc, reinterpret_cast<const WORD*>(text), count) : std::wstring(text, count);

    // Width: sum of the advance array when given (more exact), otherwise measure.
    SIZE size{};
    if (glyphs) GetTextExtentPointI(dc, reinterpret_cast<WORD*>(const_cast<wchar_t*>(text)), static_cast<int>(count), &size);
    else GetTextExtentPoint32W(dc, text, static_cast<int>(count), &size);
    if (dx) {
        const int step = (options & ETO_PDY) ? 2 : 1;
        long w = 0;
        for (UINT i = 0; i < count; ++i) w += dx[i * step];
        size.cx = w;
    }

    const UINT align = GetTextAlign(dc);
    if (align & TA_UPDATECP) {
        POINT cp{};
        GetCurrentPositionEx(dc, &cp);
        x = cp.x;
        y = cp.y;
    }
    if ((align & TA_CENTER) == TA_CENTER) x -= size.cx / 2;
    else if (align & TA_RIGHT) x -= size.cx;
    if ((align & TA_BASELINE) == TA_BASELINE) {
        TEXTMETRICW tm{};
        GetTextMetricsW(dc, &tm);
        y -= tm.tmAscent;
    } else if (align & TA_BOTTOM) {
        y -= size.cy;
    }

    g_map.add(t.surface, ToSurface(dc, t, x, y, x + size.cx, y + size.cy), std::move(s));
    if (t_drawTextDepth > 0) ++t_capturedInDrawText;
}

std::wstring Widen(const char* s, int count) {
    if (!s) return {};
    if (count < 0) count = static_cast<int>(strlen(s));
    const int n = MultiByteToWideChar(CP_ACP, 0, s, count, nullptr, 0);
    std::wstring w(n, L'\0');
    MultiByteToWideChar(CP_ACP, 0, s, count, w.data(), n);
    return w;
}

/// DrawText fallback: only used when DrawText drew through a path we did not see.
void RecordDrawText(HDC dc, const std::wstring& text, const RECT* rc, UINT format) {
    if (!rc || text.empty() || t_internal || (format & DT_CALCRECT)) return;
    Internal guard;
    Target t = TargetOf(dc);
    if (!t.ok) return;
    std::wstring s;
    for (size_t i = 0; i < text.size(); ++i) {   // strip mnemonic prefixes: "&Save" -> "Save", "&&" -> "&"
        if (!(format & DT_NOPREFIX) && text[i] == L'&') {
            if (i + 1 < text.size() && text[i + 1] == L'&') { s.push_back(L'&'); ++i; }
            continue;
        }
        s.push_back(text[i]);
    }
    g_map.add(t.surface, ToSurface(dc, t, rc->left, rc->top, rc->right, rc->bottom), std::move(s));
}

void ClearArea(HDC dc, const RECT* rc) {
    if (!rc || t_internal) return;
    Internal guard;
    Target t = TargetOf(dc);
    if (t.ok) g_map.clear(t.surface, ToSurface(dc, t, rc->left, rc->top, rc->right, rc->bottom));
}

void RecordBlit(HDC dst, int x, int y, int w, int h, HDC src, int xs, int ys, int ws, int hs) {
    if (t_internal || !src || !dst) return;
    Internal guard;
    Target d = TargetOf(dst);
    if (!d.ok) return;
    Target s = TargetOf(src);
    rpa::Box dstBox = ToSurface(dst, d, x, y, x + w, y + h);   // normalized: fine for clearing
    if (!s.ok) {   // unknown source (bitmap, screen): the destination area is overwritten
        g_map.clear(d.surface, dstBox);
        return;
    }
    // Keep direction (not normalized) so a mirrored StretchBlt maps text to the mirrored place.
    auto raw = [](HDC dc, const Target& t, int x1, int y1, int x2, int y2) {
        POINT p[2] = {{x1, y1}, {x2, y2}};
        LPtoDP(dc, p, 2);
        return rpa::Box{p[0].x + t.dx, p[0].y + t.dy, p[1].x + t.dx, p[1].y + t.dy};
    };
    g_map.blit(s.surface, raw(src, s, xs, ys, xs + ws, ys + hs), d.surface, raw(dst, d, x, y, x + w, y + h));
}

// ---------------------------------------------------------------- hooks

#define DECLARE_ORIG(name, ret, ...) \
    using name##_t = ret(WINAPI*)(__VA_ARGS__); \
    name##_t o_##name = nullptr;

DECLARE_ORIG(ExtTextOutW, BOOL, HDC, int, int, UINT, const RECT*, LPCWSTR, UINT, const INT*)
DECLARE_ORIG(ExtTextOutA, BOOL, HDC, int, int, UINT, const RECT*, LPCSTR, UINT, const INT*)
DECLARE_ORIG(TextOutW, BOOL, HDC, int, int, LPCWSTR, int)
DECLARE_ORIG(TextOutA, BOOL, HDC, int, int, LPCSTR, int)
DECLARE_ORIG(DrawTextW, int, HDC, LPCWSTR, int, LPRECT, UINT)
DECLARE_ORIG(DrawTextA, int, HDC, LPCSTR, int, LPRECT, UINT)
DECLARE_ORIG(DrawTextExW, int, HDC, LPWSTR, int, LPRECT, UINT, LPDRAWTEXTPARAMS)
DECLARE_ORIG(DrawTextExA, int, HDC, LPSTR, int, LPRECT, UINT, LPDRAWTEXTPARAMS)
DECLARE_ORIG(BitBlt, BOOL, HDC, int, int, int, int, HDC, int, int, DWORD)
DECLARE_ORIG(StretchBlt, BOOL, HDC, int, int, int, int, HDC, int, int, int, int, DWORD)
DECLARE_ORIG(BeginPaint, HDC, HWND, LPPAINTSTRUCT)
DECLARE_ORIG(FillRect, int, HDC, const RECT*, HBRUSH)
DECLARE_ORIG(DeleteDC, BOOL, HDC)

// Second copies for gdi32full, which gdi32's exports forward or jump to on Windows 10+.
ExtTextOutW_t o_ExtTextOutW_full = nullptr;
ExtTextOutA_t o_ExtTextOutA_full = nullptr;

struct Depth {
    Depth() { ++t_textDepth; }
    ~Depth() { --t_textDepth; }
};

BOOL DoExtTextOutW(ExtTextOutW_t orig, HDC dc, int x, int y, UINT o, const RECT* rc, LPCWSTR s, UINT n, const INT* dx) {
    const bool outer = t_textDepth == 0;
    Depth d;
    if (outer && (o & ETO_OPAQUE) && rc) ClearArea(dc, rc);
    BOOL ok = orig(dc, x, y, o, rc, s, n, dx);
    if (ok && outer) RecordText(dc, x, y, o, s, n, dx, (o & ETO_GLYPH_INDEX) != 0);
    return ok;
}

BOOL DoExtTextOutA(ExtTextOutA_t orig, HDC dc, int x, int y, UINT o, const RECT* rc, LPCSTR s, UINT n, const INT* dx) {
    const bool outer = t_textDepth == 0;
    Depth d;
    if (outer && (o & ETO_OPAQUE) && rc) ClearArea(dc, rc);
    BOOL ok = orig(dc, x, y, o, rc, s, n, dx);
    if (ok && outer && !(o & ETO_GLYPH_INDEX)) {
        std::wstring w = Widen(s, static_cast<int>(n));
        // dx is per byte for DBCS; only trust it when the conversion is 1:1.
        RecordText(dc, x, y, o, w.c_str(), static_cast<UINT>(w.size()), w.size() == n ? dx : nullptr, false);
    }
    return ok;
}

BOOL WINAPI H_ExtTextOutW(HDC dc, int x, int y, UINT o, const RECT* rc, LPCWSTR s, UINT n, const INT* dx) { return DoExtTextOutW(o_ExtTextOutW, dc, x, y, o, rc, s, n, dx); }
BOOL WINAPI H_ExtTextOutW_full(HDC dc, int x, int y, UINT o, const RECT* rc, LPCWSTR s, UINT n, const INT* dx) { return DoExtTextOutW(o_ExtTextOutW_full, dc, x, y, o, rc, s, n, dx); }
BOOL WINAPI H_ExtTextOutA(HDC dc, int x, int y, UINT o, const RECT* rc, LPCSTR s, UINT n, const INT* dx) { return DoExtTextOutA(o_ExtTextOutA, dc, x, y, o, rc, s, n, dx); }
BOOL WINAPI H_ExtTextOutA_full(HDC dc, int x, int y, UINT o, const RECT* rc, LPCSTR s, UINT n, const INT* dx) { return DoExtTextOutA(o_ExtTextOutA_full, dc, x, y, o, rc, s, n, dx); }

BOOL WINAPI H_TextOutW(HDC dc, int x, int y, LPCWSTR s, int n) {
    const bool outer = t_textDepth == 0;
    Depth d;
    BOOL ok = o_TextOutW(dc, x, y, s, n);
    if (ok && outer && n > 0) RecordText(dc, x, y, 0, s, static_cast<UINT>(n), nullptr, false);
    return ok;
}

BOOL WINAPI H_TextOutA(HDC dc, int x, int y, LPCSTR s, int n) {
    const bool outer = t_textDepth == 0;
    Depth d;
    BOOL ok = o_TextOutA(dc, x, y, s, n);
    if (ok && outer && n > 0) {
        std::wstring w = Widen(s, n);
        RecordText(dc, x, y, 0, w.c_str(), static_cast<UINT>(w.size()), nullptr, false);
    }
    return ok;
}

template <class Call>
int DrawTextCommon(HDC dc, const std::wstring& text, LPRECT rc, UINT format, Call call) {
    if (format & DT_CALCRECT) return call();   // measuring only
    RECT before = rc ? *rc : RECT{};
    const int capturedBefore = t_capturedInDrawText;
    ++t_drawTextDepth;
    int r = call();
    --t_drawTextDepth;
    if (r != 0 && t_capturedInDrawText == capturedBefore && t_textDepth == 0) RecordDrawText(dc, text, &before, format);
    if (t_drawTextDepth == 0) t_capturedInDrawText = 0;
    return r;
}

int WINAPI H_DrawTextW(HDC dc, LPCWSTR s, int n, LPRECT rc, UINT f) {
    std::wstring w = s ? (n < 0 ? std::wstring(s) : std::wstring(s, n)) : std::wstring();
    return DrawTextCommon(dc, w, rc, f, [&] { return o_DrawTextW(dc, s, n, rc, f); });
}
int WINAPI H_DrawTextA(HDC dc, LPCSTR s, int n, LPRECT rc, UINT f) {
    return DrawTextCommon(dc, Widen(s, n), rc, f, [&] { return o_DrawTextA(dc, s, n, rc, f); });
}
int WINAPI H_DrawTextExW(HDC dc, LPWSTR s, int n, LPRECT rc, UINT f, LPDRAWTEXTPARAMS p) {
    std::wstring w = s ? (n < 0 ? std::wstring(s) : std::wstring(s, n)) : std::wstring();
    return DrawTextCommon(dc, w, rc, f, [&] { return o_DrawTextExW(dc, s, n, rc, f, p); });
}
int WINAPI H_DrawTextExA(HDC dc, LPSTR s, int n, LPRECT rc, UINT f, LPDRAWTEXTPARAMS p) {
    return DrawTextCommon(dc, Widen(s, n), rc, f, [&] { return o_DrawTextExA(dc, s, n, rc, f, p); });
}

BOOL WINAPI H_BitBlt(HDC dst, int x, int y, int w, int h, HDC src, int xs, int ys, DWORD rop) {
    BOOL ok = o_BitBlt(dst, x, y, w, h, src, xs, ys, rop);
    if (ok) RecordBlit(dst, x, y, w, h, src, xs, ys, w, h);
    return ok;
}

BOOL WINAPI H_StretchBlt(HDC dst, int x, int y, int w, int h, HDC src, int xs, int ys, int ws, int hs, DWORD rop) {
    BOOL ok = o_StretchBlt(dst, x, y, w, h, src, xs, ys, ws, hs, rop);
    if (ok) RecordBlit(dst, x, y, w, h, src, xs, ys, ws, hs);
    return ok;
}

/// The paint pass repaints rcPaint: forget the text there; whatever is still visible is drawn again.
HDC WINAPI H_BeginPaint(HWND hwnd, LPPAINTSTRUCT ps) {
    HDC dc = o_BeginPaint(hwnd, ps);
    if (dc && ps && !t_internal) {
        const RECT& r = ps->rcPaint;
        g_map.clear(rpa::WindowSurface(reinterpret_cast<std::uintptr_t>(hwnd)), {r.left, r.top, r.right, r.bottom});
    }
    return dc;
}

int WINAPI H_FillRect(HDC dc, const RECT* rc, HBRUSH br) {
    int r = o_FillRect(dc, rc, br);
    if (r) ClearArea(dc, rc);
    return r;
}

BOOL WINAPI H_DeleteDC(HDC dc) {
    if (!t_internal && GetObjectType(dc) == OBJ_MEMDC) g_map.clearAll(rpa::MemorySurface(reinterpret_cast<std::uintptr_t>(dc)));
    return o_DeleteDC(dc);
}

template <class T>
void Hook(const wchar_t* module, const char* name, T detour, T* original) {
    if (!GetModuleHandleW(module)) return;
    if (MH_CreateHookApi(module, name, reinterpret_cast<LPVOID>(detour), reinterpret_cast<LPVOID*>(original)) == MH_OK) ++g_hookCount;
}

// ---------------------------------------------------------------- pipe server

std::string Utf8(const std::wstring& w) {
    if (w.empty()) return {};
    const int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    std::string s(n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), s.data(), n, nullptr, nullptr);
    return s;
}

void JsonEscape(std::string& out, const std::string& s) {
    for (unsigned char c : s) {
        switch (c) {
            case '"': out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:
                if (c < 0x20) {
                    char buf[8];
                    std::snprintf(buf, sizeof buf, "\\u%04x", c);
                    out += buf;
                } else {
                    out.push_back(static_cast<char>(c));
                }
        }
    }
}

std::string Handle(const std::string& line) {
    char buf[160];
    if (line == "PING") {
        std::snprintf(buf, sizeof buf, "PONG %d %lu %s\n", kVersion, static_cast<unsigned long>(GetCurrentProcessId()), kArch);
        return buf;
    }
    if (line == "STATS") {
        std::snprintf(buf, sizeof buf, "STATS surfaces=%llu runs=%llu hooks=%d\n", static_cast<unsigned long long>(g_map.surfaceCount()),
                      static_cast<unsigned long long>(g_map.runCount()), g_hookCount.load());
        return buf;
    }
    if (line.rfind("CLEAR ", 0) == 0) {
        g_map.clearAll(rpa::WindowSurface(std::strtoull(line.c_str() + 6, nullptr, 16)));
        return "OK\n";
    }
    if (line == "SNAPSHOT") {
        g_map.prune([](rpa::SurfaceKey k) { return IsWindow(reinterpret_cast<HWND>(static_cast<std::uintptr_t>(k))) != FALSE; });
        std::string out;
        for (const auto& e : g_map.snapshot()) {
            std::snprintf(buf, sizeof buf, "{\"h\":\"0x%llx\",\"l\":%d,\"t\":%d,\"r\":%d,\"b\":%d,\"s\":\"",
                          static_cast<unsigned long long>(e.surface), e.run.box.l, e.run.box.t, e.run.box.r, e.run.box.b);
            out += buf;
            JsonEscape(out, Utf8(e.run.text));
            out += "\"}\n";
        }
        out += "END\n";
        return out;
    }
    return "ERR unknown command\n";
}

bool WriteAll(HANDLE pipe, const std::string& s) {
    DWORD written = 0;
    for (size_t off = 0; off < s.size(); off += written)
        if (!WriteFile(pipe, s.data() + off, static_cast<DWORD>(s.size() - off), &written, nullptr)) return false;
    return true;
}

DWORD WINAPI PipeServer(LPVOID) {
    wchar_t name[64];
    swprintf(name, 64, L"\\\\.\\pipe\\rpa-gdihook-%lu", GetCurrentProcessId());
    for (;;) {
        HANDLE pipe = CreateNamedPipeW(name, PIPE_ACCESS_DUPLEX, PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
                                       PIPE_UNLIMITED_INSTANCES, 1 << 16, 1 << 16, 0, nullptr);
        if (pipe == INVALID_HANDLE_VALUE) { Sleep(1000); continue; }
        if (ConnectNamedPipe(pipe, nullptr) || GetLastError() == ERROR_PIPE_CONNECTED) {
            std::string pending;
            char buf[512];
            DWORD read = 0;
            while (ReadFile(pipe, buf, sizeof buf, &read, nullptr) && read > 0) {
                pending.append(buf, read);
                size_t nl;
                bool ok = true;
                while (ok && (nl = pending.find('\n')) != std::string::npos) {
                    std::string line = pending.substr(0, nl);
                    if (!line.empty() && line.back() == '\r') line.pop_back();
                    pending.erase(0, nl + 1);
                    ok = WriteAll(pipe, Handle(line));
                }
                if (!ok) break;
            }
        }
        DisconnectNamedPipe(pipe);
        CloseHandle(pipe);
    }
}

}  // namespace

extern "C" {

/// Interface version. The robot refuses a DLL whose version differs from what it expects.
__declspec(dllexport) int __cdecl GdiHook_Version() { return kVersion; }

/// Installs the hooks and starts the pipe server. Idempotent. Returns 0 on success, otherwise a MH_STATUS code.
__declspec(dllexport) int __cdecl GdiHook_Install() {
    if (g_installed.exchange(true)) return 0;
    MH_STATUS s = MH_Initialize();
    if (s != MH_OK && s != MH_ERROR_ALREADY_INITIALIZED) return s;

    Hook(L"gdi32", "ExtTextOutW", &H_ExtTextOutW, &o_ExtTextOutW);
    Hook(L"gdi32", "ExtTextOutA", &H_ExtTextOutA, &o_ExtTextOutA);
    Hook(L"gdi32full", "ExtTextOutW", &H_ExtTextOutW_full, &o_ExtTextOutW_full);
    Hook(L"gdi32full", "ExtTextOutA", &H_ExtTextOutA_full, &o_ExtTextOutA_full);
    Hook(L"gdi32", "TextOutW", &H_TextOutW, &o_TextOutW);
    Hook(L"gdi32", "TextOutA", &H_TextOutA, &o_TextOutA);
    Hook(L"gdi32", "BitBlt", &H_BitBlt, &o_BitBlt);
    Hook(L"gdi32", "StretchBlt", &H_StretchBlt, &o_StretchBlt);
    Hook(L"gdi32", "DeleteDC", &H_DeleteDC, &o_DeleteDC);
    Hook(L"user32", "DrawTextW", &H_DrawTextW, &o_DrawTextW);
    Hook(L"user32", "DrawTextA", &H_DrawTextA, &o_DrawTextA);
    Hook(L"user32", "DrawTextExW", &H_DrawTextExW, &o_DrawTextExW);
    Hook(L"user32", "DrawTextExA", &H_DrawTextExA, &o_DrawTextExA);
    Hook(L"user32", "BeginPaint", &H_BeginPaint, &o_BeginPaint);
    Hook(L"user32", "FillRect", &H_FillRect, &o_FillRect);

    s = MH_EnableHook(MH_ALL_HOOKS);
    if (s != MH_OK) return s;

    if (HANDLE th = CreateThread(nullptr, 0, PipeServer, nullptr, 0, nullptr)) CloseHandle(th);
    return 0;
}

/// Thread-procedure form of GdiHook_Install, for CreateRemoteThread (stdcall with one argument on x86).
__declspec(dllexport) DWORD WINAPI GdiHook_InstallThread(LPVOID) { return static_cast<DWORD>(GdiHook_Install()); }

/// Disables the hooks. The DLL stays loaded and the pipe keeps answering (with an empty map).
__declspec(dllexport) int __cdecl GdiHook_Uninstall() {
    if (!g_installed.exchange(false)) return 0;
    MH_DisableHook(MH_ALL_HOOKS);
    return 0;
}

}  // extern "C"

BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(inst);
    // Hooks are installed by an explicit GdiHook_InstallThread call from the injector, never in DllMain (loader lock).
    return TRUE;
}
