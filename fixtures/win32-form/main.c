// Fixture: "customer form" as a raw Win32 app, built for x86 and x64 with mingw-w64.
//
// It deliberately mixes:
//   * windowed controls (EDIT, BUTTON): visible to the win32/uia drivers
//   * windowless "controls" painted in WM_PAINT with ExtTextOutW: labels, a fake
//     "Save" button and a small grid, glyph-index text, and a double-buffered
//     (memory DC + BitBlt) total. They have no HWND, like VB6 Label/Image/Shape
//     and owner-drawn grids. Only the GDI hook driver (or OCR) can see them.
//
// Clicking the painted "Save" button updates the painted status line.

#define UNICODE
#define _UNICODE
#include <windows.h>
#include <wchar.h>

#define ID_FIRST 101
#define ID_LAST  102
#define ID_OK    103

typedef struct { RECT rc; const wchar_t *text; } Painted;

static const Painted kLabels[] = {
    {{16, 19, 110, 37}, L"First name:"},
    {{16, 51, 110, 69}, L"Last name:"},
};
static RECT kSaveBtn = {16, 90, 106, 116};
static const wchar_t *kGrid[3][2] = {{L"INV1001", L"120.00"}, {L"INV1002", L"75.50"}, {L"INV1003", L"310.25"}};
static wchar_t g_status[256] = L"Status: ready";
static HFONT g_font;

static void DrawCell(HDC dc, RECT rc, const wchar_t *text, COLORREF bg) {
    SetBkColor(dc, bg);
    // ETO_OPAQUE fills the background; the text itself is what the hook will capture.
    ExtTextOutW(dc, rc.left + 4, rc.top + 3, ETO_OPAQUE | ETO_CLIPPED, &rc, text, (UINT)wcslen(text), NULL);
    FrameRect(dc, &rc, (HBRUSH)GetStockObject(GRAY_BRUSH));
}

static void Paint(HWND hwnd) {
    PAINTSTRUCT ps;
    HDC dc = BeginPaint(hwnd, &ps);
    HFONT old = SelectObject(dc, g_font);
    SetBkMode(dc, TRANSPARENT);

    for (int i = 0; i < (int)(sizeof kLabels / sizeof kLabels[0]); i++)
        ExtTextOutW(dc, kLabels[i].rc.left, kLabels[i].rc.top, 0, NULL, kLabels[i].text, (UINT)wcslen(kLabels[i].text), NULL);

    SetBkMode(dc, OPAQUE);
    DrawCell(dc, kSaveBtn, L"  Save", RGB(220, 230, 250));

    for (int r = 0; r < 3; r++)
        for (int c = 0; c < 2; c++) {
            RECT rc = {16 + c * 100, 130 + r * 22, 16 + (c + 1) * 100, 130 + (r + 1) * 22};
            DrawCell(dc, rc, kGrid[r][c], RGB(255, 255, 255));
        }

    // Glyph-index text: how Uniscribe-based paths draw. The hook must map glyph ids back to characters.
    {
        const wchar_t *gt = L"Glyph text: OK";
        WORD glyphs[32];
        int n = (int)wcslen(gt);
        if (GetGlyphIndicesW(dc, gt, n, glyphs, 0) != GDI_ERROR)
            ExtTextOutW(dc, 240, 135, ETO_GLYPH_INDEX, NULL, (LPCWSTR)glyphs, (UINT)n, NULL);
    }

    // Double buffering: text drawn into a memory DC, then copied to the window with BitBlt.
    {
        HDC mem = CreateCompatibleDC(dc);
        HBITMAP bmp = CreateCompatibleBitmap(dc, 260, 24);
        HGDIOBJ oldBmp = SelectObject(mem, bmp);
        HGDIOBJ oldMemFont = SelectObject(mem, g_font);
        RECT all = {0, 0, 260, 24};
        FillRect(mem, &all, (HBRUSH)GetStockObject(WHITE_BRUSH));
        SetBkMode(mem, TRANSPARENT);
        const wchar_t *bt = L"Buffered total: 505.75";
        ExtTextOutW(mem, 4, 3, 0, NULL, bt, (UINT)wcslen(bt), NULL);
        BitBlt(dc, 240, 160, 260, 24, mem, 0, 0, SRCCOPY);
        SelectObject(mem, oldMemFont);
        SelectObject(mem, oldBmp);
        DeleteObject(bmp);
        DeleteDC(mem);
    }

    SetBkMode(dc, TRANSPARENT);
    TextOutW(dc, 16, 210, g_status, (int)wcslen(g_status));   // TextOut path, also hooked

    // ANSI text drawn at the current position (TA_UPDATECP), in two calls: the hook must place the
    // second part after the first and the robot must read them as one line.
    {
        UINT oldAlign = SetTextAlign(dc, TA_UPDATECP | TA_TOP | TA_LEFT);
        MoveToEx(dc, 340, 210, NULL);
        TextOutA(dc, 0, 0, "CP text ", 8);
        TextOutA(dc, 0, 0, "continues", 9);
        SetTextAlign(dc, oldAlign);
    }

    SelectObject(dc, old);
    EndPaint(hwnd, &ps);
}

static void OnSave(HWND hwnd) {
    wchar_t first[64] = L"", last[64] = L"";
    GetDlgItemTextW(hwnd, ID_FIRST, first, 64);
    GetDlgItemTextW(hwnd, ID_LAST, last, 64);
    swprintf(g_status, 256, L"Status: saved %ls %ls", first, last);
    RECT rc = {16, 205, 500, 235};
    InvalidateRect(hwnd, &rc, TRUE);
}

static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    switch (msg) {
    case WM_CREATE: {
        HINSTANCE hi = ((CREATESTRUCTW *)lp)->hInstance;
        HWND e1 = CreateWindowExW(WS_EX_CLIENTEDGE, L"EDIT", L"", WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_AUTOHSCROLL,
                                  110, 16, 200, 22, hwnd, (HMENU)ID_FIRST, hi, NULL);
        HWND e2 = CreateWindowExW(WS_EX_CLIENTEDGE, L"EDIT", L"", WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_AUTOHSCROLL,
                                  110, 48, 200, 22, hwnd, (HMENU)ID_LAST, hi, NULL);
        HWND ok = CreateWindowExW(0, L"BUTTON", L"Clear", WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON,
                                  330, 16, 90, 26, hwnd, (HMENU)ID_OK, hi, NULL);
        SendMessageW(e1, WM_SETFONT, (WPARAM)g_font, TRUE);
        SendMessageW(e2, WM_SETFONT, (WPARAM)g_font, TRUE);
        SendMessageW(ok, WM_SETFONT, (WPARAM)g_font, TRUE);
        return 0;
    }
    case WM_COMMAND:
        if (LOWORD(wp) == ID_OK) {
            SetDlgItemTextW(hwnd, ID_FIRST, L"");
            SetDlgItemTextW(hwnd, ID_LAST, L"");
            wcscpy(g_status, L"Status: cleared");
            InvalidateRect(hwnd, NULL, TRUE);
        }
        return 0;
    case WM_LBUTTONDOWN: {
        POINT pt = {(short)LOWORD(lp), (short)HIWORD(lp)};
        if (PtInRect(&kSaveBtn, pt)) OnSave(hwnd);
        return 0;
    }
    case WM_PAINT:
        Paint(hwnd);
        return 0;
    case WM_DESTROY:
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

int WINAPI wWinMain(HINSTANCE hi, HINSTANCE prev, PWSTR cmd, int show) {
    (void)prev; (void)cmd;
    SetProcessDPIAware();
    g_font = CreateFontW(-14, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");

    WNDCLASSW wc = {0};
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hi;
    wc.hCursor = LoadCursor(NULL, IDC_ARROW);
    wc.hbrBackground = (HBRUSH)(COLOR_BTNFACE + 1);
    wc.lpszClassName = L"RpaFixtureForm";
    RegisterClassW(&wc);

    wchar_t title[64];
    swprintf(title, 64, L"RPA Fixture - Win32 (%ls)", sizeof(void *) == 8 ? L"x64" : L"x86");
    HWND hwnd = CreateWindowExW(0, wc.lpszClassName, title, WS_OVERLAPPEDWINDOW & ~WS_MAXIMIZEBOX,
                                CW_USEDEFAULT, CW_USEDEFAULT, 540, 290, NULL, NULL, hi, NULL);
    ShowWindow(hwnd, show);

    MSG m;
    while (GetMessageW(&m, NULL, 0, 0) > 0) {
        if (!IsDialogMessageW(hwnd, &m)) { TranslateMessage(&m); DispatchMessageW(&m); }
    }
    return 0;
}
