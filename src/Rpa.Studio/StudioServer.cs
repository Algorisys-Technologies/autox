using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Rpa.Core.Drivers;
using Rpa.Core.Flows;
using Rpa.Core.Runtime;
using Rpa.Drivers.Win32;

namespace Rpa.Studio;

public sealed record StudioOptions
{
    /// <summary>Folder with *.flow.json files. Studio only reads and writes inside it.</summary>
    public required string Workspace { get; init; }
    public int Port { get; init; } = 5170;
    /// <summary>Built UI (studio/dist). When null, only the API is served.</summary>
    public string? StaticDirectory { get; init; }
    public required DriverRegistry Registry { get; init; }
    public IReadOnlyList<IStepHandler> Handlers { get; init; } = [];
}

/// <summary>
/// Local HTTP server for the Studio UI. Security model: binds to 127.0.0.1 only, checks the Host header
/// (no DNS rebinding), and every /api call needs the X-Rpa-Token header with a random per-session token.
/// A custom header forces a CORS preflight, which is never answered, so other websites cannot call the API.
/// </summary>
public sealed class StudioServer
{
    public const string TokenHeader = "X-Rpa-Token";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly StudioOptions _o;
    private readonly string _workspace;
    private readonly RunManager _runs;
    private readonly Lock _recordLock = new();
    private Recorder? _recorder;
    private List<FlowStep>? _recorded;

    public StudioServer(StudioOptions options)
    {
        _o = options;
        // No trailing separator: ResolveFlow appends exactly one ("C:\" or "flows\" would otherwise reject everything).
        _workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Workspace));
        Directory.CreateDirectory(_workspace);
        _runs = new RunManager(options.Registry, options.Handlers, Path.Combine(_workspace, "runs"));
        Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }

    public string Token { get; }
    public string Url => $"http://127.0.0.1:{_o.Port}/?token={Token}";

    public async Task RunAsync(CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls($"http://127.0.0.1:{_o.Port}");
        builder.Services.ConfigureHttpJsonOptions(j =>
        {
            j.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            j.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            j.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        });
        var app = builder.Build();

        app.Use(async (ctx, next) =>
        {
            var host = ctx.Request.Host.Host;
            if (host is not ("127.0.0.1" or "localhost")) { ctx.Response.StatusCode = 421; return; }
            if (ctx.Request.Path.StartsWithSegments("/api") &&
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(ctx.Request.Headers[TokenHeader].ToString()), Encoding.UTF8.GetBytes(Token)))
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next();
        });

        MapApi(app);

        if (_o.StaticDirectory is { } dir && Directory.Exists(dir))
        {
            var files = new PhysicalFileProvider(Path.GetFullPath(dir));
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
            app.MapFallback(async ctx =>
            {
                ctx.Response.ContentType = "text/html";
                await ctx.Response.SendFileAsync(files.GetFileInfo("index.html"));
            });
        }

        await app.StartAsync(ct);
        await app.WaitForShutdownAsync(ct);
    }

    private void MapApi(WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/info", () => new
        {
            version = typeof(StudioServer).Assembly.GetName().Version?.ToString(),
            workspace = _workspace,
            drivers = _o.Registry.All.OrderBy(d => d.Priority).Select(d => d.Name),
        });

        api.MapGet("/schema", () => Results.Text(Flow.JsonSchema().ToJsonString(), "application/schema+json"));

        // ---- flows
        api.MapGet("/flows", () => Directory.EnumerateFiles(_workspace, "*.flow.json", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,                       // e.g. legacy junctions under Documents
                AttributesToSkip = FileAttributes.ReparsePoint,  // do not follow links out of the workspace
            })
            .Where(f => !f.StartsWith(Path.Combine(_workspace, "runs") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList()   // enumerate before responding, so errors cannot cut the JSON short
            .Select(f =>
            {
                var rel = Path.GetRelativePath(_workspace, f).Replace('\\', '/');
                try
                {
                    var flow = Flow.FromJson(File.ReadAllText(f));
                    return new FlowSummary(rel, flow.Name, flow.Steps.Count, null);
                }
                catch (Exception ex) { return new FlowSummary(rel, null, 0, ex.Message); }
            }));

        api.MapGet("/flows/{*file}", (string file) =>
            ResolveFlow(file) is { } path && File.Exists(path) ? Results.Text(File.ReadAllText(path), "application/json") : Results.NotFound());

        api.MapPut("/flows/{*file}", async (string file, HttpRequest req) =>
        {
            if (ResolveFlow(file) is not { } path) return Results.BadRequest(new { error = "File must be a *.flow.json inside the workspace." });
            var text = await new StreamReader(req.Body).ReadToEndAsync();
            var check = Validate(text);
            if (check.Error is not null) return Results.UnprocessableEntity(check);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, text);
            return Results.Ok(check);
        });

        api.MapPost("/validate", async (HttpRequest req) => Validate(await new StreamReader(req.Body).ReadToEndAsync()));

        // ---- runs (one at a time: the desktop is shared)
        api.MapPost("/runs", (RunRequest r) =>
        {
            if (ResolveFlow(r.File) is not { } path || !File.Exists(path)) return Results.NotFound(new { error = $"No flow '{r.File}'." });
            var debug = r.Debug == true ? new DebugSession(r.Breakpoints ?? [], stopAtStart: r.StopAtStart == true) : null;
            var run = _runs.Start(path, r.Vars ?? [], debug);
            return run is null ? Results.Conflict(new { error = "Another run is in progress." }) : Results.Ok(new { run.Id });
        });
        api.MapGet("/runs", () => _runs.All.Select(r => r.Summary()));
        api.MapGet("/runs/{id}", (string id) => _runs.Get(id) is { } r ? Results.Ok(r.Snapshot()) : Results.NotFound());
        api.MapPost("/runs/{id}/cancel", (string id) => { _runs.Get(id)?.Cancel(); return Results.Ok(); });

        // ---- debugger (runs started with "debug": true)
        api.MapPost("/runs/{id}/debug", (string id, DebugRequest d) =>
        {
            if (_runs.Get(id)?.Debug is not { } dbg) return Results.NotFound(new { error = "No debug session for this run." });
            if (!Enum.TryParse<DebugCommand>(d.Command, ignoreCase: true, out var cmd))
                return Results.BadRequest(new { error = "command must be continue, stepOver, stepInto, stepOut or pause." });
            return dbg.Send(cmd) ? Results.Ok() : Results.Conflict(new { error = cmd == DebugCommand.Pause ? "Already paused." : "The run is not paused." });
        });
        api.MapPut("/runs/{id}/breakpoints", (string id, BreakpointsRequest b) =>
        {
            if (_runs.Get(id)?.Debug is not { } dbg) return Results.NotFound(new { error = "No debug session for this run." });
            dbg.SetBreakpoints(b.Paths ?? []);
            return Results.Ok();
        });
        api.MapPost("/runs/{id}/evaluate", (string id, EvaluateRequest e) =>
        {
            if (_runs.Get(id)?.Debug is not { } dbg) return Results.NotFound(new { error = "No debug session for this run." });
            try { return Results.Ok(new { value = dbg.Evaluate(e.Expression ?? "") }); }
            catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException) { return Results.BadRequest(new { error = ex.Message }); }
        });
        api.MapPost("/runs/{id}/variables", (string id, SetVariableRequest v) =>
        {
            if (_runs.Get(id)?.Debug is not { } dbg) return Results.NotFound(new { error = "No debug session for this run." });
            if (string.IsNullOrWhiteSpace(v.Name)) return Results.BadRequest(new { error = "name is required." });
            try { dbg.SetVariable(v.Name, v.Value ?? ""); return Results.Ok(dbg.Current); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        });
        api.MapGet("/runs/{id}/events", async (string id, HttpContext ctx) =>
        {
            if (_runs.Get(id) is not { } run) { ctx.Response.StatusCode = 404; return; }
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            await foreach (var ev in run.Events(ctx.RequestAborted))
            {
                await ctx.Response.WriteAsync($"event: {ev.Kind}\ndata: {JsonSerializer.Serialize(ev.Data, Json)}\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        });
        api.MapGet("/runs/{id}/files/{name}", (string id, string name) =>
        {
            if (_runs.Get(id) is not { } run || name.Contains('/') || name.Contains('\\') || name.Contains("..")) return Results.NotFound();
            var path = Path.Combine(run.ArtifactsDirectory, name);
            return File.Exists(path) ? Results.File(path, name.EndsWith(".png") ? "image/png" : "application/octet-stream") : Results.NotFound();
        });

        // ---- desktop
        api.MapGet("/windows", () => Win32Window.TopLevelWindows()
            .Select(h => (h, title: Win32Window.Text(h)))
            .Where(w => w.title.Length > 0)
            .Select(w =>
            {
                var pid = Win32Window.ProcessId(w.h);
                return new
                {
                    hwnd = $"0x{w.h:X}", w.title, @class = Win32Window.ClassName(w.h), pid,
                    process = Path.GetFileName(Win32Window.ProcessImagePath(pid) ?? ""), arch = Win32Window.ProcessArchitecture(pid),
                };
            }));

        api.MapGet("/inspect", (string hwnd, string? driver, int? depth) =>
        {
            if (ParseHwnd(hwnd) is not { } h) return Results.BadRequest(new { error = "hwnd must be hex, e.g. 0x1A2B." });
            var ranked = _o.Registry.Rank(h);
            var d = driver is not null ? _o.Registry.Get(driver) : ranked.FirstOrDefault().Driver;
            if (d?.GetRoot(h) is not { } root) return Results.NotFound(new { error = "No driver could attach to this window." });
            return Results.Ok(new
            {
                driver = d.Name,
                fit = ranked.Select(r => new { driver = r.Driver.Name, fit = r.Fit.ToString() }),
                tree = Tree(root, Math.Clamp(depth ?? 6, 0, 30)),
            });
        });

        // ---- record (one recorder; Pause in any app stops it too)
        api.MapGet("/record", () =>
        {
            lock (_recordLock)
                return Results.Ok(new
                {
                    recording = _recorder?.IsRecording ?? false,
                    events = _recorder?.Events.Count ?? 0,
                    steps = _recorded is null ? (JsonElement?)null : JsonDocument.Parse(JsonSerializer.Serialize(_recorded, Flow.Json)).RootElement,
                });
        });
        api.MapPost("/record/start", () =>
        {
            lock (_recordLock)
            {
                if (_recorder?.IsRecording == true) return Results.Conflict(new { error = "Already recording." });
                _recorder?.Dispose();
                _recorded = null;
                var picker = new ElementPicker(_o.Registry);
                _recorder = new Recorder(picker, focusedPoint: picker.FocusedPoint);
                var rec = _recorder;
                rec.StopRequested += () => StopRecording(rec);
                rec.Start();
                return Results.Ok(new { recording = true });
            }
        });
        api.MapPost("/record/stop", () =>
        {
            Recorder? rec;
            lock (_recordLock) rec = _recorder;
            if (rec is null) return Results.NotFound(new { error = "Not recording." });
            StopRecording(rec);
            lock (_recordLock)
                return Results.Ok(new { steps = JsonDocument.Parse(JsonSerializer.Serialize(_recorded ?? [], Flow.Json)).RootElement });
        });

        api.MapPost("/pick", async (PickRequest p) =>
        {
            int x, y;
            nint hwnd = 0;
            if (p.Hwnd is { } hs && p.ClientX is { } cx && p.ClientY is { } cy)
            {
                if (ParseHwnd(hs) is not { } parsed) return Results.BadRequest(new { error = "hwnd must be hex, e.g. 0x1A2B." });
                hwnd = parsed;
                (x, y) = ElementPicker.ClientToScreen(hwnd, cx, cy);
            }
            else
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(p.DelaySeconds ?? 3, 0, 30)));
                (x, y) = Win32Window.CursorPosition();
            }
            var r = new ElementPicker(_o.Registry).PickAt(x, y, hwnd, p.GdiHook ?? false);
            return Results.Ok(new
            {
                hwnd = $"0x{r.Window:X}", r.X, r.Y,
                selector = JsonDocument.Parse(r.Selector.ToJson()).RootElement,
                reports = r.Reports.Select(rep => new { rep.Driver, rep.Role, rep.Name, bounds = rep.Bounds.ToString(), rep.Verified, rep.Error }),
            });
        });
    }

    private void StopRecording(Recorder rec)
    {
        var events = rec.Stop();   // idempotent; may run on the Pause-key callback thread
        lock (_recordLock)
            if (ReferenceEquals(rec, _recorder) && _recorded is null) _recorded = RecordingBuilder.Build(events);
    }

    private static nint? ParseHwnd(string s) =>
        long.TryParse(s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s,
            System.Globalization.NumberStyles.HexNumber, null, out var v) ? (nint)v : null;

    /// <summary>Workspace-relative *.flow.json path, or null when it would leave the workspace.</summary>
    private string? ResolveFlow(string? file)
    {
        if (string.IsNullOrWhiteSpace(file) || !file.EndsWith(".flow.json", StringComparison.OrdinalIgnoreCase)) return null;
        var full = Path.GetFullPath(Path.Combine(_workspace, file));
        return full.StartsWith(_workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static ValidationResult Validate(string text)
    {
        try
        {
            var flow = Flow.FromJson(text);
            return new ValidationResult(flow.Name, flow.Steps.Count, null);
        }
        catch (Exception ex) { return new ValidationResult(null, 0, ex.Message); }
    }

    private static object Tree(IUiElement el, int depth)
    {
        List<IUiElement> kids;
        try { kids = depth > 0 ? el.Children().ToList() : []; }
        catch { kids = []; }
        var i = el.Info;
        return new
        {
            i.Role, i.Name, i.ClassName, i.AutomationId, i.Text,
            bounds = new { i.Bounds.X, i.Bounds.Y, i.Bounds.Width, i.Bounds.Height },
            hwnd = $"0x{i.WindowHandle:X}",
            i.Extra,
            children = kids.Select(k => Tree(k, depth - 1)).ToList(),
        };
    }

    private sealed record FlowSummary(string File, string? Name, int Steps, string? Error);
    private sealed record ValidationResult(string? Name, int Steps, string? Error);
    private sealed record RunRequest(string File, Dictionary<string, string>? Vars, bool? Debug, string[]? Breakpoints, bool? StopAtStart);
    private sealed record DebugRequest(string Command);
    private sealed record BreakpointsRequest(string[]? Paths);
    private sealed record EvaluateRequest(string? Expression);
    private sealed record SetVariableRequest(string Name, string? Value);
    private sealed record PickRequest(int? DelaySeconds, bool? GdiHook, string? Hwnd, int? ClientX, int? ClientY);
}

/// <summary>Runs flows one at a time and fans out their log and step events to any number of listeners.</summary>
internal sealed class RunManager(DriverRegistry registry, IReadOnlyList<IStepHandler> handlers, string runsDirectory)
{
    private const int MaxRuns = 50;
    private readonly ConcurrentDictionary<string, StudioRun> _runs = new();
    private readonly Lock _gate = new();
    private StudioRun? _active;

    public IEnumerable<StudioRun> All => _runs.Values.OrderByDescending(r => r.Started);
    public StudioRun? Get(string id) => _runs.GetValueOrDefault(id);

    public StudioRun? Start(string flowPath, Dictionary<string, string> vars, DebugSession? debug = null)
    {
        lock (_gate)
        {
            if (_active is { Done: false }) return null;
            var flow = Flow.FromJson(File.ReadAllText(flowPath));
            var id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
            // The flow name is user text: keep only safe characters for the folder name.
            var safe = new string(flow.Name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
            var run = new StudioRun(id, flow, flowPath, Path.Combine(runsDirectory, $"{(safe.Length > 0 ? safe[..Math.Min(safe.Length, 60)] : "flow")}-{id}"), debug);
            _runs[id] = run;
            // Keep the last runs only (their artifacts stay on disk).
            foreach (var old in _runs.Values.Where(r => r.Done).OrderByDescending(r => r.Started).Skip(MaxRuns).ToList())
                _runs.TryRemove(old.Id, out _);
            _active = run;
            run.Start(registry, handlers, vars);
            return run;
        }
    }
}

internal sealed record RunEvent(string Kind, object Data);

internal sealed class StudioRun(string id, Flow flow, string flowPath, string artifactsDirectory, DebugSession? debug = null)
{
    public DebugSession? Debug => debug;

    private readonly List<RunEvent> _events = [];
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FlowResult? _result;

    public string Id => id;
    public DateTime Started { get; } = DateTime.Now;
    public string ArtifactsDirectory => artifactsDirectory;
    public bool Done { get; private set; }

    public void Cancel()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { /* already finished */ }
    }

    public void Start(DriverRegistry registry, IReadOnlyList<IStepHandler> handlers, Dictionary<string, string> vars)
    {
        // A dedicated thread keeps the run off the web server's request threads. The runner awaits, so later
        // steps continue on thread-pool (MTA) threads; UIA and MSAA work from MTA.
        if (debug is not null)
        {
            debug.Paused += p => Publish("paused", p);
            debug.Resumed += c => Publish("resumed", c.ToString());
        }
        var thread = new Thread(() =>
        {
            try
            {
                var desktop = new Win32Desktop { BaseDirectory = Path.GetDirectoryName(flowPath)! };
                var runner = new FlowRunner(new SelectorEngine(registry, desktop), desktop,
                    log: line => Publish("log", line),
                    artifactsDirectory: artifactsDirectory,
                    onStep: step => Publish("step", step with { Screenshot = step.Screenshot is null ? null : Path.GetFileName(step.Screenshot) }),
                    handlers: handlers, baseDirectory: Path.GetDirectoryName(flowPath), debugger: debug);
                _result = runner.RunAsync(flow, vars, _cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                _result = new FlowResult(false, "Cancelled.", new Dictionary<string, object?>(), TimeSpan.Zero, []);
            }
            catch (Exception ex)
            {
                _result = new FlowResult(false, ex.Message, new Dictionary<string, object?>(), TimeSpan.Zero, []);
            }
            Done = true;
            Publish("done", Summary());
            _cts.Dispose();
        }) { IsBackground = true, Name = $"rpa-run-{id}" };
        thread.Start();
    }

    public object Summary() => new
    {
        id, flow = flow.Name, file = Path.GetFileName(flowPath), started = Started, done = Done,
        success = _result?.Success, error = _result?.Error, elapsedMs = (long?)_result?.Elapsed.TotalMilliseconds,
        variables = _result?.Variables.ToDictionary(kv => kv.Key, kv => Variables.ToText(kv.Value)),
    };

    public object Snapshot()
    {
        lock (_lock) return new { summary = Summary(), events = _events.ToList() };
    }

    /// <summary>All events so far, then new ones as they happen, until the run is done.</summary>
    public async IAsyncEnumerable<RunEvent> Events([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var sent = 0;
        while (true)
        {
            RunEvent[] batch;
            Task changed;
            lock (_lock)
            {
                batch = _events.GetRange(sent, _events.Count - sent).ToArray();
                changed = _changed.Task;
            }
            foreach (var e in batch) yield return e;
            sent += batch.Length;
            if (batch.Length > 0 && batch[^1].Kind == "done") yield break;
            await changed.WaitAsync(ct);
        }
    }

    private void Publish(string kind, object data)
    {
        TaskCompletionSource old;
        lock (_lock)
        {
            _events.Add(new RunEvent(kind, data));
            old = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        old.TrySetResult();
    }
}
