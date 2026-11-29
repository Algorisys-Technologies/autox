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
    .Add(uia3).Add(uia2).Add(new MsaaDriver()).Add(new Rpa.Drivers.Java.JavaDriver()).Add(new Win32Driver()).Add(gdihook).Add(new Rpa.Drivers.Vision.VisionDriver());

// Step types implemented outside Core.
IStepHandler[] handlers = [new Rpa.Data.DataStepHandler(), new Rpa.Drivers.Vision.ImageStepHandler(), new Rpa.Browser.BrowserStepHandler(),
    new Rpa.Sap.SapStepHandler()];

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
    nint hwnd = 0;
    if (pr.GetValue(pickClientOpt) is { } client)
    {
        hwnd = FindWindow(null, pr.GetValue(pickTitleOpt));
        if (hwnd == 0) { Console.Error.WriteLine("--client needs --title matching a visible window."); return 1; }
        var xy = client.Split(',');
        (x, y) = ElementPicker.ClientToScreen(hwnd, int.Parse(xy[0], CultureInfo.InvariantCulture), int.Parse(xy[1], CultureInfo.InvariantCulture));
    }
    else
    {
        for (var i = pr.GetValue(delayOpt); i > 0; i--) { Console.Error.Write($"\rHover over the element... {i} "); Thread.Sleep(1000); }
        Console.Error.WriteLine();
        (x, y) = Win32Window.CursorPosition();
    }

    var result = new ElementPicker(registry).PickAt(x, y, hwnd, pr.GetValue(pickGdiOpt));
    Console.Error.WriteLine($"Point ({x},{y}) in window 0x{result.Window:X} \"{Win32Window.Text(result.Window)}\" class={Win32Window.ClassName(result.Window)}");
    foreach (var r in result.Reports)
        Console.Error.WriteLine(r.Error is null
            ? $"  {r.Driver,-8} {r.Role} \"{r.Name}\" {r.Bounds} verified"
            : $"  {r.Driver,-8} {(r.Role is null ? "" : $"{r.Role} \"{r.Name}\" ")}{r.Error}");
    Console.WriteLine(result.Selector.ToJson());
    return result.Selector.Paths.Count > 0 ? 0 : 2;
});
root.Subcommands.Add(pick);

// rpa studio [--workspace dir] [--port 5170] [--no-browser]
var wsOpt = new Option<DirectoryInfo?>("--workspace") { Description = "Folder with *.flow.json files. Default: the current folder." };
var portOpt = new Option<int>("--port") { Description = "Local port.", DefaultValueFactory = _ => 5170 };
var noBrowserOpt = new Option<bool>("--no-browser") { Description = "Do not open the browser." };
var studio = new Command("studio", "Start Studio: a local web UI to edit, run and debug flows.") { wsOpt, portOpt, noBrowserOpt };
studio.SetAction(async (pr, ct) =>
{
    var staticDir = new[]
    {
        Environment.GetEnvironmentVariable("RPA_STUDIO_DIR"),
        Path.Combine(AppContext.BaseDirectory, "studio"),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "studio")),
    }.FirstOrDefault(d => d is not null && File.Exists(Path.Combine(d, "index.html")));

    var server = new Rpa.Studio.StudioServer(new Rpa.Studio.StudioOptions
    {
        Workspace = pr.GetValue(wsOpt)?.FullName ?? Environment.CurrentDirectory,
        Port = pr.GetValue(portOpt),
        StaticDirectory = staticDir,
        Registry = registry,
        Handlers = handlers,
    });
    Console.WriteLine($"Studio: {server.Url}");
    if (staticDir is null) Console.WriteLine("(UI files not found: serving the API only. Build them with scripts/build.sh.)");
    Console.WriteLine("Press Ctrl+C to stop.");
    if (!pr.GetValue(noBrowserOpt) && staticDir is not null)
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(server.Url) { UseShellExecute = true });
    await server.RunAsync(ct);
    return 0;
});
root.Subcommands.Add(studio);

// rpa record [--out file.flow.json] [--name n] [--launch app.exe]
var recOutOpt = new Option<FileInfo?>("--out") { Description = "Flow file to write. Default: <name>.flow.json in the current folder." };
var recNameOpt = new Option<string>("--name") { Description = "Flow name.", DefaultValueFactory = _ => $"recorded-{DateTime.Now:yyyyMMdd-HHmmss}" };
var recLaunchOpt = new Option<string?>("--launch") { Description = "Start this program first and record a launch step for it." };
var recordCmd = new Command("record", "Record clicks and typing into a flow. Press Pause (or Ctrl+C here) to stop.") { recOutOpt, recNameOpt, recLaunchOpt };
recordCmd.SetAction(pr =>
{
    var name = pr.GetValue(recNameOpt)!;
    var output = pr.GetValue(recOutOpt) ?? new FileInfo(Path.Combine(Environment.CurrentDirectory, $"{name}.flow.json"));
    var launch = pr.GetValue(recLaunchOpt);
    if (launch is not null)
    {
        new Win32Desktop().Launch(launch, null, null);
        Thread.Sleep(1000);
    }

    using var stop = new ManualResetEventSlim();
    var picker = new ElementPicker(registry);
    using var recorder = new Recorder(picker, Console.WriteLine, picker.FocusedPoint);
    recorder.StopRequested += stop.Set;
    ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; stop.Set(); };
    Console.CancelKeyPress += onCancel;
    recorder.Start();
    Console.WriteLine("Switch to the app and work as usual. Clicks are replayed after a short pause while each element is captured.");
    stop.Wait();
    Console.CancelKeyPress -= onCancel;
    var events = recorder.Stop();

    var steps = RecordingBuilder.Build(events);
    if (launch is not null) steps.Insert(0, new LaunchStep { Label = "Start the app", Path = Path.GetFullPath(launch) });
    var flow = new Flow { Name = name, Steps = steps };
    File.WriteAllText(output.FullName, flow.ToJson());
    Console.WriteLine($"Recorded {events.Count} events as {steps.Count} steps: {output.FullName}");
    return steps.Count > 0 ? 0 : 2;
});
root.Subcommands.Add(recordCmd);

// rpa snip --title "Pattern*" --client x,y,w,h --out file.png   (reference images for findImage)
var snipTitleOpt = new Option<string>("--title") { Description = "Window title pattern.", Required = true };
var snipRectOpt = new Option<string>("--client") { Description = "Region in the window's client area: x,y,width,height (physical pixels).", Required = true };
var snipOutOpt = new Option<FileInfo>("--out") { Description = "PNG file to write.", Required = true };
var snip = new Command("snip", "Save part of a window as a PNG, to use with findImage.") { snipTitleOpt, snipRectOpt, snipOutOpt };
snip.SetAction(pr =>
{
    var hwnd = FindWindow(null, pr.GetValue(snipTitleOpt));
    if (hwnd == 0) { Console.Error.WriteLine("Window not found."); return 1; }
    var r = pr.GetValue(snipRectOpt)!.Split(',').Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToArray();
    if (r.Length != 4) { Console.Error.WriteLine("--client needs x,y,width,height"); return 1; }
    var file = pr.GetValue(snipOutOpt)!;
    Rpa.Drivers.Vision.VisionDriver.Snip(hwnd, r[0], r[1], r[2], r[3], file.FullName);
    Console.WriteLine(file.FullName);
    return 0;
});
root.Subcommands.Add(snip);

// rpa agent --server URL --token T [--base dir] [--work dir]
var agentServerOpt = new Option<string>("--server") { Description = "Orchestrator URL, e.g. https://rpa.example.local", Required = true };
var agentTokenOpt = new Option<string?>("--token") { Description = "Robot token (or set RPA_ROBOT_TOKEN)." };
var agentBaseOpt = new Option<DirectoryInfo?>("--base") { Description = "Folder that relative paths in flows resolve against (apps, data files). Default: the current folder." };
var agentWorkOpt = new Option<DirectoryInfo?>("--work") { Description = "Folder for job working files and artifacts. Default: %LOCALAPPDATA%\\rpa\\jobs." };
var agentCmd = new Command("agent", "Run as a robot: take jobs from an orchestrator and run them.") { agentServerOpt, agentTokenOpt, agentBaseOpt, agentWorkOpt };
agentCmd.SetAction(async (pr, ct) =>
{
    var token = pr.GetValue(agentTokenOpt) ?? Environment.GetEnvironmentVariable("RPA_ROBOT_TOKEN");
    if (string.IsNullOrEmpty(token)) { Console.Error.WriteLine("Pass --token or set RPA_ROBOT_TOKEN."); return 1; }
    var server = pr.GetValue(agentServerOpt)!.TrimEnd('/') + "/";
    var baseDir = pr.GetValue(agentBaseOpt)?.FullName ?? Environment.CurrentDirectory;
    var work = pr.GetValue(agentWorkOpt)?.FullName
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rpa", "jobs");

    var client = new Rpa.Agent.AgentClient(new HttpClient { BaseAddress = new Uri(server) }, token);
    var loop = new Rpa.Agent.AgentLoop(client, async (job, dir, log, jobCt) =>
    {
        var flow = Flow.FromJson(job.FlowJson);
        var artifacts = Path.Combine(dir, "artifacts");
        var desktop = new Win32Desktop { BaseDirectory = baseDir };
        var runner = new FlowRunner(new SelectorEngine(registry, desktop), desktop, log, artifacts, handlers: handlers, baseDirectory: baseDir);
        var secrets = job.Secrets.ToDictionary(kv => kv.Key, kv => (object?)kv.Value, StringComparer.OrdinalIgnoreCase);
        var result = await runner.RunAsync(flow, job.Vars, jobCt, new Dictionary<string, object?> { ["secrets"] = secrets });

        Directory.CreateDirectory(artifacts);
        var report = new
        {
            success = result.Success, error = result.Error, elapsedMs = (long)result.Elapsed.TotalMilliseconds,
            // Never report secrets back.
            variables = result.Variables.Where(kv => !kv.Key.Equals("secrets", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(kv => kv.Key, kv => Variables.ToText(kv.Value)),
            steps = result.Steps.Select(st => new { st.Id, st.Type, st.Label, status = st.Status.ToString(), elapsedMs = (long)st.Elapsed.TotalMilliseconds, st.Error,
                screenshot = st.Screenshot is null ? null : Path.GetFileName(st.Screenshot) }),
        };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        await File.WriteAllTextAsync(Path.Combine(artifacts, "result.json"), json, jobCt);
        return new Rpa.Agent.AgentRunResult(result.Success, result.Error, JsonDocument.Parse(json).RootElement,
            Directory.GetFiles(artifacts));
    }, work, Console.WriteLine);
    await loop.RunAsync(ct);
    return 0;
});
root.Subcommands.Add(agentCmd);

// rpa validate flow.json
var flowArg = new Argument<FileInfo>("flow") { Description = "Flow JSON file." };
var outlineOpt = new Option<bool>("--outline") { Description = "Also list every step with its path (for --break)." };
var validate = new Command("validate", "Parse and validate a flow without running it.") { flowArg, outlineOpt };
validate.SetAction(pr =>
{
    var flow = Flow.FromJson(File.ReadAllText(pr.GetValue(flowArg)!.FullName));
    Console.WriteLine($"Flow '{flow.Name}' v{flow.Version}: {flow.Steps.Count} top-level steps parsed.");
    if (pr.GetValue(outlineOpt)) foreach (var line in ConsoleDebugger.Outline(flow)) Console.WriteLine(line);
    return 0;
});
root.Subcommands.Add(validate);

// rpa vbinfo app.exe [--json] [--summary]
var vbFileArg = new Argument<FileInfo>("file") { Description = "Compiled VB5/VB6 program (.exe, .dll or .ocx). It is only read, never run." };
var vbJsonOpt = new Option<bool>("--json") { Description = "Machine-readable output." };
var vbSummaryOpt = new Option<bool>("--summary") { Description = "Skip the per-form control lists." };
var vbinfo = new Command("vbinfo", "List a VB6 program's forms, controls, components and API declares, and which driver each control needs.")
    { vbFileArg, vbJsonOpt, vbSummaryOpt };
vbinfo.SetAction(pr =>
{
    var file = pr.GetValue(vbFileArg)!;
    try
    {
        var p = Rpa.Vb6.Vb6Binary.Read(file.FullName);
        Console.WriteLine(pr.GetValue(vbJsonOpt) ? Rpa.Vb6.Vb6Report.Json(p)
            : Rpa.Vb6.Vb6Report.Text(p, file.Name, details: !pr.GetValue(vbSummaryOpt)));
        return 0;
    }
    catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"{file.Name}: {e.Message}");
        return 1;
    }
});
root.Subcommands.Add(vbinfo);

// rpa sap-import recorded.vbs [--out flow.json] [--name name]
var vbsArg = new Argument<FileInfo>("script") { Description = "Script from SAP GUI's script recorder (.vbs)." };
var sapOutOpt = new Option<FileInfo?>("--out") { Description = "Write the flow here instead of printing it." };
var sapNameOpt = new Option<string?>("--name") { Description = "Flow name. Default: the script's file name." };
var sapImport = new Command("sap-import", "Convert an SAP GUI recorder script (.vbs) into a flow.") { vbsArg, sapOutOpt, sapNameOpt };
sapImport.SetAction(pr =>
{
    var vbs = pr.GetValue(vbsArg)!;
    var result = Rpa.Sap.SapScriptImporter.Convert(File.ReadAllText(vbs.FullName));
    var flow = new Flow { Name = pr.GetValue(sapNameOpt) ?? Path.GetFileNameWithoutExtension(vbs.Name), Steps = result.Steps };
    var json = System.Text.Json.Nodes.JsonNode.Parse(flow.ToJson())!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    if (pr.GetValue(sapOutOpt) is { } outFile) { File.WriteAllText(outFile.FullName, json); Console.Error.WriteLine($"{result.Steps.Count} steps -> {outFile.FullName}"); }
    else Console.Write(json);
    foreach (var line in result.Skipped) Console.Error.WriteLine($"skipped: {line}");
    return 0;
});
root.Subcommands.Add(sapImport);

// rpa run flow.json [--var name=value ...] [--artifacts dir | --no-artifacts] [--debug] [--break path ...]
var runFlowArg = new Argument<FileInfo>("flow") { Description = "Flow JSON file." };
var varOpt = new Option<string[]>("--var") { Description = "Set a flow variable: --var name=value (repeatable).", AllowMultipleArgumentsPerToken = false };
var artifactsOpt = new Option<string?>("--artifacts") { Description = "Folder for result.json and failure screenshots. Default: runs/<flow>-<timestamp> in the current folder." };
var noArtifactsOpt = new Option<bool>("--no-artifacts") { Description = "Do not write result.json or screenshots." };
var debugOpt = new Option<bool>("--debug") { Description = "Pause before the first step and debug in the terminal (h for help)." };
var breakOpt = new Option<string[]>("--break") { Description = "Breakpoint at a step path, e.g. 0 or 2.then.1 (repeatable; see rpa validate --outline). Implies debugging." };
var run = new Command("run", "Run a flow.") { runFlowArg, varOpt, artifactsOpt, noArtifactsOpt, debugOpt, breakOpt };
run.SetAction(async (pr, ct) =>
{
    var file = pr.GetValue(runFlowArg)!;
    var flow = Flow.FromJson(File.ReadAllText(file.FullName));
    var inputs = (pr.GetValue(varOpt) ?? [])
        .Select(v => v.Split('=', 2))
        .ToDictionary(kv => kv[0], kv => kv.Length > 1 ? kv[1] : "");

    var artifacts = pr.GetValue(noArtifactsOpt) ? null
        : pr.GetValue(artifactsOpt) ?? Path.Combine(Environment.CurrentDirectory, "runs", $"{flow.Name}-{DateTime.Now:yyyyMMdd-HHmmss}");

    var breaks = pr.GetValue(breakOpt) ?? [];
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
    DebugSession? debug = null;
    if (pr.GetValue(debugOpt) || breaks.Length > 0)
    {
        debug = new DebugSession(breaks, stopAtStart: pr.GetValue(debugOpt));
        _ = new ConsoleDebugger(debug, flow, Console.In, Console.Out, stop.Cancel);
        var paths = flow.Walk().Select(w => w.Path).ToHashSet();
        foreach (var b in breaks.Where(b => !paths.Contains(b))) Console.Error.WriteLine($"warning: no step has path {b} (see rpa validate --outline)");
    }

    var desktop = new Win32Desktop { BaseDirectory = file.DirectoryName! };
    var runner = new FlowRunner(new SelectorEngine(registry, desktop), desktop, Console.WriteLine, artifacts,
        handlers: handlers, baseDirectory: file.DirectoryName, debugger: debug);
    Console.WriteLine($"Running '{flow.Name}'{(debug is null ? "" : " in the debugger (h for help)")}");
    FlowResult result;
    try { result = await runner.RunAsync(flow, inputs, stop.Token); }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
        Console.WriteLine("Stopped from the debugger.");
        return 1;
    }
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
