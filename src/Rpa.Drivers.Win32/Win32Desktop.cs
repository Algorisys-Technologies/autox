using System.Diagnostics;
using System.Runtime.InteropServices;
using Rpa.Core.Runtime;

namespace Rpa.Drivers.Win32;

/// <summary>Windows implementation of <see cref="IDesktop"/>.</summary>
public sealed partial class Win32Desktop : IDesktop
{
    private readonly Dictionary<int, string> _processNames = [];

    /// <summary>Relative launch paths resolve against this directory (the CLI sets it to the flow file's folder).</summary>
    public string BaseDirectory { get; set; } = Environment.CurrentDirectory;

    public IReadOnlyList<WindowRef> Windows() =>
        Win32Window.TopLevelWindows()
            .Select(h =>
            {
                var pid = Win32Window.ProcessId(h);
                return new WindowRef(h, Win32Window.Text(h), Win32Window.ClassName(h), ProcessName(pid), pid);
            })
            .ToList();

    public int Launch(string path, string? arguments, string? workingDirectory)
    {
        var full = Path.IsPathRooted(path) || !File.Exists(Path.Combine(BaseDirectory, path)) ? path : Path.Combine(BaseDirectory, path);
        var psi = new ProcessStartInfo(full, arguments ?? string.Empty)
        {
            UseShellExecute = true,
            WorkingDirectory = workingDirectory ?? (File.Exists(full) ? Path.GetDirectoryName(Path.GetFullPath(full))! : BaseDirectory),
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start '{path}'.");
        try { p.WaitForInputIdle(5000); } catch (InvalidOperationException) { /* console app or exited */ }
        return p.Id;
    }

    /// <summary>
    /// Restores and foregrounds the window. Windows only lets the foreground process change the
    /// foreground window, so a synthetic Alt press first unlocks SetForegroundWindow.
    /// </summary>
    public void Activate(nint windowHandle)
    {
        if (GetForegroundWindow() == windowHandle) return;
        if (IsIconic(windowHandle)) ShowWindow(windowHandle, SW_RESTORE);
        Input.Key(Input.VK_MENU);
        SetForegroundWindow(windowHandle);

        var deadline = Environment.TickCount64 + 1000;
        while (GetForegroundWindow() != windowHandle && Environment.TickCount64 < deadline) Thread.Sleep(25);
        if (GetForegroundWindow() != windowHandle)
            throw new InvalidOperationException($"Could not bring window 0x{windowHandle:X} to the foreground.");
    }

    public void Close(nint windowHandle) => PostMessage(windowHandle, WM_CLOSE, 0, 0);

    /// <summary>PNG of the whole virtual screen (all monitors). Needs an unlocked interactive desktop.</summary>
    public void Screenshot(string path)
    {
        int x = GetSystemMetrics(SM_XVIRTUALSCREEN), y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int w = GetSystemMetrics(SM_CXVIRTUALSCREEN), h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        using var bmp = new System.Drawing.Bitmap(w, h);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
            g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(w, h));
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private string ProcessName(int pid)
    {
        if (_processNames.TryGetValue(pid, out var n)) return n;
        n = Path.GetFileName(Win32Window.ProcessImagePath(pid) ?? string.Empty);
        if (n.Length > 0) _processNames[pid] = n;   // do not cache failures; access may succeed later
        return n;
    }

    private const int SW_RESTORE = 9;
    private const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);
    private const uint WM_CLOSE = 0x0010;

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint hwnd, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hwnd, int cmd);
}
