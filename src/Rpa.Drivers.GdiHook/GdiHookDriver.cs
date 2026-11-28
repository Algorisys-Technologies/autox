using Rpa.Core.Drivers;
using Rpa.Core.Text;
using Rpa.Drivers.Win32;

namespace Rpa.Drivers.GdiHook;

/// <summary>
/// Windowless and owner-drawn content in any GDI app (VB6 labels, Delphi TGraphicControl, MFC owner-drawn grids).
/// The root element is the top-level window; its children are the text lines painted inside it or any of its
/// child windows, in reading order, with screen bounds. Clicking one sends a real mouse click to its center.
///
/// The first GetRoot for a process injects native/gdihook and forces a repaint, so text drawn before
/// injection is captured. Every GetRoot takes a fresh snapshot, so selectors always see current text.
/// </summary>
public sealed class GdiHookDriver(GdiHookClient? client = null) : IAutomationDriver
{
    public const string PipeNameFormat = @"\\.\pipe\rpa-gdihook-{0}";   // {0} = target process id

    /// <summary>Wait after forcing a repaint before the first snapshot.</summary>
    public static TimeSpan RepaintSettle { get; set; } = TimeSpan.FromMilliseconds(400);

    private readonly GdiHookClient _client = client ?? new GdiHookClient();

    public string Name => "gdihook";
    public int Priority => 40;

    public GdiHookClient Client => _client;

    /// <summary>Partial for any x86/x64 window when the binaries are present. Probing never injects.</summary>
    public DriverFit Probe(nint windowHandle)
    {
        if (!Win32Window.Exists(windowHandle)) return DriverFit.None;
        var arch = Win32Window.ProcessArchitecture(Win32Window.ProcessId(windowHandle));
        return arch is not null && _client.HasBinariesFor(arch) ? DriverFit.Partial : DriverFit.None;
    }

    public IUiElement? GetRoot(nint windowHandle)
    {
        if (!Win32Window.Exists(windowHandle)) return null;
        var pid = Win32Window.ProcessId(windowHandle);
        if (_client.EnsureHooked(pid))
        {
            foreach (var w in Win32Window.TopLevelWindows().Where(w => Win32Window.ProcessId(w) == pid))
                Win32Window.Repaint(w);
            Thread.Sleep(RepaintSettle);
        }
        return new GdiWindowElement(windowHandle, pid, _client);
    }
}

internal sealed class GdiWindowElement(nint hwnd, int pid, GdiHookClient client) : IUiElement
{
    private List<GdiTextElement>? _lines;
    private ElementInfo? _info;

    public string Driver => "gdihook";

    public ElementInfo Info => _info ??= new ElementInfo
    {
        Role = "window",
        Name = Win32Window.Text(hwnd),
        ClassName = Win32Window.ClassName(hwnd),
        Bounds = Win32Window.Bounds(hwnd),
        WindowHandle = hwnd,
        ProcessId = pid,
    };

    public IEnumerable<IUiElement> Children() => Lines();

    public string? GetText() => string.Join("\n", Lines().Select(l => l.Info.Text));

    public void Click(MouseButton button = MouseButton.Left, bool doubleClick = false) => Input.Click(Info.Bounds, button, doubleClick);
    public void SetText(string text) => throw new ActionNotSupportedException(Driver, "setText on a window");
    public void Focus() => Input.Click(Info.Bounds);

    private List<GdiTextElement> Lines()
    {
        if (_lines is not null) return _lines;
        var mappings = new Dictionary<nint, ClientMapping>();
        var runs = client.Snapshot(pid)
            .Where(r => Win32Window.IsDescendant(hwnd, r.Window) && Win32Window.IsVisible(r.Window))
            .Select(r =>
            {
                if (!mappings.TryGetValue(r.Window, out var m)) mappings[r.Window] = m = Win32Window.ClientToScreenMapping(r.Window);
                var (l, t) = m.Map(r.Left, r.Top);
                var (rr, b) = m.Map(r.Right, r.Bottom);
                return new TextRun(r.Window, new Rect(l, t, rr - l, b - t), r.Text);
            });
        _lines = TextRunMerger.MergeLines(runs)
            .Select(l => (Line: l, Text: l.Text.Trim()))
            .Where(x => x.Text.Length > 0)
            .Select(x => new GdiTextElement(x.Line, x.Text, pid))
            .ToList();
        return _lines;
    }
}

/// <summary>A painted text line. It has no window of its own, so every action is real mouse/keyboard input.</summary>
internal sealed class GdiTextElement(TextRun line, string text, int pid) : IUiElement
{
    public string Driver => "gdihook";

    public ElementInfo Info { get; } = new()
    {
        Role = "text",
        Name = text,
        Text = text,
        ClassName = Win32Window.ClassName(line.Window),
        Bounds = line.Bounds,
        WindowHandle = line.Window,
        ProcessId = pid,
        Extra = new Dictionary<string, string> { ["raw"] = line.Text },
    };

    public IEnumerable<IUiElement> Children() => [];
    public string? GetText() => Info.Text;
    public void Click(MouseButton button = MouseButton.Left, bool doubleClick = false) => Input.Click(Info.Bounds, button, doubleClick);
    public void Focus() => Input.Click(Info.Bounds);

    /// <summary>Painted text boxes (custom-drawn inputs): click into them, select all and type.</summary>
    public void SetText(string value)
    {
        Focus();
        Input.SelectAllAndDelete();
        Input.Type(value);
    }
}
