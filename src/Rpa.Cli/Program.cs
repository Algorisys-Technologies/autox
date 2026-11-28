using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Rpa.Core.Drivers;
using Rpa.Core.Flows;
using Rpa.Core.Runtime;
using Rpa.Core.Selectors;
using Rpa.Drivers.GdiHook;
using Rpa.Drivers.Msaa;
using Rpa.Drivers.Uia;
using Rpa.Drivers.Win32;

using var uia3 = new UiaDriver(UiaVersion.Uia3);
var gdihook = new GdiHookDriver();
using var uia2 = new UiaDriver(UiaVersion.Uia2);
var registry = new DriverRegistry()
    .Add(uia3).Add(uia2).Add(new MsaaDriver()).Add(new Win32Driver()).Add(gdihook);

var root = new RootCommand("rpa - desktop automation robot");

// rpa drivers
var drivers = new Command("drivers", "List registered automation drivers.");
drivers.SetAction(_ =>
{
    foreach (var d in registry.All.OrderBy(d => d.Priority))
        Console.WriteLine($"{d.Name,-10} priority {d.Priority}");
});
root.Subcommands.Add(drivers);

// rpa windows
var allOpt = new Option<bool>("--all") { Description = "Include invisible windows." };
var windows = new Command("windows", "List top-level windows.") { allOpt };
windows.SetAction(pr =>
{
    Console.WriteLine($"{"HWND",-12} {"PID",6} {"ARCH",-5} {"PROCESS",-24} {"CLASS",-32} TITLE");
    foreach (var h in Win32Window.TopLevelWindows(visibleOnly: !pr.GetValue(allOpt)))
    {
        var pid = Win32Window.ProcessId(h);
        var exe = Path.GetFileName(Win32Window.ProcessImagePath(pid) ?? "?");
        Console.WriteLine($"0x{h:X8} {pid,8} {Win32Window.ProcessArchitecture(pid) ?? "?",-5} {Trunc(exe, 24),-24} {Trunc(Win32Window.ClassName(h), 32),-32} {Win32Window.Text(h)}");
    }
});
root.Subcommands.Add(windows);

// rpa inspect (--hwnd 0x1234 | --title "Pattern*") [--driver uia] [--depth 5] [--json]
var hwndOpt = new Option<string?>("--hwnd") { Description = "Top-level window handle (hex 0x... or decimal)." };
var titleOpt = new Option<string?>("--title") { Description = "Window title pattern: exact, wildcard (*, ?) or re:regex." };
var driverOpt = new Option<string?>("--driver") { Description = "Driver to use. Default: probe all and use the best fit." };
var depthOpt = new Option<int>("--depth") { Description = "Maximum tree depth.", DefaultValueFactory = _ => 6 };
var jsonOpt = new Option<bool>("--json") { Description = "Emit JSON instead of an indented tree." };
var inspect = new Command("inspect", "Dump a window's element tree as seen by a driver.") { hwndOpt, titleOpt, driverOpt, depthOpt, jsonOpt };
inspect.SetAction(pr =>
{
    var hwnd = FindWindow(pr.GetValue(hwndOpt), pr.GetValue(titleOpt));
    if (hwnd == 0) { Console.Error.WriteLine("Window not found. Pass --hwnd or a --title that matches a visible window."); return 1; }
    var ranked = registry.Rank(hwnd);
    Console.Error.WriteLine("Driver fit: " + (ranked.Count == 0 ? "(none)" : string.Join(", ", ranked.Select(r => $"{r.Driver.Name}={r.Fit}"))));

    var name = pr.GetValue(driverOpt);
    var driver = name is not null ? registry.Get(name) : ranked.FirstOrDefault().Driver;
    if (driver is null) { Console.Error.WriteLine("No driver can see this window."); return 2; }

    var el = driver.GetRoot(hwnd);
    if (el is null) { Console.Error.WriteLine($"Driver '{driver.Name}' could not attach."); return 2; }

    var depth = pr.GetValue(depthOpt);
    if (pr.GetValue(jsonOpt))
        Console.WriteLine(JsonSerializer.Serialize(ToNode(el, depth), new JsonSerializerOptions { WriteIndented = true }));
    else
        Dump(el, 0, depth);
    return 0;
});
root.Subcommands.Add(inspect);

// rpa hook --title "Pattern*"   (inject the GDI hook if needed and show its status)
var hookTitleOpt = new Option<string?>("--title") { Description = "Window title pattern." };
var hookHwndOpt = new Option<string?>("--hwnd") { Description = "Window handle." };
var hook = new Command("hook", "Inject the GDI text hook into a window's process and show its status.") { hookTitleOpt, hookHwndOpt };
hook.SetAction(pr =>
{
    var hwnd = FindWindow(pr.GetValue(hookHwndOpt), pr.GetValue(hookTitleOpt));
    if (hwnd == 0) { Console.Error.WriteLine("Window not found."); return 1; }
    var pid = Win32Window.ProcessId(hwnd);
    Console.WriteLine($"Process {pid} ({Win32Window.ProcessArchitecture(pid)}), native dir {gdihook.Client.NativeDirectory}");
    var injected = gdihook.Client.EnsureHooked(pid);
    Console.WriteLine(injected ? "Injected now." : "Already hooked.");
    if (injected) { Win32Window.Repaint(hwnd); Thread.Sleep(GdiHookDriver.RepaintSettle); }
    Console.WriteLine(gdihook.Client.Stats(pid));
    return 0;
});
root.Subcommands.Add(hook);

// rpa pick [--delay 5] [--gdihook]
var delayOpt = new Option<int>("--delay") { Description = "Seconds to wait before capturing the element under the mouse.", DefaultValueFactory = _ => 5 };
var pickGdiOpt = new Option<bool>("--gdihook") { Description = "Always try the GDI hook too (injects into the app). By default it is used only when no other driver finds a specific control." };
var pickTitleOpt = new Option<string?>("--title") { Description = "Scripted mode: window title pattern (use with --client instead of the mouse)." };
var pickClientOpt = new Option<string?>("--client") { Description = "Scripted mode: point in the window's client area, as x,y." };
var pick = new Command("pick", "Capture the element under the mouse and print a selector with a verified path per driver.") { delayOpt, pickGdiOpt, pickTitleOpt, pickClientOpt };
pick.SetAction(pr =>
{
    int x, y;
    nint hwnd;
    if (pr.GetValue(pickClientOpt) is { } client)
    {
        hwnd = FindWindow(null, pr.GetValue(pickTitleOpt));
        if (hwnd == 0) { Console.Error.WriteLine("--client needs --title matching a visible window."); return 1; }
        var xy = client.Split(',');
        var (ox, oy) = Win32Window.ClientOrigin(hwnd);
        (x, y) = (ox + int.Parse(xy[0], CultureInfo.InvariantCulture), oy + int.Parse(xy[1], CultureInfo.InvariantCulture));
    }
    else
    {
        for (var i = pr.GetValue(delayOpt); i > 0; i--) { Console.Error.Write($"\rHover over the element... {i} "); Thread.Sleep(1000); }
        Console.Error.WriteLine();
        (x, y) = Win32Window.CursorPosition();
        hwnd = Win32Window.RootWindowAt(x, y);
    }
    if (hwnd == 0) { Console.Error.WriteLine($"No window at ({x},{y})."); return 1; }
    var pid = Win32Window.ProcessId(hwnd);
    Console.Error.WriteLine($"Point ({x},{y}) in window 0x{hwnd:X} \"{Win32Window.Text(hwnd)}\" class={Win32Window.ClassName(hwnd)} pid={pid}");

    var containers = new HashSet<string> { "pane", "window", "client", "group", "dialog" };
    var paths = new List<SelectorPath>();
    var foundControl = false;
    void TryDriver(IAutomationDriver d)
    {
        try
        {
            if (d.Probe(hwnd) == DriverFit.None) return;
            var root = d.GetRoot(hwnd);
            if (root is null) return;
            var chain = SelectorBuilder.PathAt(root, x, y);
            if (chain.Count == 0) { Console.Error.WriteLine($"  {d.Name,-8} nothing at this point"); return; }
            var leaf = chain[^1].Info;
            var path = SelectorBuilder.Build(d.Name, root, chain);
            var ok = SelectorBuilder.Verify(root, path, chain[^1]);
            Console.Error.WriteLine($"  {d.Name,-8} {leaf.Role} \"{leaf.Name}\" {leaf.Bounds} {(ok ? "verified" : "NOT verified, skipped")}");
            if (!ok) return;
            paths.Add(path);
            foundControl |= !containers.Contains(leaf.Role ?? "");
        }
        catch (Exception ex) { Console.Error.WriteLine($"  {d.Name,-8} error: {ex.Message}"); }
    }
    foreach (var d in registry.All.Where(d => d.Name != "gdihook").OrderBy(d => d.Priority)) TryDriver(d);
    if (pr.GetValue(pickGdiOpt) || !foundControl) TryDriver(gdihook);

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
    Console.WriteLine(selector.ToJson());
    return paths.Count > 0 ? 0 : 2;
});
root.Subcommands.Add(pick);

// rpa validate flow.json
var flowArg = new Argument<FileInfo>("flow") { Description = "Flow JSON file." };
var validate = new Command("validate", "Parse and validate a flow without running it.") { flowArg };
validate.SetAction(pr =>
{
    var flow = Flow.FromJson(File.ReadAllText(pr.GetValue(flowArg)!.FullName));
    Console.WriteLine($"Flow '{flow.Name}' v{flow.Version}: {flow.Steps.Count} top-level steps parsed.");
    return 0;
});
root.Subcommands.Add(validate);

// rpa run flow.json [--var name=value ...] [--artifacts dir | --no-artifacts]
var runFlowArg = new Argument<FileInfo>("flow") { Description = "Flow JSON file." };
var varOpt = new Option<string[]>("--var") { Description = "Set a flow variable: --var name=value (repeatable).", AllowMultipleArgumentsPerToken = false };
var artifactsOpt = new Option<string?>("--artifacts") { Description = "Folder for result.json and failure screenshots. Default: runs/<flow>-<timestamp> in the current folder." };
var noArtifactsOpt = new Option<bool>("--no-artifacts") { Description = "Do not write result.json or screenshots." };
var run = new Command("run", "Run a flow.") { runFlowArg, varOpt, artifactsOpt, noArtifactsOpt };
run.SetAction(async (pr, ct) =>
{
    var file = pr.GetValue(runFlowArg)!;
    var flow = Flow.FromJson(File.ReadAllText(file.FullName));
    var inputs = (pr.GetValue(varOpt) ?? [])
        .Select(v => v.Split('=', 2))
        .ToDictionary(kv => kv[0], kv => kv.Length > 1 ? kv[1] : "");

    var artifacts = pr.GetValue(noArtifactsOpt) ? null
        : pr.GetValue(artifactsOpt) ?? Path.Combine(Environment.CurrentDirectory, "runs", $"{flow.Name}-{DateTime.Now:yyyyMMdd-HHmmss}");

    var desktop = new Win32Desktop { BaseDirectory = file.DirectoryName! };
    var runner = new FlowRunner(new SelectorEngine(registry, desktop), desktop, Console.WriteLine, artifacts);
    Console.WriteLine($"Running '{flow.Name}'");
    var result = await runner.RunAsync(flow, inputs, ct);
    Console.WriteLine(result.Success ? $"PASSED in {result.Elapsed.TotalSeconds:0.0}s" : $"FAILED in {result.Elapsed.TotalSeconds:0.0}s: {result.Error}");
    foreach (var (k, v) in result.Variables) Console.WriteLine($"  {k} = {Variables.ToText(v)}");

    if (artifacts is not null)
    {
        Directory.CreateDirectory(artifacts);
        var report = new
        {
            flow = flow.Name,
            file = file.FullName,
            success = result.Success,
            error = result.Error,
            elapsedMs = (long)result.Elapsed.TotalMilliseconds,
            variables = result.Variables.ToDictionary(kv => kv.Key, kv => Variables.ToText(kv.Value)),
            steps = result.Steps.Select(st => new
            {
                st.Id, st.Type, st.Label, status = st.Status.ToString(), elapsedMs = (long)st.Elapsed.TotalMilliseconds, st.Error,
                screenshot = st.Screenshot is null ? null : Path.GetFileName(st.Screenshot),
            }),
        };
        File.WriteAllText(Path.Combine(artifacts, "result.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Console.WriteLine($"Artifacts: {artifacts}");
    }
    return result.Success ? 0 : 1;
});
root.Subcommands.Add(run);

return root.Parse(args).Invoke();

static nint FindWindow(string? hwnd, string? title)
{
    if (hwnd is not null) return ParseHandle(hwnd);
    if (title is null) return 0;
    return Win32Window.TopLevelWindows().FirstOrDefault(h => ValueMatcher.IsMatch(title, Win32Window.Text(h)));
}

static nint ParseHandle(string s) =>
    s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? (nint)long.Parse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
        : (nint)long.Parse(s, CultureInfo.InvariantCulture);

static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

static void Dump(IUiElement el, int level, int maxDepth)
{
    var i = el.Info;
    var id = string.IsNullOrEmpty(i.AutomationId) ? "" : $" #{i.AutomationId}";
    var extra = string.Join(" ", i.Extra.Where(kv => kv.Value.Length > 0).Select(kv => $"{kv.Key}={kv.Value}"));
    Console.WriteLine($"{new string(' ', level * 2)}{i.Role} \"{i.Name}\"{id} class={i.ClassName} {i.Bounds} hwnd=0x{i.WindowHandle:X} {extra}");
    if (level >= maxDepth) return;
    foreach (var c in SafeChildren(el)) Dump(c, level + 1, maxDepth);
}

static object ToNode(IUiElement el, int depth) => new
{
    el.Driver,
    el.Info.Role, el.Info.Name, el.Info.ClassName, el.Info.AutomationId, el.Info.Text,
    Bounds = el.Info.Bounds.ToString(),
    Hwnd = $"0x{el.Info.WindowHandle:X}",
    el.Info.Extra,
    Children = depth <= 0 ? [] : SafeChildren(el).Select(c => ToNode(c, depth - 1)).ToArray(),
};

static IEnumerable<IUiElement> SafeChildren(IUiElement el)
{
    try { return el.Children().ToList(); }
    catch (Exception ex) { Console.Error.WriteLine($"  ! children failed: {ex.Message}"); return []; }
}
