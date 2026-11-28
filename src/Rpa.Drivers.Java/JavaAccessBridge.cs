using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Rpa.Drivers.Java;

/// <summary>
/// The Java Access Bridge (WindowsAccessBridge-64.dll, shipped with Java 8+). Enable it on the machine with
/// <c>jabswitch -enable</c> and restart the Java app. The bridge talks to Java VMs through window messages on the
/// thread that called Windows_run, so every call is marshalled to one dedicated thread that pumps messages.
/// </summary>
internal sealed class JavaAccessBridge : IDisposable
{
    public const string DllName = "WindowsAccessBridge-64.dll";

    private readonly BlockingCollection<Action> _work = new();
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private Exception? _startError;

    private static readonly Lazy<JavaAccessBridge?> Shared = new(() =>
    {
        if (!TryLoad()) return null;
        var b = new JavaAccessBridge();
        return b._startError is null ? b : null;
    });

    /// <summary>The bridge, or null when the DLL is not installed or does not start.</summary>
    public static JavaAccessBridge? Instance => Shared.Value;

    private JavaAccessBridge()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "rpa-java-access-bridge" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(10));
    }

    private void Loop()
    {
        try
        {
            Native.Windows_run();
            // The bridge finishes its handshake with running VMs through messages: pump for a moment first.
            var until = Environment.TickCount64 + 500;
            while (Environment.TickCount64 < until) { Pump(); Thread.Sleep(10); }
        }
        catch (Exception ex) { _startError = ex; }
        _ready.Set();
        if (_startError is not null) return;
        while (!_work.IsCompleted)
        {
            Pump();
            if (_work.TryTake(out var item, 10)) item();
        }
    }

    private static void Pump()
    {
        while (Native.PeekMessageW(out var msg, 0, 0, 0, 1 /* PM_REMOVE */))
        {
            Native.TranslateMessage(ref msg);
            Native.DispatchMessageW(ref msg);
        }
    }

    /// <summary>Runs <paramref name="call"/> on the bridge thread and waits for it.</summary>
    public T Invoke<T>(Func<T> call)
    {
        if (Environment.CurrentManagedThreadId == _thread.ManagedThreadId) return call();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            try { tcs.SetResult(call()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
    }

    public void Dispose() => _work.CompleteAdding();

    /// <summary>Looks in PATH, JAVA_HOME\bin and System32 (where jabswitch installs it).</summary>
    private static bool TryLoad()
    {
        if (!Environment.Is64BitProcess) return false;
        if (NativeLibrary.TryLoad(DllName, out _)) return true;
        foreach (var dir in new[]
        {
            Environment.GetEnvironmentVariable("JAVA_HOME") is { Length: > 0 } jh ? Path.Combine(jh, "bin") : null,
            Environment.SystemDirectory,
        })
        {
            if (dir is null) continue;
            var path = Path.Combine(dir, DllName);
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out _)) return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- native API (AccessBridgeCalls, 64-bit: JOBJECT64 = long long)

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct AccessibleContextInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 1024)] public string name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 1024)] public string description;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string role;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string role_en_US;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string states;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string states_en_US;
        public int indexInParent, childrenCount, x, y, width, height;
        public int accessibleComponent, accessibleAction, accessibleSelection, accessibleText, accessibleInterfaces;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct AccessibleActionInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string name;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct AccessibleActionsToDo
    {
        public int actionsCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public AccessibleActionInfo[] actions;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct AccessibleActions
    {
        public int actionsCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public AccessibleActionInfo[] actionInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AccessibleTextInfo { public int charCount, caretIndex, indexAtPoint; }

    internal static class Native
    {
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern void Windows_run();
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int isJavaWindow(nint hwnd);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int getAccessibleContextFromHWND(nint hwnd, out int vmId, out long ac);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern int getAccessibleContextInfo(int vmId, long ac, out AccessibleContextInfo info);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern long getAccessibleChildFromContext(int vmId, long ac, int index);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern void releaseJavaObject(int vmId, long obj);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern int getAccessibleActions(int vmId, long ac, ref AccessibleActions actions);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern int doAccessibleActions(int vmId, long ac, ref AccessibleActionsToDo todo, out int failure);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern int setTextContents(int vmId, long ac, string text);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int requestFocus(int vmId, long ac);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)] public static extern int getAccessibleTextInfo(int vmId, long at, out AccessibleTextInfo info, int x, int y);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] public static extern int getAccessibleTextRange(int vmId, long at, int start, int end, [Out] char[] text, short len);

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public int x, y; public uint priv; }

        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool PeekMessageW(out MSG msg, nint hwnd, uint min, uint max, uint remove);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll")] public static extern nint DispatchMessageW(ref MSG msg);
    }
}
