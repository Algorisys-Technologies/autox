using static Rpa.Drivers.Win32.NativeMethods;

namespace Rpa.Drivers.Win32;

/// <summary>Read-only helpers for any HWND. Shared by other drivers (UIA, GDI hook) for window matching.</summary>
/// <summary>Client (window DPI space) to physical screen: screen = origin + client * scale.</summary>
public readonly record struct ClientMapping(int OriginX, int OriginY, double Scale)
{
    public (int X, int Y) Map(int x, int y) => (OriginX + (int)Math.Round(x * Scale), OriginY + (int)Math.Round(y * Scale));
}

public static class Win32Window
{
    private const uint TextTimeoutMs = 500;

    public static IReadOnlyList<nint> TopLevelWindows(bool visibleOnly = true)
    {
        var list = new List<nint>();
        EnumWindows((h, _) =>
        {
            if (!visibleOnly || IsWindowVisible(h)) list.Add(h);
            return true;
        }, 0);
        return list;
    }

    public static IEnumerable<nint> ChildWindows(nint hwnd)
    {
        for (var c = GetWindow(hwnd, GW_CHILD); c != 0; c = GetWindow(c, GW_HWNDNEXT))
            yield return c;
    }

    public static bool Exists(nint hwnd) => IsWindow(hwnd);

    public static bool IsVisible(nint hwnd) => IsWindowVisible(hwnd);

    public static string ClassName(nint hwnd)
    {
        var buf = new char[256];
        var n = GetClassName(hwnd, buf, buf.Length);
        return n > 0 ? new string(buf, 0, n) : string.Empty;
    }

    /// <summary>
    /// Window text through WM_GETTEXT. Unlike GetWindowText, this returns the contents of edit
    /// controls owned by other processes. A timeout guards against hung apps.
    /// </summary>
    public static unsafe string Text(nint hwnd)
    {
        if (SendMessageTimeout(hwnd, WM_GETTEXTLENGTH, 0, 0, SMTO_ABORTIFHUNG, TextTimeoutMs, out var len) == 0 || len <= 0)
            return string.Empty;
        var size = (int)Math.Min(len + 1, 64 * 1024);
        var buf = new char[size];
        fixed (char* p = buf)
        {
            if (SendMessageTimeoutBuf(hwnd, WM_GETTEXT, size, p, SMTO_ABORTIFHUNG, TextTimeoutMs, out var copied) == 0)
                return string.Empty;
            return new string(buf, 0, (int)Math.Min(copied, size));
        }
    }

    /// <summary>WM_SETTEXT. The system marshals the string across processes. Returns false if the window rejected it or hung.</summary>
    public static unsafe bool SetText(nint hwnd, string text)
    {
        fixed (char* p = text)
            return SendMessageTimeoutBuf(hwnd, WM_SETTEXT, 0, p, SMTO_ABORTIFHUNG, TextTimeoutMs, out var ok) != 0 && ok != 0;
    }

    public static Rpa.Core.Drivers.Rect Bounds(nint hwnd) =>
        GetWindowRect(hwnd, out var r)
            ? new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top)
            : Rpa.Core.Drivers.Rect.Empty;

    public static int ProcessId(nint hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return (int)pid;
    }

    /// <summary>Screen position of the window's client-area origin.</summary>
    public static (int X, int Y) ClientOrigin(nint hwnd)
    {
        var p = new POINT();
        return ClientToScreen(hwnd, ref p) ? (p.X, p.Y) : (0, 0);
    }

    public static (int X, int Y) CursorPosition() => GetCursorPos(out var p) ? (p.X, p.Y) : (0, 0);

    /// <summary>Top-level window under a screen point.</summary>
    public static nint RootWindowAt(int x, int y)
    {
        var h = WindowFromPoint(new POINT { X = x, Y = y });
        return h == 0 ? 0 : GetAncestor(h, GA_ROOT);
    }

    public static bool IsDescendant(nint ancestor, nint hwnd) => ancestor == hwnd || IsChild(ancestor, hwnd);

    /// <summary>
    /// Asks the window and its children to repaint everything (frame included). Asynchronous on purpose:
    /// RDW_UPDATENOW would make the robot wait for the app's UI thread, forever if it is hung.
    /// </summary>
    public static void Repaint(nint hwnd) =>
        RedrawWindow(hwnd, 0, 0, RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_FRAME);

    /// <summary>
    /// Maps client coordinates in the window's own DPI space (what the app draws with, and what the GDI hook
    /// reports) to physical screen pixels (what the robot, which is per-monitor DPI aware, clicks with).
    /// Scale = monitor DPI / window DPI: monitor/96 for DPI-unaware apps (most VB6, Delphi and MFC apps),
    /// monitor/system for system-aware apps, 1 for per-monitor-aware apps.
    /// </summary>
    public static ClientMapping ClientToScreenMapping(nint hwnd)
    {
        var (ox, oy) = ClientOrigin(hwnd);   // physical: the robot is per-monitor aware
        var windowDpi = GetDpiForWindow(hwnd);
        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var scale = 1.0;
        if (windowDpi > 0 && monitor != 0 && GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var monitorDpi, out _) == 0 && monitorDpi > 0)
            scale = monitorDpi / (double)windowDpi;
        return new ClientMapping(ox, oy, scale);
    }

    public static int ControlId(nint hwnd) => GetDlgCtrlID(hwnd);

    public static string? ProcessImagePath(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == 0) return null;
        try
        {
            var buf = new char[1024];
            var size = buf.Length;
            return QueryFullProcessImageName(h, 0, buf, ref size) ? new string(buf, 0, size) : null;
        }
        finally { CloseHandle(h); }
    }

    /// <summary>"x86", "x64", "arm64" or null. The GDI hook needs this to pick which DLL to inject.</summary>
    public static string? ProcessArchitecture(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == 0) return null;
        try
        {
            if (!IsWow64Process2(h, out var process, out var native)) return null;
            var machine = process == 0 ? native : process;   // 0 = not running under WOW64
            return machine switch
            {
                0x014c => "x86",
                0x8664 => "x64",
                0xAA64 => "arm64",
                _ => $"0x{machine:X4}",
            };
        }
        finally { CloseHandle(h); }
    }
}
