using Rpa.Core.Drivers;

namespace Rpa.Drivers.Win32;

/// <summary>
/// Classic HWND tree: every windowed control in any Win32-based app (VB6 ThunderRT6*, MFC, Delphi TWinControl, WinForms).
/// Cannot see windowless controls; the GDI hook driver covers those.
/// </summary>
public sealed class Win32Driver : IAutomationDriver
{
    public string Name => "win32";
    public int Priority => 30;

    public DriverFit Probe(nint windowHandle) =>
        Win32Window.Exists(windowHandle) ? DriverFit.Partial : DriverFit.None;

    public IUiElement? GetRoot(nint windowHandle) =>
        Win32Window.Exists(windowHandle) ? new Win32Element(windowHandle) : null;
}

internal sealed class Win32Element(nint hwnd) : IUiElement
{
    private ElementInfo? _info;

    public string Driver => "win32";

    public ElementInfo Info => _info ??= Read();

    public IEnumerable<IUiElement> Children() =>
        Win32Window.ChildWindows(hwnd).Select(h => (IUiElement)new Win32Element(h));

    /// <summary>Real mouse click at the control's center. Works for any control, including ones that ignore BM_CLICK.</summary>
    public void Click(MouseButton button = MouseButton.Left, bool doubleClick = false) =>
        Input.Click(Win32Window.Bounds(hwnd), button, doubleClick);

    /// <summary>
    /// Edit-like controls: WM_SETTEXT (no focus needed), verified by reading the text back.
    /// Anything else, or a control that rejects WM_SETTEXT: click to focus, select all, delete, then type keystrokes.
    /// Typing also fires per-key handlers (KeyPress/Change events) that some legacy apps validate in.
    /// </summary>
    public void SetText(string text)
    {
        if (Info.Role == "edit" && Win32Window.SetText(hwnd, text) && Win32Window.Text(hwnd) == text) return;
        Focus();
        Input.SelectAllAndDelete();
        Input.Type(text);
    }

    public void Focus() => Input.Click(Win32Window.Bounds(hwnd));

    public string? GetText() => Win32Window.Text(hwnd);

    private ElementInfo Read()
    {
        var cls = Win32Window.ClassName(hwnd);
        var text = Win32Window.Text(hwnd);
        return new ElementInfo
        {
            Role = Win32Roles.FromClass(cls),
            Name = text,
            ClassName = cls,
            Text = text,
            Bounds = Win32Window.Bounds(hwnd),
            WindowHandle = hwnd,
            ProcessId = Win32Window.ProcessId(hwnd),
            Extra = new Dictionary<string, string>
            {
                ["ctrlId"] = Win32Window.ControlId(hwnd).ToString(),
                ["visible"] = Win32Window.IsVisible(hwnd) ? "true" : "false",
            },
        };
    }
}

/// <summary>Maps well-known window classes to generic roles. Matching is by substring so VB6 (ThunderRT6TextBox), Delphi (TEdit) and WinForms (WindowsForms10.EDIT...) all map.</summary>
internal static class Win32Roles
{
    private static readonly (string Fragment, string Role)[] Map =
    [
        // Most specific first: "ThunderRT6OptionButton" also contains "Button".
        ("OptionButton", "radio"), ("RadioButton", "radio"), ("CheckBox", "checkbox"),
        ("TextBox", "edit"), ("EDIT", "edit"), ("TEdit", "edit"), ("TMemo", "edit"), ("RichEdit", "edit"),
        ("CommandButton", "button"), ("TButton", "button"), ("BUTTON", "button"),
        ("ComboBox", "combobox"), ("ListBox", "list"), ("SysListView32", "list"),
        ("SysTreeView32", "tree"), ("Frame", "group"), ("STATIC", "text"),
        ("MSFlexGrid", "grid"), ("Grid", "grid"),
        ("#32770", "dialog"), ("FormDC", "window"), ("Form", "window"),
    ];

    public static string FromClass(string cls)
    {
        foreach (var (fragment, role) in Map)
            if (cls.Contains(fragment, StringComparison.OrdinalIgnoreCase)) return role;
        return "pane";
    }
}
