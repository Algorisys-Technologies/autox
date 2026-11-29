using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rpa.Browser;

/// <summary>
/// A Chromium-based browser started with a DevTools port and a dedicated profile, driven through one page.
/// Clicks and typing are browser input events (Input.dispatchMouseEvent / insertText): they work headless and
/// with the window in the background, unlike OS-level input.
/// </summary>
public sealed class BrowserSession : IAsyncDisposable
{
    private readonly Process? _process;
    private readonly CdpClient _cdp;

    private BrowserSession(Process? process, CdpClient cdp) { _process = process; _cdp = cdp; }

    public static TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    public static async Task<BrowserSession> LaunchAsync(string browser, string profileDir, bool headless, CancellationToken ct)
    {
        var exe = FindBrowser(browser);
        Directory.CreateDirectory(profileDir);
        var portFile = Path.Combine(profileDir, "DevToolsActivePort");
        File.Delete(portFile);

        // Redirect the browser's output to pipes we drain. Otherwise it inherits the robot's stdout and stderr, and
        // browser processes that outlive the robot keep a caller's pipe open (a script reading our output hangs).
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
        };
        foreach (var a in new[]
        {
            "--remote-debugging-port=0", $"--user-data-dir={profileDir}", "--no-first-run", "--no-default-browser-check",
            "--disable-features=Translate,MediaRouter", "--disable-popup-blocking",
        }) psi.ArgumentList.Add(a);
        if (headless) psi.ArgumentList.Add("--headless=new");
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("RPA_BROWSER_NO_SANDBOX") == "1") psi.ArgumentList.Add("--no-sandbox");
        psi.ArgumentList.Add("about:blank");
        var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {exe}.");
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.Close();

        // Port 0: the browser picks a free port and writes it to DevToolsActivePort.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        int port = 0;
        while (port == 0)
        {
            if (process.HasExited) throw new InvalidOperationException($"{exe} exited (code {process.ExitCode}). Is another instance using the profile {profileDir}?");
            if (DateTime.UtcNow > deadline) { process.Kill(true); throw new TimeoutException("The browser did not open its DevTools port."); }
            try { if (File.Exists(portFile)) int.TryParse((await File.ReadAllLinesAsync(portFile, ct)).FirstOrDefault(), out port); }
            catch (IOException) { }
            if (port == 0) await Task.Delay(100, ct);
        }

        var cdp = await ConnectToPageAsync(port, ct);
        return new BrowserSession(process, cdp);
    }

    private static async Task<CdpClient> ConnectToPageAsync(int port, CancellationToken ct)
    {
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        for (var attempt = 0; ; attempt++)
        {
            var targets = await http.GetFromJsonAsync<JsonElement[]>("/json/list", ct) ?? [];
            var page = targets.FirstOrDefault(t => t.GetProperty("type").GetString() == "page");
            if (page.ValueKind == JsonValueKind.Object)
                return await CdpClient.ConnectAsync(new Uri(page.GetProperty("webSocketDebuggerUrl").GetString()!), ct);
            if (attempt > 50) throw new InvalidOperationException("The browser has no page to attach to.");
            await Task.Delay(100, ct);
        }
    }

    /// <summary>Edge or Chrome on Windows (standard install folders), chrome/chromium on Linux, or an explicit path. RPA_BROWSER overrides.</summary>
    public static string FindBrowser(string browser)
    {
        var env = Environment.GetEnvironmentVariable("RPA_BROWSER");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        if (File.Exists(browser)) return browser;
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates = browser.ToLowerInvariant() switch
        {
            "chrome" => [Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"), Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
                         Path.Combine(local, @"Google\Chrome\Application\chrome.exe"), "/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/chromium-browser"],
            _ => [Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"), Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe"),
                  "/usr/bin/microsoft-edge", "/usr/bin/microsoft-edge-stable"],
        };
        return candidates.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException($"Browser '{browser}' not found. Install it, pass a full path, or set RPA_BROWSER.");
    }

    // ---------------------------------------------------------------- page operations

    public async Task GotoAsync(string url, TimeSpan timeout, CancellationToken ct)
    {
        await _cdp.SendAsync("Page.navigate", new { url }, ct);
        await WaitUntilAsync("document.readyState === 'complete'", timeout, $"page load of {url}", ct);
    }

    /// <summary>Evaluates JavaScript (promises awaited) and returns the value as JSON.</summary>
    public async Task<JsonNode?> EvalAsync(string expression, CancellationToken ct)
    {
        var r = await _cdp.SendAsync("Runtime.evaluate", new { expression, returnByValue = true, awaitPromise = true, userGesture = true }, ct);
        if (r?["exceptionDetails"] is { } ex)
            throw new InvalidOperationException("JavaScript error: " + (ex["exception"]?["description"] ?? ex["text"])?.ToString());
        return r?["result"]?["value"]?.DeepClone();
    }

    public async Task ClickAsync(string css, TimeSpan timeout, CancellationToken ct)
    {
        await WaitAsync(css, "visible", timeout, ct);
        var box = await EvalAsync($$"""
            (() => { const e = document.querySelector({{Js(css)}}); e.scrollIntoView({block: 'center', inline: 'center'});
                     const r = e.getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; })()
            """, ct);
        double x = box!["x"]!.GetValue<double>(), y = box["y"]!.GetValue<double>();
        await _cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, ct);
        await _cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", clickCount = 1 }, ct);
        await _cdp.SendAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount = 1 }, ct);
    }

    public async Task TypeAsync(string css, string text, bool clearFirst, TimeSpan timeout, CancellationToken ct)
    {
        await WaitAsync(css, "visible", timeout, ct);
        await EvalAsync($$"""
            (() => { const e = document.querySelector({{Js(css)}}); e.scrollIntoView({block: 'center'}); e.focus();
                     if ({{(clearFirst ? "true" : "false")}}) {
                       if ('value' in e) { e.value = ''; e.dispatchEvent(new Event('input', { bubbles: true })); }
                       else if (e.isContentEditable) { e.textContent = ''; } } })()
            """, ct);
        await _cdp.SendAsync("Input.insertText", new { text }, ct);
        await EvalAsync($$"""document.querySelector({{Js(css)}}).dispatchEvent(new Event('change', { bubbles: true }))""", ct);
    }

    public async Task<string> GetTextAsync(string css, string? attribute, TimeSpan timeout, CancellationToken ct)
    {
        await WaitAsync(css, "present", timeout, ct);
        var expr = attribute is null
            ? $$"""(() => { const e = document.querySelector({{Js(css)}}); return ('value' in e && e.tagName !== 'BUTTON' ? e.value : e.innerText) ?? ''; })()"""
            : $$"""(() => { const e = document.querySelector({{Js(css)}}); const v = e[{{Js(attribute)}}]; return String(v ?? e.getAttribute({{Js(attribute)}}) ?? ''); })()""";
        return (await EvalAsync(expr, ct))?.ToString() ?? "";
    }

    /// <summary>visible: rendered with a size; present: in the DOM; gone: not in the DOM or not visible.</summary>
    public Task WaitAsync(string css, string state, TimeSpan timeout, CancellationToken ct)
    {
        var sel = Js(css);
        var visible = $"(e => !!e && !!(e.offsetWidth || e.offsetHeight || e.getClientRects().length) && getComputedStyle(e).visibility !== 'hidden')(document.querySelector({sel}))";
        var cond = state.ToLowerInvariant() switch
        {
            "present" => $"!!document.querySelector({sel})",
            "gone" => $"!{visible}",
            _ => visible,
        };
        return WaitUntilAsync(cond, timeout, $"'{css}' to be {state}", ct);
    }

    private async Task WaitUntilAsync(string condition, TimeSpan timeout, string what, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try { if ((await EvalAsync(condition, ct))?.GetValue<bool>() == true) return; }
            catch (InvalidOperationException) { /* page navigating */ }
            if (DateTime.UtcNow >= deadline) throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0.#}s waiting for {what}.");
            await Task.Delay(PollInterval, ct);
        }
    }

    /// <summary>JSON-quotes a string for safe use inside a script.</summary>
    private static string Js(string s) => JsonSerializer.Serialize(s);

    public async ValueTask DisposeAsync()
    {
        // Ask the browser to quit: this ends all of its processes, also ones that are not children of the one we
        // started (on Windows, msedge.exe can hand over to others). Killing the process tree is the fallback.
        try
        {
            using var quit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _cdp.SendAsync("Browser.close", null, quit.Token);
        }
        catch (Exception) { /* already gone, or not answering: fall through to the kill */ }
        await _cdp.DisposeAsync();
        if (_process is { HasExited: false })
        {
            try
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
        }
        _process?.Dispose();
    }
}
