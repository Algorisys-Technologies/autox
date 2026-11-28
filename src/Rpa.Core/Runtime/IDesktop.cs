namespace Rpa.Core.Runtime;

/// <summary>Platform services the runtime needs beyond drivers. Windows implementation: Rpa.Drivers.Win32.Win32Desktop.</summary>
public interface IDesktop
{
    /// <summary>Visible top-level windows, topmost first.</summary>
    IReadOnlyList<WindowRef> Windows();

    /// <returns>Process id.</returns>
    int Launch(string path, string? arguments, string? workingDirectory);

    /// <summary>Bring the window to the foreground so real input reaches it.</summary>
    void Activate(nint windowHandle);

    /// <summary>Politely ask the window to close (WM_CLOSE).</summary>
    void Close(nint windowHandle);

    /// <summary>Presses key chords in the foreground window, in order.</summary>
    void PressKeys(IReadOnlyList<KeyChord> chords);

    /// <summary>Saves a PNG of the whole virtual screen.</summary>
    void Screenshot(string path);

    /// <summary>Types text with real keystrokes into the control that has the keyboard focus.</summary>
    void TypeText(string text) => throw new NotSupportedException("This desktop cannot type into the focused control.");

    /// <summary>Real mouse click at a point given in physical pixels from the top-left of the window's client area.</summary>
    void ClickAt(nint windowHandle, int x, int y, Drivers.MouseButton button, bool doubleClick) =>
        throw new NotSupportedException("This desktop cannot click at a point.");
}

public sealed record WindowRef(nint Handle, string Title, string ClassName, string ProcessName, int ProcessId);
