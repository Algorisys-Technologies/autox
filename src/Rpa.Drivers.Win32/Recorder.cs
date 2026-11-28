using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Rpa.Core.Drivers;
using Rpa.Core.Runtime;
using Rpa.Core.Selectors;

namespace Rpa.Drivers.Win32;

/// <summary>
/// Records the user's clicks and typing as <see cref="RecordedEvent"/>s with selectors.
///
/// Clicks are held back: the low-level mouse hook swallows the button press, a worker picks the element
/// under the pointer while the screen is still unchanged, then replays the click. Without that, a click
/// that closes a dialog would be resolved against whatever is behind it. Keys pass through untouched and
/// are recorded as text (printable characters) or as key chords (Enter, Tab, Ctrl+S, ...).
///
/// The Pause key stops recording (<see cref="StopRequested"/>). Drags are replayed but not recorded.
/// Events in windows whose title contains "rpa studio" are ignored, so driving Studio does not record itself.
/// </summary>
public sealed partial class Recorder(ElementPicker picker, Action<string>? log = null) : IDisposable
{
    private const string IgnoredTitle = "rpa studio";
    private const int DragThreshold = 4;
    private static readonly TimeSpan FocusSettle = TimeSpan.FromMilliseconds(60);

    private readonly Action<string> _log = log ?? (_ => { });
    private readonly BlockingCollection<Raw> _queue = new();
    private readonly List<RecordedEvent> _events = [];
    private readonly Lock _eventsLock = new();
    private Thread? _hookThread, _worker;
    private uint _hookThreadId;
    private HookProc? _mouseProc, _keyProc;   // kept alive while hooked
    private Raw.Press? _pendingDown;
    private int _clicksInFlight;                       // swallowed clicks not yet replayed (hook thread ++, worker --)
    private readonly HashSet<uint> _swallowedKeys = []; // hook thread only: key-ups to swallow too

    // last click: typing into the same focused window is attributed to the clicked element
    private nint _lastClickFocus;
    private Selector? _lastClickSelector;
    private string? _lastClickName;
    private readonly Dictionary<nint, (Selector Sel, string? Name)> _focusCache = [];

    public event Action? StopRequested;

    public bool IsRecording => _hookThread is not null;

    public IReadOnlyList<RecordedEvent> Events
    {
        get { lock (_eventsLock) return _events.ToList(); }
    }

    public void Start()
    {
        if (_hookThread is not null) throw new InvalidOperationException("Already recording.");
        var ready = new ManualResetEventSlim();
        Exception? hookError = null;
        _hookThread = new Thread(() =>
        {
            _hookThreadId = GetCurrentThreadId();
            _mouseProc = MouseHook;
            _keyProc = KeyboardHook;
            var module = GetModuleHandleW(null);
            var mouse = SetWindowsHookExW(WH_MOUSE_LL, _mouseProc, module, 0);
            var keys = SetWindowsHookExW(WH_KEYBOARD_LL, _keyProc, module, 0);
            if (mouse == 0 || keys == 0) hookError = new InvalidOperationException($"SetWindowsHookEx failed ({Marshal.GetLastPInvokeError()}).");
            ready.Set();
            if (hookError is null)
                while (GetMessageW(out var msg, 0, 0, 0) > 0) DispatchMessageW(ref msg);
            if (mouse != 0) UnhookWindowsHookEx(mouse);
            if (keys != 0) UnhookWindowsHookEx(keys);
        }) { IsBackground = true, Name = "rpa-recorder-hooks" };
        _hookThread.Start();
        ready.Wait();
        if (hookError is not null) { _hookThread = null; throw hookError; }

        _worker = new Thread(Work) { IsBackground = true, Name = "rpa-recorder-worker" };
        _worker.Start();
        _log("Recording. Press Pause to stop.");
    }

    /// <summary>Stops hooking, finishes pending clicks and returns everything recorded.</summary>
    public IReadOnlyList<RecordedEvent> Stop()
    {
        if (_hookThread is null) return Events;
        PostThreadMessageW(_hookThreadId, WM_QUIT, 0, 0);
        _hookThread.Join(2000);
        _hookThread = null;
        _queue.CompleteAdding();
        _worker?.Join(10_000);
        return Events;
    }

    public void Dispose()
    {
        Stop();
        _queue.Dispose();
    }

    // ---------------------------------------------------------------- hook procs (keep fast)

    private nint MouseHook(int code, nint wParam, nint lParam)
    {
        if (code < 0) return CallNextHookEx(0, code, wParam, lParam);
        var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
        if (info.dwExtraInfo == Input.RobotInputTag) return CallNextHookEx(0, code, wParam, lParam);   // our replay

        var msg = (int)wParam;
        var button = msg switch
        {
            WM_LBUTTONDOWN or WM_LBUTTONUP => MouseButton.Left,
            WM_RBUTTONDOWN or WM_RBUTTONUP => MouseButton.Right,
            _ => (MouseButton?)null,
        };
        if (button is null) return CallNextHookEx(0, code, wParam, lParam);

        var down = msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN;
        if (down)
        {
            var root = Win32Window.RootWindowAt(info.pt.X, info.pt.Y);
            if (root == 0 || Ignored(root)) return CallNextHookEx(0, code, wParam, lParam);
            _pendingDown = new Raw.Press(info.pt.X, info.pt.Y, button.Value, info.time, root);
            return 1;   // swallow: replayed after picking
        }
        if (_pendingDown is { } d && d.Button == button)
        {
            _pendingDown = null;
            Interlocked.Increment(ref _clicksInFlight);
            _queue.TryAdd(new Raw.Click(d, info.pt.X, info.pt.Y, info.time));
            return 1;
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    private nint KeyboardHook(int code, nint wParam, nint lParam)
    {
        if (code < 0) return CallNextHookEx(0, code, wParam, lParam);
        var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
        var msg = (int)wParam;
        if (info.dwExtraInfo == Input.RobotInputTag) return CallNextHookEx(0, code, wParam, lParam);   // our replay

        if (msg is WM_KEYUP or WM_SYSKEYUP)
            return _swallowedKeys.Remove(info.vkCode) ? 1 : CallNextHookEx(0, code, wParam, lParam);
        if (msg is not (WM_KEYDOWN or WM_SYSKEYDOWN)) return CallNextHookEx(0, code, wParam, lParam);

        if (info.vkCode == VK_PAUSE)
        {
            ThreadPool.QueueUserWorkItem(_ => StopRequested?.Invoke());
            return 1;
        }
        var fg = GetForegroundWindow();
        if (fg == 0 || Ignored(fg)) return CallNextHookEx(0, code, wParam, lParam);

        var vk = (ushort)info.vkCode;
        if (vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C)
            return CallNextHookEx(0, code, wParam, lParam);   // modifier alone

        bool ctrl = Down(0x11), alt = Down(0x12), shift = Down(0x10);
        var ch = Translate(vk, info.scanCode, fg, ctrl, alt, shift);
        var altGr = ctrl && alt;   // AltGr layouts report Ctrl+Alt and still produce characters

        // While a swallowed click is waiting to be replayed, hold keys back too and let the worker replay
        // them after it. Otherwise "click a field, type at once" would type into the previous field.
        var hold = Volatile.Read(ref _clicksInFlight) > 0;

        Raw item = ch is { } c && (!ctrl && !alt || altGr) && !char.IsControl(c)
            ? new Raw.Text(c.ToString(), info.time, fg, FocusOf(fg), hold)
            : vk == 0x08 && !ctrl && !alt
                ? new Raw.Text("\b", info.time, fg, FocusOf(fg), hold)
                : KeyChord.NameOf(vk) is { } name
                    ? new Raw.Keys(string.Concat(ctrl ? "Ctrl+" : "", alt ? "Alt+" : "", shift ? "Shift+" : "", name), info.time, fg, hold)
                    : new Raw.Ignored();
        if (item is Raw.Ignored) return CallNextHookEx(0, code, wParam, lParam);   // unknown key: let it through, not recorded
        _queue.TryAdd(item);
        if (!hold) return CallNextHookEx(0, code, wParam, lParam);
        _swallowedKeys.Add(info.vkCode);
        return 1;
    }

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static char? Translate(ushort vk, uint scan, nint fg, bool ctrl, bool alt, bool shift)
    {
        var state = new byte[256];
        if (shift) state[0x10] = 0x80;
        if (ctrl) state[0x11] = 0x80;
        if (alt) state[0x12] = 0x80;
        if ((GetKeyState(0x14) & 1) != 0) state[0x14] = 1;   // Caps Lock toggled
        var layout = GetKeyboardLayout(GetWindowThreadProcessId(fg, out _));
        var buf = new char[8];
        // Flag 4: do not change the keyboard state (no dead-key side effects in the target).
        var n = ToUnicodeEx(vk, scan, state, buf, buf.Length, 4, layout);
        return n == 1 ? buf[0] : null;
    }

    private static nint FocusOf(nint fg)
    {
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        return GetGUIThreadInfo(GetWindowThreadProcessId(fg, out _), ref info) && info.hwndFocus != 0 ? info.hwndFocus : fg;
    }

    /// <summary>Studio's own window and this process are not recorded. Runs in the hook: no window messages.</summary>
    private static bool Ignored(nint hwnd)
    {
        var root = GetAncestor(hwnd, GA_ROOT);
        if (root == 0) root = hwnd;
        if (Win32Window.ProcessId(root) == Environment.ProcessId) return true;
        var buf = new char[256];
        var n = GetWindowTextW(root, buf, buf.Length);   // reads the caption without sending WM_GETTEXT
        return n > 0 && new string(buf, 0, n).Contains(IgnoredTitle, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- worker

    private void Work()
    {
        foreach (var raw in _queue.GetConsumingEnumerable())
        {
            try
            {
                switch (raw)
                {
                    case Raw.Click c: HandleClick(c); break;
                    default: HandleNext(raw); break;
                }
            }
            catch (Exception ex)
            {
                _log($"  ! {ex.Message}");
            }
        }
    }

    /// <summary>Every swallowed click is replayed exactly once, even when picking fails.</summary>
    private void HandleClick(Raw.Click c)
    {
        var replayed = false;
        try { HandleClickCore(c, ref replayed); }
        finally
        {
            if (!replayed) Replay(c, doubleClick: false);
            Interlocked.Decrement(ref _clicksInFlight);
        }
    }

    private void HandleClickCore(Raw.Click c, ref bool replayed)
    {
        var d = c.Down;
        if (Math.Abs(c.UpX - d.X) > DragThreshold || Math.Abs(c.UpY - d.Y) > DragThreshold)
        {
            ReplayDrag(c);
            replayed = true;
            _log("  drag replayed (not recorded)");
            return;
        }

        // Pick before replaying, while the screen still shows what the user clicked.
        var pick = picker.PickAt(d.X, d.Y, d.Root);

        // A second click at the same place within the double-click time makes this a double click.
        var isDouble = false;
        if (d.Button == MouseButton.Left && _queue.TryTake(out var next, (int)GetDoubleClickTime()))
        {
            if (next is Raw.Click c2 && c2.Down.Button == MouseButton.Left &&
                Math.Abs(c2.Down.X - d.X) <= DragThreshold && Math.Abs(c2.Down.Y - d.Y) <= DragThreshold &&
                c2.Down.Time - c.UpTime <= GetDoubleClickTime())
            {
                isDouble = true;
                Interlocked.Decrement(ref _clicksInFlight);   // the second click is folded into this one
            }
            else
            {
                Replay(c, doubleClick: false);
                replayed = true;
                Record(c, pick, doubleClick: false);
                if (next is Raw.Click other) HandleClick(other); else HandleNext(next);
                return;
            }
        }

        Replay(c, isDouble);
        replayed = true;
        Record(c, pick, isDouble);
    }

    /// <summary>Keys and text: replay first if the hook held them back, then record.</summary>
    private void HandleNext(Raw next)
    {
        switch (next)
        {
            case Raw.Text t:
                if (t.Held)
                {
                    if (t.Chars == "\b") Input.Key(0x08); else Input.Type(t.Chars);
                    // The focus seen when the key went down predates the held click; read it again now.
                    var fg = GetForegroundWindow();
                    t = t with { Window = fg, Focus = FocusOf(fg) };
                }
                HandleText(t);
                break;
            case Raw.Keys k:
                if (k.Held) Input.Press(KeyChord.Parse(k.Name));
                Add(new RecordedKeys(DateTime.Now, WindowOf(k.Window), k.Name));
                _log($"  keys {k.Name}");
                break;
        }
    }

    private void Record(Raw.Click c, ElementPicker.Result pick, bool doubleClick)
    {
        if (pick.Selector.Paths.Count == 0) { _log($"  click at ({c.Down.X},{c.Down.Y}): no element found, not recorded"); return; }
        var leaf = pick.Reports.FirstOrDefault(r => r.Verified);
        Add(new RecordedClick(DateTime.Now, pick.Selector, c.Down.Button, doubleClick, leaf?.Role, leaf?.Name));
        Thread.Sleep(FocusSettle);   // the replayed click moves focus asynchronously
        _lastClickFocus = FocusOf(c.Down.Root);
        _lastClickSelector = pick.Selector;
        _lastClickName = leaf?.Name;
        _log($"  {(doubleClick ? "double-click" : "click")} {leaf?.Role} \"{leaf?.Name}\" via {string.Join("/", pick.Selector.Paths.Select(p => p.Driver))}");
    }

    private void HandleText(Raw.Text t)
    {
        Selector? sel;
        string? name;
        if (_lastClickSelector is not null && t.Focus == _lastClickFocus)
        {
            (sel, name) = (_lastClickSelector, _lastClickName);
        }
        else if (_focusCache.TryGetValue(t.Focus, out var cached))
        {
            (sel, name) = cached;
        }
        else
        {
            // Focused control with its own window: pick at its center.
            var (cx, cy) = Win32Window.Bounds(t.Focus).Center;
            var pick = picker.PickAt(cx, cy, t.Window);
            sel = pick.Selector.Paths.Count > 0 ? pick.Selector : null;
            name = pick.Reports.FirstOrDefault(r => r.Verified)?.Name;
            if (sel is not null) _focusCache[t.Focus] = (sel, name);
        }
        if (sel is null) { _log($"  typed '{t.Chars}' but the focused element has no selector; not recorded"); return; }
        Add(new RecordedText(DateTime.Now, sel, t.Chars, name));
    }

    private void Add(RecordedEvent e)
    {
        lock (_eventsLock) _events.Add(e);
    }

    private static WindowMatch WindowOf(nint hwnd)
    {
        var pid = Win32Window.ProcessId(hwnd);
        return new WindowMatch
        {
            Process = Path.GetFileName(Win32Window.ProcessImagePath(pid) ?? "") is { Length: > 0 } exe ? SelectorBuilder.Literal(exe) : null,
            Class = SelectorBuilder.Literal(Win32Window.ClassName(hwnd)),
            Title = Win32Window.Text(hwnd) is { Length: > 0 } t ? SelectorBuilder.Literal(t) : null,
        };
    }

    private static void Replay(Raw.Click c, bool doubleClick) =>
        Input.Click(c.Down.X, c.Down.Y, c.Down.Button, doubleClick);

    private static void ReplayDrag(Raw.Click c) => Input.Drag(c.Down.X, c.Down.Y, c.UpX, c.UpY, c.Down.Button);

    // ---------------------------------------------------------------- raw events

    private abstract record Raw
    {
        public sealed record Press(int X, int Y, MouseButton Button, uint Time, nint Root) : Raw;
        public sealed record Click(Press Down, int UpX, int UpY, uint UpTime) : Raw;
        /// <param name="Held">Swallowed by the hook (a click was in flight); the worker replays it.</param>
        public sealed record Text(string Chars, uint Time, nint Window, nint Focus, bool Held) : Raw;
        public sealed record Keys(string Name, uint Time, nint Window, bool Held) : Raw;
        public sealed record Ignored : Raw;
    }

    // ---------------------------------------------------------------- interop

    private delegate nint HookProc(int code, nint wParam, nint lParam);

    private const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
    private const uint GA_ROOT = 2;

    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint hwnd, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetWindowTextW(nint hwnd, [Out] char[] buffer, int max);
    private const int WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205;
    private const uint WM_QUIT = 0x0012;
    private const uint VK_PAUSE = 0x13;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT { public NativeMethods.POINT pt; public uint mouseData, flags, time; public nint dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public nint dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public NativeMethods.POINT pt; public uint lPrivate; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public nint hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public NativeMethods.RECT rcCaret;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint SetWindowsHookExW(int idHook, HookProc proc, nint module, uint threadId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWindowsHookEx(nint hook);

    [LibraryImport("user32.dll")]
    private static partial nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(out MSG msg, nint hwnd, uint min, uint max);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(ref MSG msg);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostThreadMessageW(uint threadId, uint msg, nint wParam, nint lParam);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? name);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int vk);

    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int vk);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    [LibraryImport("user32.dll")]
    private static partial nint GetKeyboardLayout(uint threadId);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ToUnicodeEx(uint vk, uint scan, byte[] state, [Out] char[] buffer, int size, uint flags, nint layout);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetGUIThreadInfo(uint threadId, ref GUITHREADINFO info);

    [LibraryImport("user32.dll")]
    private static partial uint GetDoubleClickTime();
}
