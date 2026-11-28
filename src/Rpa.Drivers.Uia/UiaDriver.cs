using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA2;
using FlaUI.UIA3;
using Rpa.Core.Drivers;
using Rpa.Drivers.Win32;

namespace Rpa.Drivers.Uia;

/// <summary>
/// UI Automation through FlaUI. UIA3 is the default. UIA2 (the managed client) is kept as a
/// separate driver because it sometimes sees more inside legacy Win32/WinForms apps.
/// </summary>
public sealed class UiaDriver : IAutomationDriver, IFocusProvider, IDisposable
{
    private readonly AutomationBase _automation;

    public UiaDriver(UiaVersion version = UiaVersion.Uia3)
    {
        Version = version;
        _automation = version == UiaVersion.Uia3 ? new UIA3Automation() : new UIA2Automation();
    }

    public UiaVersion Version { get; }
    public string Name => Version == UiaVersion.Uia3 ? "uia" : "uia2";
    public int Priority => Version == UiaVersion.Uia3 ? 10 : 15;

    public DriverFit Probe(nint windowHandle)
    {
        var root = _automation.FromHandle(windowHandle);
        // A window whose UIA tree has real children is fully visible to UIA. A bare pane
        // (typical of windowless or owner-drawn UIs) is only partial.
        return root.FindAllChildren().Length > 0 ? DriverFit.Full : DriverFit.Partial;
    }

    public IUiElement? GetRoot(nint windowHandle) =>
        new UiaElement(_automation.FromHandle(windowHandle), Name);

    public (int X, int Y)? FocusedElementCenter()
    {
        try
        {
            var r = _automation.FocusedElement()?.Properties.BoundingRectangle.ValueOrDefault;
            return r is { Width: > 0, Height: > 0 } b ? (b.X + b.Width / 2, b.Y + b.Height / 2) : null;
        }
        catch { return null; }
    }

    public void Dispose() => _automation.Dispose();
}

public enum UiaVersion { Uia3, Uia2 }

internal sealed class UiaElement(AutomationElement element, string driverName) : IUiElement
{
    private ElementInfo? _info;

    public string Driver => driverName;

    public ElementInfo Info => _info ??= Read();

    public IEnumerable<IUiElement> Children() =>
        element.FindAllChildren().Select(c => (IUiElement)new UiaElement(c, driverName));

    public string? GetText()
    {
        // Value pattern for inputs, Text pattern for documents, Name for labels and static text.
        if (element.Patterns.Value.TryGetPattern(out var value)) return value.Value.ValueOrDefault;
        if (element.Patterns.Text.TryGetPattern(out var text)) return text.DocumentRange.GetText(-1);
        return element.Properties.Name.ValueOrDefault;
    }

    /// <summary>Roles where Invoke means "click". For others (list items, cells) Invoke may mean something else, so use a real click.</summary>
    private static readonly HashSet<string> InvokeRoles = ["button", "menuitem", "hyperlink", "splitbutton"];

    /// <summary>
    /// Left single click on a button-like element uses the Invoke pattern: no mouse movement, works when the element is covered.
    /// Everything else is a real click at the element's clickable point (or bounds center).
    /// </summary>
    public void Click(MouseButton button = MouseButton.Left, bool doubleClick = false)
    {
        if (button == MouseButton.Left && !doubleClick && InvokeRoles.Contains(Info.Role ?? "")
            && element.Patterns.Invoke.TryGetPattern(out var invoke))
        {
            invoke.Invoke();
            return;
        }
        if (element.TryGetClickablePoint(out var pt)) Input.Click(pt.X, pt.Y, button, doubleClick);
        else Input.Click(Info.Bounds, button, doubleClick);
    }

    /// <summary>Value pattern when writable (verified by reading back), otherwise focus, select all and type.</summary>
    public void SetText(string text)
    {
        if (element.Patterns.Value.TryGetPattern(out var value) && !value.IsReadOnly.ValueOrDefault)
        {
            value.SetValue(text);
            if (value.Value.ValueOrDefault == text) return;
        }
        Focus();
        Input.SelectAllAndDelete();
        Input.Type(text);
    }

    public void Focus()
    {
        try { element.Focus(); }
        catch { Input.Click(Info.Bounds); }
    }

    private ElementInfo Read()
    {
        var p = element.Properties;
        var r = p.BoundingRectangle.ValueOrDefault;
        return new ElementInfo
        {
            Role = p.ControlType.ValueOrDefault.ToString().ToLowerInvariant(),
            Name = p.Name.ValueOrDefault,
            ClassName = p.ClassName.ValueOrDefault,
            AutomationId = p.AutomationId.ValueOrDefault,
            Bounds = new Rect(r.X, r.Y, r.Width, r.Height),
            WindowHandle = p.NativeWindowHandle.ValueOrDefault,
            ProcessId = p.ProcessId.ValueOrDefault,
            Extra = new Dictionary<string, string>
            {
                ["framework"] = p.FrameworkId.ValueOrDefault ?? string.Empty,
            },
        };
    }
}
