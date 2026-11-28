using System.Runtime.InteropServices;
using Rpa.Core.Drivers;

namespace Rpa.Drivers.Win32;

/// <summary>
/// Real mouse and keyboard input through SendInput. Shared by every driver that needs to "physically"
/// interact with an element, e.g. windowless controls that only react to real clicks.
/// The target window must be in the foreground; <see cref="Win32Desktop.Activate"/> does that.
/// </summary>
public static partial class Input
{
    private const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020, MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;

    public const ushort VK_RETURN = 0x0D, VK_TAB = 0x09, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_DELETE = 0x2E, VK_A = 0x41;

    /// <summary>Pause between low-level events. Some legacy apps drop input that arrives too fast.</summary>
    public static TimeSpan EventDelay { get; set; } = TimeSpan.FromMilliseconds(15);

    public static void Click(int x, int y, MouseButton button = MouseButton.Left, bool doubleClick = false)
    {
        if (!SetCursorPos(x, y)) throw new InvalidOperationException($"SetCursorPos({x},{y}) failed.");
        Thread.Sleep(EventDelay);
        var (down, up) = button switch
        {
            MouseButton.Right => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            MouseButton.Middle => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        };
        for (var i = 0; i < (doubleClick ? 2 : 1); i++)
        {
            Send(Mouse(down));
            Thread.Sleep(EventDelay);
            Send(Mouse(up));
            Thread.Sleep(EventDelay);
        }
    }

    /// <summary>
    /// Click with modifier keys held (Ctrl+click, Shift+click). With <paramref name="restoreCursor"/>, the cursor
    /// returns to where it was before, so a user who has moved on is not pulled back (used by the recorder).
    /// </summary>
    public static void ClickWithModifiers(int x, int y, MouseButton button, bool doubleClick, ushort[] modifiers, bool restoreCursor)
    {
        GetCursorPos(out var before);
        foreach (var m in modifiers) Send(VirtualKey(m, false));
        try { Click(x, y, button, doubleClick); }
        finally
        {
            foreach (var m in modifiers.Reverse()) Send(VirtualKey(m, true));
            if (restoreCursor) SetCursorPos(before.X, before.Y);
        }
    }

    /// <summary>Press at one point, move, release at another.</summary>
    public static void Drag(int x1, int y1, int x2, int y2, MouseButton button = MouseButton.Left)
    {
        var (down, up) = button switch
        {
            MouseButton.Right => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            MouseButton.Middle => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        };
        SetCursorPos(x1, y1);
        Thread.Sleep(EventDelay);
        Send(Mouse(down));
        for (var i = 1; i <= 10; i++)
        {
            SetCursorPos(x1 + (x2 - x1) * i / 10, y1 + (y2 - y1) * i / 10);
            Send(Mouse(MOUSEEVENTF_MOVE));
            Thread.Sleep(EventDelay);
        }
        Send(Mouse(up));
        Thread.Sleep(EventDelay);
    }

    public static void Click(Rect bounds, MouseButton button = MouseButton.Left, bool doubleClick = false)
    {
        if (bounds.IsEmpty) throw new InvalidOperationException("Element has no on-screen bounds to click.");
        var (cx, cy) = bounds.Center;
        Click(cx, cy, button, doubleClick);
    }

    /// <summary>Types text as Unicode keystrokes, so it is independent of the keyboard layout. \n becomes Enter, \t becomes Tab.</summary>
    public static void Type(string text)
    {
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\r': continue;
                case '\n': Key(VK_RETURN); break;
                case '\t': Key(VK_TAB); break;
                default:
                    Send(Unicode(ch, false), Unicode(ch, true));
                    break;
            }
            Thread.Sleep(EventDelay);
        }
    }

    /// <summary>
    /// A zero-distance mouse move. It counts as "the last input event" for SetForegroundWindow's rules,
    /// without the side effects of a key press (a lone Alt opens the focused app's menu).
    /// </summary>
    public static void Nudge() => Send(Mouse(MOUSEEVENTF_MOVE));

    public static void Key(ushort vk) => Send(VirtualKey(vk, false), VirtualKey(vk, true));

    /// <summary>Presses modifiers, then the key, then releases in reverse order. Example: Chord(VK_CONTROL, VK_A).</summary>
    public static void Chord(params ushort[] keys)
    {
        foreach (var k in keys) { Send(VirtualKey(k, false)); Thread.Sleep(EventDelay); }
        foreach (var k in keys.Reverse()) { Send(VirtualKey(k, true)); Thread.Sleep(EventDelay); }
    }

    /// <summary>Marker in dwExtraInfo of every event the robot sends, so the recorder can tell them from the user's.</summary>
    public const nint RobotInputTag = 0x52504121;   // "RPA!"

    /// <summary>Presses one chord: modifiers down, key down/up, modifiers up.</summary>
    public static void Press(Rpa.Core.Runtime.KeyChord chord) => Chord([.. chord.Modifiers, chord.Key]);

    public static void SelectAllAndDelete()
    {
        Chord(VK_CONTROL, VK_A);
        Key(VK_DELETE);
    }

    private static void Send(params INPUT[] inputs)
    {
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
            throw new InvalidOperationException(
                $"SendInput sent {sent}/{inputs.Length} events (error {Marshal.GetLastPInvokeError()}). " +
                "Input is blocked when the desktop is locked or when the target runs elevated and the robot does not (UIPI).");
    }

    private static INPUT Mouse(uint flags) => new() { type = INPUT_MOUSE, u = new() { mi = new() { dwFlags = flags, dwExtraInfo = RobotInputTag } } };
    private static INPUT Unicode(char c, bool up) =>
        new() { type = INPUT_KEYBOARD, u = new() { ki = new() { wScan = c, dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0), dwExtraInfo = RobotInputTag } } };
    private static INPUT VirtualKey(ushort vk, bool up) =>
        new() { type = INPUT_KEYBOARD, u = new() { ki = new() { wVk = vk, dwFlags = up ? KEYEVENTF_KEYUP : 0, dwExtraInfo = RobotInputTag } } };

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion u; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public nint dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public nint dwExtraInfo; }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint SendInput(uint count, [In] INPUT[] inputs, int size);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCursorPos(int x, int y);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out NativeMethods.POINT point);
}
