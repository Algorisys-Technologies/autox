namespace Rpa.Core.Drivers;

/// <summary>
/// A pluggable automation technology (UIA, MSAA, Win32, GDI text hook, vision, ...).
/// The robot asks every driver to probe a window and uses them in order of fit, then priority.
/// </summary>
public interface IAutomationDriver
{
    /// <summary>Short stable id used in selectors, e.g. "uia", "win32".</summary>
    string Name { get; }

    /// <summary>Lower runs first when several drivers fit equally well.</summary>
    int Priority { get; }

    /// <summary>How well this driver can see inside the given top-level window.</summary>
    DriverFit Probe(nint windowHandle);

    /// <summary>Root element for a top-level window, or null if the driver cannot attach.</summary>
    IUiElement? GetRoot(nint windowHandle);
}

public enum DriverFit
{
    None = 0,
    /// <summary>Sees some elements (e.g. Win32 sees windowed controls but not windowless ones).</summary>
    Partial = 1,
    /// <summary>Sees the window's full element tree.</summary>
    Full = 2,
}

/// <summary>Optional capability: where the keyboard focus is, for controls without their own window.</summary>
public interface IFocusProvider
{
    /// <summary>Screen center of the focused element, or null when unknown.</summary>
    (int X, int Y)? FocusedElementCenter();
}
