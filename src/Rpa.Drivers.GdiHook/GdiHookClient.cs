using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Rpa.Drivers.Win32;

namespace Rpa.Drivers.GdiHook;

/// <summary>One text run as reported by the hook: client coordinates of window <see cref="Window"/>.</summary>
public sealed record HookRun(nint Window, int Left, int Top, int Right, int Bottom, string Text);

/// <summary>
/// Talks to native/gdihook inside a target process over \\.\pipe\rpa-gdihook-&lt;pid&gt;,
/// injecting it first if needed (native/inject, matching the target's architecture).
/// </summary>
public sealed class GdiHookClient
{
    public const int ExpectedVersion = 2;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(5);

    private readonly string _nativeDir;

    public GdiHookClient(string? nativeDir = null) => _nativeDir = nativeDir ?? NativeLocator.Find();

    public string NativeDirectory => _nativeDir;

    public bool HasBinariesFor(string arch) =>
        File.Exists(DllPath(arch)) && File.Exists(Path.Combine(_nativeDir, $"rpa-inject-{arch}.exe"));

    /// <summary>Injects the hook if the process does not answer yet. Returns true when it was injected just now.</summary>
    public bool EnsureHooked(int pid)
    {
        if (TryPing(pid, out var version))
        {
            if (version != ExpectedVersion)
                throw new InvalidOperationException($"Process {pid} has gdihook version {version} loaded; this robot expects {ExpectedVersion}. Restart the app.");
            return false;
        }

        var arch = Win32Window.ProcessArchitecture(pid)
            ?? throw new InvalidOperationException($"Cannot read the architecture of process {pid} (access denied or exited).");
        if (arch is not ("x86" or "x64"))
            throw new NotSupportedException($"gdihook supports x86 and x64 processes, not {arch}.");
        if (!HasBinariesFor(arch))
            throw new FileNotFoundException($"gdihook binaries for {arch} not found in {_nativeDir}.");

        Inject(pid, arch);

        // The pipe server starts on a new thread inside the target; give it a moment.
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < IoTimeout)
        {
            if (TryPing(pid, out _)) return true;
            Thread.Sleep(50);
        }
        throw new TimeoutException($"gdihook was injected into process {pid} but its pipe did not answer.");
    }

    public IReadOnlyList<HookRun> Snapshot(int pid)
    {
        var runs = new List<HookRun>();
        foreach (var line in Request(pid, "SNAPSHOT", untilEnd: true))
        {
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            runs.Add(new HookRun(
                (nint)Convert.ToInt64(e.GetProperty("h").GetString()!, 16),
                e.GetProperty("l").GetInt32(), e.GetProperty("t").GetInt32(),
                e.GetProperty("r").GetInt32(), e.GetProperty("b").GetInt32(),
                e.GetProperty("s").GetString() ?? string.Empty));
        }
        return runs;
    }

    public void Clear(int pid, nint hwnd) => Request(pid, $"CLEAR 0x{hwnd:X}", untilEnd: false);

    public string Stats(int pid) => Request(pid, "STATS", untilEnd: false).FirstOrDefault() ?? "";

    public bool TryPing(int pid, out int version)
    {
        version = 0;
        try
        {
            var reply = Request(pid, "PING", untilEnd: false, connectTimeoutMs: 200).FirstOrDefault() ?? "";
            var parts = reply.Split(' ');
            return parts.Length >= 2 && parts[0] == "PONG" && int.TryParse(parts[1], out version);
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string DllPath(string arch) => Path.Combine(_nativeDir, $"rpa-gdihook-{arch}.dll");

    private void Inject(int pid, string arch)
    {
        var psi = new ProcessStartInfo(Path.Combine(_nativeDir, $"rpa-inject-{arch}.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(pid.ToString());
        psi.ArgumentList.Add(DllPath(arch));
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the injector.");
        var output = p.StandardOutput.ReadToEnd().Trim();
        if (!p.WaitForExit(30_000)) { p.Kill(); throw new TimeoutException("The injector did not finish within 30 s."); }
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"Injecting gdihook into process {pid} ({arch}) failed: {output} (exit {p.ExitCode}). " +
                "Common causes: the app runs elevated and the robot does not, or security software blocks injection.");
    }

    private static List<string> Request(int pid, string command, bool untilEnd, int connectTimeoutMs = 2000)
    {
        using var pipe = new NamedPipeClientStream(".", $"rpa-gdihook-{pid}", PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(connectTimeoutMs);
        using var cts = new CancellationTokenSource(IoTimeout);
        var bytes = Encoding.UTF8.GetBytes(command + "\n");
        pipe.WriteAsync(bytes, cts.Token).AsTask().GetAwaiter().GetResult();
        pipe.Flush();

        using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var lines = new List<string>();
        while (true)
        {
            var line = reader.ReadLineAsync(cts.Token).AsTask().GetAwaiter().GetResult()
                ?? throw new IOException($"gdihook in process {pid} closed the pipe during '{command}'.");
            if (line.StartsWith("ERR", StringComparison.Ordinal)) throw new InvalidOperationException($"gdihook: {line}");
            if (!untilEnd) { lines.Add(line); return lines; }
            if (line == "END") return lines;
            lines.Add(line);
        }
    }
}

/// <summary>Finds the folder that holds rpa-gdihook-*.dll and rpa-inject-*.exe.</summary>
public static class NativeLocator
{
    public const string EnvVar = "RPA_NATIVE_DIR";

    public static string Find()
    {
        var env = Environment.GetEnvironmentVariable(EnvVar);
        if (!string.IsNullOrEmpty(env)) return env;
        var baseDir = AppContext.BaseDirectory;
        string[] candidates = [baseDir, Path.Combine(baseDir, "native"), Path.GetFullPath(Path.Combine(baseDir, "..", "native"))];
        return candidates.FirstOrDefault(d => Directory.Exists(d) && Directory.EnumerateFiles(d, "rpa-gdihook-*.dll").Any())
            ?? candidates[^1];
    }
}
