using Rpa.Core.Drivers;
using Rpa.Drivers.Win32;
using static Rpa.Drivers.Java.JavaAccessBridge;

namespace Rpa.Drivers.Java;

/// <summary>
/// Java Swing/AWT apps through the Java Access Bridge. Without the bridge (not installed or not enabled with
/// <c>jabswitch -enable</c>), the driver reports that it cannot see any window.
/// Elements hold references to objects in the Java VM. They are not released one by one; the VM frees them
/// when the app exits.
/// </summary>
public sealed class JavaDriver : IAutomationDriver
{
    public string Name => "java";
    public int Priority => 25;

    public DriverFit Probe(nint windowHandle)
    {
        var jab = Instance;
        return jab is not null && jab.Invoke(() => Native.isJavaWindow(windowHandle)) != 0 ? DriverFit.Full : DriverFit.None;
    }

    public IUiElement? GetRoot(nint windowHandle)
    {
        var jab = Instance;
        if (jab is null) return null;
        return jab.Invoke<IUiElement?>(() =>
            Native.isJavaWindow(windowHandle) != 0 && Native.getAccessibleContextFromHWND(windowHandle, out var vm, out var ac) != 0
                ? new JavaElement(jab, vm, ac, windowHandle)
                : null);
    }
}

internal sealed class JavaElement(JavaAccessBridge jab, int vm, long ac, nint hwnd) : IUiElement
{
    private ElementInfo? _info;
    private bool _hasText, _hasAction;

    public string Driver => "java";

    public ElementInfo Info => _info ??= jab.Invoke(Read);

    public IEnumerable<IUiElement> Children()
    {
        var count = jab.Invoke(() => Native.getAccessibleContextInfo(vm, ac, out var i) != 0 ? i.childrenCount : 0);
        if (count <= 0 || count > 10_000) return [];   // huge tables: use descendant selectors on visible rows instead
        return jab.Invoke(() => Enumerable.Range(0, count)
            .Select(i => Native.getAccessibleChildFromContext(vm, ac, i))
            .Where(c => c != 0)
            .Select(c => (IUiElement)new JavaElement(jab, vm, c, hwnd))
            .ToList());
    }

    public void Click(MouseButton button = MouseButton.Left, bool doubleClick = false)
    {
        _ = Info;
        if (button == MouseButton.Left && !doubleClick && _hasAction && jab.Invoke(() => DoAction("click") || DoAction("press") || DoAction("toggle")))
            return;
        Input.Click(Info.Bounds, button, doubleClick);
    }

    public void SetText(string text)
    {
        if (jab.Invoke(() => Native.setTextContents(vm, ac, text)) != 0 && GetText() == text) return;
        Focus();
        Input.SelectAllAndDelete();
        Input.Type(text);
    }

    public string? GetText()
    {
        _ = Info;
        if (!_hasText) return Info.Name;
        return jab.Invoke(() =>
        {
            if (Native.getAccessibleTextInfo(vm, ac, out var ti, 0, 0) == 0 || ti.charCount <= 0) return Info.Name;
            var len = Math.Min(ti.charCount, 32_000);
            var buf = new char[len + 1];
            return Native.getAccessibleTextRange(vm, ac, 0, len - 1, buf, (short)buf.Length) != 0 ? new string(buf).TrimEnd('\0') : Info.Name;
        });
    }

    public void Focus()
    {
        if (jab.Invoke(() => Native.requestFocus(vm, ac)) == 0) Input.Click(Info.Bounds);
    }

    private bool DoAction(string name)
    {
        var available = new AccessibleActions { actionInfo = new AccessibleActionInfo[256] };
        if (Native.getAccessibleActions(vm, ac, ref available) == 0) return false;
        if (!available.actionInfo.Take(available.actionsCount).Any(a => string.Equals(a.name, name, StringComparison.OrdinalIgnoreCase))) return false;
        var todo = new AccessibleActionsToDo { actionsCount = 1, actions = new AccessibleActionInfo[32] };
        todo.actions[0].name = name;
        return Native.doAccessibleActions(vm, ac, ref todo, out _) != 0;
    }

    private ElementInfo Read()
    {
        if (Native.getAccessibleContextInfo(vm, ac, out var i) == 0) return new ElementInfo { Role = "unknown", WindowHandle = hwnd };
        _hasText = i.accessibleText != 0;
        _hasAction = i.accessibleAction != 0;
        return new ElementInfo
        {
            Role = MapRole(i.role_en_US),
            Name = i.name,
            Text = null,
            Bounds = new Rect(i.x, i.y, i.width, i.height),
            WindowHandle = hwnd,
            ProcessId = Win32Window.ProcessId(hwnd),
            Extra = new Dictionary<string, string>
            {
                ["javaRole"] = i.role_en_US,
                ["state"] = i.states_en_US,
                ["description"] = i.description,
                ["index"] = i.indexInParent.ToString(),
            },
        };
    }

    /// <summary>Java role names to the generic roles the other drivers use.</summary>
    private static string MapRole(string role) => role switch
    {
        "push button" => "button",
        "toggle button" => "button",
        "text" or "password text" or "editbar" => "edit",
        "label" => "text",
        "check box" => "checkbox",
        "radio button" => "radio",
        "combo box" => "combobox",
        "list" => "list",
        "list item" => "listitem",
        "table" => "table",
        "tree" => "tree",
        "page tab" => "tabitem",
        "page tab list" => "tab",
        "menu bar" => "menubar",
        "menu" => "menu",
        "menu item" or "check box menu item" or "radio button menu item" => "menuitem",
        "frame" or "dialog" or "window" => "window",
        "panel" or "root pane" or "layered pane" or "viewport" or "scroll pane" or "filler" => "pane",
        "tool bar" => "toolbar",
        "status bar" => "statusbar",
        "progress bar" => "progressbar",
        "slider" => "slider",
        "spin box" => "spinner",
        "hyperlink" => "hyperlink",
        _ => role.Replace(' ', '-'),
    };
}
