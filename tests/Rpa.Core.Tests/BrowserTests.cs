using Rpa.Browser;
using Rpa.Core.Drivers;
using Rpa.Core.Flows;
using Rpa.Core.Runtime;

namespace Rpa.Core.Tests;

/// <summary>
/// End-to-end against a real Chromium in headless mode. Uses RPA_BROWSER, or the Chromium in the Playwright
/// cache, and skips when neither exists.
/// </summary>
public sealed class BrowserTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rpa-browser-" + Guid.NewGuid().ToString("N"));

    public BrowserTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string? Chromium()
    {
        var env = Environment.GetEnvironmentVariable("RPA_BROWSER");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "ms-playwright");
        if (!Directory.Exists(cache)) return null;
        return Directory.GetDirectories(cache, "chromium-*").OrderDescending()
            .Select(d => Path.Combine(d, "chrome-linux64", "chrome")).FirstOrDefault(File.Exists);
    }

    private sealed class NoDesktop : IDesktop
    {
        public IReadOnlyList<WindowRef> Windows() => [];
        public int Launch(string path, string? arguments, string? workingDirectory) => 0;
        public void Activate(nint windowHandle) { }
        public void Close(nint windowHandle) { }
        public void PressKeys(IReadOnlyList<KeyChord> chords) { }
        public void Screenshot(string path) { }
    }

    [Fact]
    public async Task Fills_a_form_clicks_and_reads_back()
    {
        var chrome = Chromium();
        if (chrome is null) Assert.Skip("No Chromium found (set RPA_BROWSER).");

        File.WriteAllText(Path.Combine(_dir, "form.html"), """
            <!doctype html><title>Form</title>
            <input id="first" value="old"><input id="last">
            <button id="save" onclick="setTimeout(() => {
              document.querySelector('#status').textContent = 'Saved ' + first.value + ' ' + last.value;
              document.querySelector('#status').style.display = 'block'; }, 300)">Save</button>
            <div id="status" style="display:none"></div>
            <a id="link" href="https://example.invalid/x">x</a>
            """);
        var url = new Uri(Path.Combine(_dir, "form.html")).AbsoluteUri;
        var flow = Flow.FromJson($$"""
            { "name": "t", "variables": { "first": "Ada \"Countess\"", "url": "{{url}}" }, "steps": [
              { "type": "browserOpen", "browser": "{{chrome.Replace("\\", "\\\\")}}", "url": "${url}", "headless": true,
                "profile": "profile", "timeout": "00:00:30" },
              { "type": "browserType", "css": "#first", "text": "${first}" },
              { "type": "browserType", "css": "#last", "text": "Lovelace" },
              { "type": "browserClick", "css": "#save" },
              { "type": "browserWait", "css": "#status" },
              { "type": "browserGetText", "css": "#status", "into": "status" },
              { "type": "browserGetText", "css": "#link", "attribute": "href", "into": "href" },
              { "type": "browserEval", "script": "({ n: document.querySelectorAll('input').length, title: document.title })", "into": "info" },
              { "type": "browserClose" }
            ] }
            """);
        var desktop = new NoDesktop();
        await using var browser = new BrowserStepHandler();
        Environment.SetEnvironmentVariable("RPA_BROWSER_NO_SANDBOX", "1");   // CI containers and some Linux setups
        var runner = new FlowRunner(new SelectorEngine(new DriverRegistry(), desktop), desktop,
            handlers: [browser], baseDirectory: _dir);
        var r = await runner.RunAsync(flow, ct: TestContext.Current.CancellationToken);

        Assert.True(r.Success, r.Error);
        Assert.Equal("Saved Ada \"Countess\" Lovelace", r.Variables["status"]);
        Assert.Equal("https://example.invalid/x", r.Variables["href"]);
        var info = Assert.IsType<Dictionary<string, object?>>(r.Variables["info"]);
        Assert.Equal(2.0, info["n"]);
        Assert.Equal("Form", info["title"]);
    }

    [Fact]
    public async Task Missing_element_times_out_with_its_selector()
    {
        var chrome = Chromium();
        if (chrome is null) Assert.Skip("No Chromium found (set RPA_BROWSER).");
        Environment.SetEnvironmentVariable("RPA_BROWSER_NO_SANDBOX", "1");
        await using var session = await BrowserSession.LaunchAsync(chrome, Path.Combine(_dir, "p2"), headless: true, TestContext.Current.CancellationToken);
        await session.GotoAsync("data:text/html,<p>hi</p>", TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            session.ClickAsync("#nope", TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken));
        Assert.Contains("#nope", ex.Message);
    }
}
