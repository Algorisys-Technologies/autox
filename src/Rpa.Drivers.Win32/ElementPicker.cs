using Rpa.Core.Drivers;
using Rpa.Core.Selectors;

namespace Rpa.Drivers.Win32;

/// <summary>Builds a selector for the element at a screen point, with one verified path per driver that can see it.</summary>
public sealed class ElementPicker(DriverRegistry registry)
{
    /// <summary>Focus lookup from the first driver that offers it (UIA), for the recorder.</summary>
    public Func<(int X, int Y)?>? FocusedPoint =>
        registry.All.OfType<IFocusProvider>().FirstOrDefault() is { } f ? f.FocusedElementCenter : null;

    /// <summary>Leaf roles that mean "the driver only found a container", so a more precise driver is worth trying.</summary>
    private static readonly HashSet<string> Containers = ["pane", "window", "client", "group", "dialog"];

    public const string GdiHookDriverName = "gdihook";
    public const string VisionDriverName = "vision";
    private static readonly HashSet<string> Fallbacks = [GdiHookDriverName, VisionDriverName];

    public sealed record DriverReport(string Driver, string? Role, string? Name, Rect Bounds, bool Verified, string? Error);

    public sealed record Result(nint Window, int X, int Y, Selector Selector, IReadOnlyList<DriverReport> Reports);

    /// <summary>Point in a window's client area to screen coordinates.</summary>
    public static (int X, int Y) ClientToScreen(nint hwnd, int x, int y)
    {
        var (ox, oy) = Win32Window.ClientOrigin(hwnd);
        return (ox + x, oy + y);
    }

    /// <param name="alwaysGdiHook">Try the GDI hook even when another driver found a specific control (it injects into the app).</param>
    public Result PickAt(int x, int y, nint window = 0, bool alwaysGdiHook = false)
    {
        var hwnd = window != 0 ? window : Win32Window.RootWindowAt(x, y);
        if (hwnd == 0) throw new InvalidOperationException($"No window at ({x},{y}).");

        var reports = new List<DriverReport>();
        var paths = new List<SelectorPath>();
        var foundControl = false;

        void Try(IAutomationDriver d)
        {
            try
            {
                if (d.Probe(hwnd) == DriverFit.None) return;
                var root = d.GetRoot(hwnd);
                if (root is null) return;
                var chain = SelectorBuilder.PathAt(root, x, y);
                if (chain.Count == 0) { reports.Add(new(d.Name, null, null, Rect.Empty, false, "nothing at this point")); return; }
                var leaf = chain[^1].Info;
                var path = SelectorBuilder.Build(d.Name, root, chain);
                var ok = SelectorBuilder.Verify(root, path, chain[^1]);
                reports.Add(new(d.Name, leaf.Role, leaf.Name, leaf.Bounds, ok, ok ? null : "path did not resolve back to the element"));
                if (!ok) return;
                paths.Add(path);
                foundControl |= !Containers.Contains(leaf.Role ?? "");
            }
            catch (Exception ex)
            {
                reports.Add(new(d.Name, null, null, Rect.Empty, false, ex.Message));
            }
        }

        // Precise drivers first. Then the fallbacks, only while nothing specific was found:
        // the GDI hook (injects into the app), then OCR (slow and approximate).
        foreach (var d in registry.All.Where(d => !Fallbacks.Contains(d.Name)).OrderBy(d => d.Priority)) Try(d);
        var gdi = registry.All.FirstOrDefault(d => d.Name == GdiHookDriverName);
        if (gdi is not null && (alwaysGdiHook || !foundControl)) Try(gdi);
        var vision = registry.All.FirstOrDefault(d => d.Name == VisionDriverName);
        if (vision is not null && !foundControl) Try(vision);

        var pid = Win32Window.ProcessId(hwnd);
        var selector = new Selector
        {
            Window = new WindowMatch
            {
                Process = Path.GetFileName(Win32Window.ProcessImagePath(pid) ?? "") is { Length: > 0 } exe ? SelectorBuilder.Literal(exe) : null,
                Class = SelectorBuilder.Literal(Win32Window.ClassName(hwnd)),
                Title = Win32Window.Text(hwnd) is { Length: > 0 } t ? SelectorBuilder.Literal(t) : null,
            },
            Paths = paths,
        };
        return new Result(hwnd, x, y, selector, reports);
    }
}
