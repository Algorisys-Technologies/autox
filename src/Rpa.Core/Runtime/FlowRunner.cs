using System.Diagnostics;
using Rpa.Core.Drivers;
using Rpa.Core.Flows;
using Rpa.Core.Selectors;

namespace Rpa.Core.Runtime;

/// <summary>
/// Interprets a <see cref="Flow"/>. Selector values and texts are interpolated with <c>${var}</c> before use.
/// Every step is recorded in <see cref="FlowResult.Steps"/>. With <paramref name="artifactsDirectory"/> set,
/// the screen is captured when a step fails.
/// </summary>
public sealed class FlowRunner(SelectorEngine engine, IDesktop desktop, Action<string>? log = null, string? artifactsDirectory = null,
    Action<StepRecord>? onStep = null, IEnumerable<IStepHandler>? handlers = null, string? baseDirectory = null,
    IFlowDebugger? debugger = null)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly Action<string> _log = log ?? (_ => { });
    private List<StepRecord> _records = [];
    private readonly List<IStepHandler> _handlers = handlers?.ToList() ?? [];
    private readonly string _baseDirectory = baseDirectory ?? Environment.CurrentDirectory;

    /// <param name="inputs">Text values that override the flow's variables (--var, job variables).</param>
    /// <param name="objects">Structured values, e.g. the orchestrator's "secrets" object.</param>
    public async Task<FlowResult> RunAsync(Flow flow, IReadOnlyDictionary<string, string>? inputs = null, CancellationToken ct = default,
        IReadOnlyDictionary<string, object?>? objects = null)
    {
        var vars = new Variables();
        foreach (var (k, v) in flow.Variables) vars[k] = Variables.FromJson(v);
        if (inputs is not null) foreach (var (k, v) in inputs) vars[k] = v;
        if (objects is not null) foreach (var (k, v) in objects) vars[k] = v;

        _records = [];
        var sw = Stopwatch.StartNew();
        try
        {
            await RunStepsAsync(flow.Steps, vars, depth: 0, prefix: "", pathPrefix: "", ct);
            return new FlowResult(true, null, vars.All, sw.Elapsed, _records);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new FlowResult(false, ex.Message, vars.All, sw.Elapsed, _records);
        }
    }

    /// <param name="prefix">Run-result id prefix ("3." for children of step 3; ids count from 1).</param>
    /// <param name="pathPrefix">JSON path prefix ("2.then." for the then-list of the third top-level step; indexes from 0).</param>
    private async Task RunStepsAsync(List<FlowStep> steps, Variables vars, int depth, string prefix, string pathPrefix, CancellationToken ct)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var id = prefix + (i + 1);
            var path = pathPrefix + i;
            var type = StepType(step);
            if (debugger is not null) await debugger.BeforeStepAsync(new StepPosition(id, path, type, step.Label, depth), vars, ct);
            var name = $"{new string(' ', depth * 2)}[{id}] {type}{(step.Label is null ? "" : $" \"{step.Label}\"")}";
            var sw = Stopwatch.StartNew();
            try
            {
                await RunStepAsync(step, vars, depth, id + ".", path, ct);
                Record(new StepRecord(id, type, step.Label, StepStatus.Ok, sw.Elapsed, null, null, path));
                _log($"{name} ok ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Capture only where the failure happened, not again in each enclosing if/loop.
                var screenshot = ex is StepFailedException ? null : Capture(id);
                var status = step.ContinueOnError ? StepStatus.FailedContinued : StepStatus.Failed;
                Record(new StepRecord(id, type, step.Label, status, sw.Elapsed, ex.Message, screenshot, path));
                if (!step.ContinueOnError) throw new StepFailedException(name, ex) { StepId = id, StepType = type };
                _log($"{name} FAILED, continuing: {ex.Message}");
            }
        }
    }

    private void Record(StepRecord r)
    {
        _records.Add(r);
        onStep?.Invoke(r);
    }

    private string? Capture(string stepId)
    {
        if (artifactsDirectory is null) return null;
        try
        {
            Directory.CreateDirectory(artifactsDirectory);
            var path = Path.Combine(artifactsDirectory, $"step-{stepId.Replace('.', '_')}-failed.png");
            desktop.Screenshot(path);
            return path;
        }
        catch (Exception ex)
        {
            _log($"  (screenshot failed: {ex.Message})");
            return null;
        }
    }

    private async Task RunStepAsync(FlowStep step, Variables vars, int depth, string childPrefix, string path, CancellationToken ct)
    {
        var timeout = step.Timeout ?? DefaultTimeout;
        switch (step)
        {
            case LaunchStep s:
                desktop.Launch(vars.Interpolate(s.Path), s.Arguments is null ? null : vars.Interpolate(s.Arguments),
                    s.WorkingDirectory is null ? null : vars.Interpolate(s.WorkingDirectory));
                break;

            case WaitStep { For: null }:
                await Task.Delay(timeout, ct);
                break;

            case WaitStep s:
                await engine.FindAsync(Interpolate(s.For!, vars), timeout, ct);
                break;

            case ClickStep { Target: { } target } s:
            {
                if (s.At is not null) throw new InvalidOperationException("A click step takes either target, or window and at, not both.");
                var f = await FindActiveAsync(target, vars, timeout, ct);
                f.Element.Click(ParseButton(s.Button), s.Double);
                break;
            }

            case ClickStep s:
            {
                if (s.Window is null || s.At is null) throw new InvalidOperationException("A click step needs a target, or a window and at (\"x,y\").");
                var (x, y) = ParsePoint(vars.Interpolate(s.At));
                var w = await ActivateWindowAsync(s.Window, vars, timeout, "click", ct);
                desktop.ClickAt(w.Handle, x, y, ParseButton(s.Button), s.Double);
                break;
            }

            case TypeTextStep { Target: { } target } s:
            {
                var f = await FindActiveAsync(target, vars, timeout, ct);
                var text = vars.Interpolate(s.Text);
                f.Element.SetText(s.ClearFirst ?? true ? text : (f.Element.GetText() ?? "") + text);
                break;
            }

            case TypeTextStep s:
            {
                // No target: real keystrokes into the focused control, e.g. after "press Tab".
                if (s.Window is not null) await ActivateWindowAsync(s.Window, vars, timeout, "typeText", ct);
                if (s.ClearFirst ?? false) desktop.PressKeys(KeyChord.ParseSequence("Home Shift+End Delete"));
                desktop.TypeText(vars.Interpolate(s.Text));
                break;
            }

            case GetTextStep s:
            {
                var f = await engine.FindAsync(Interpolate(s.Target, vars), timeout, ct);
                vars[s.Into] = f.Element.GetText() ?? string.Empty;
                break;
            }

            case IfStep s:
                var then = Condition.Evaluate(s.Condition, vars);
                await RunStepsAsync(then ? s.Then : s.Else, vars, depth + 1, childPrefix, path + (then ? ".then." : ".else."), ct);
                break;

            case LoopStep s:
            {
                var items = vars[s.Over] switch
                {
                    List<object?> l => l,
                    string str => str.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Cast<object?>().ToList(),
                    var other => throw new InvalidOperationException($"Variable '{s.Over}' is not a list (got {other?.GetType().Name ?? "null"})."),
                };
                foreach (var item in items)
                {
                    vars[s.As] = item;
                    await RunStepsAsync(s.Body, vars, depth + 1, childPrefix, path + ".body.", ct);
                }
                break;
            }

            case SetStep s:
                vars[s.Name] = vars.Interpolate(s.Value);
                break;

            case LogStep s:
                _log($"{new string(' ', depth * 2)}  > {vars.Interpolate(s.Message)}");
                break;

            case AssertStep s:
                if (!Condition.Evaluate(s.Condition, vars))
                    throw new AssertionFailedException(s.Message is null ? $"Assertion failed: {s.Condition}" : vars.Interpolate(s.Message));
                break;

            case PressStep s:
            {
                var chords = KeyChord.ParseSequence(vars.Interpolate(s.Keys));
                if (s.Window is not null) await ActivateWindowAsync(s.Window, vars, timeout, "press", ct);
                desktop.PressKeys(chords);
                break;
            }

            case TryStep s:
            {
                try
                {
                    await RunStepsAsync(s.Body, vars, depth + 1, childPrefix, path + ".try.", ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && s.Catch is not null)
                {
                    MarkHandled(childPrefix);
                    vars[s.ErrorInto] = ErrorInfo(ex);
                    _log($"{new string(' ', depth * 2)}  caught: {RootMessage(ex)}");
                    await RunStepsAsync(s.Catch, vars, depth + 1, childPrefix, path + ".catch.", ct);
                }
                finally
                {
                    // Runs after success, after catch, and when the error is passed on (no catch, or catch failed).
                    if (s.Finally.Count > 0 && !ct.IsCancellationRequested) await RunStepsAsync(s.Finally, vars, depth + 1, childPrefix, path + ".finally.", ct);
                }
                break;
            }

            case RetryStep s:
            {
                if (s.Times < 1) throw new InvalidOperationException("retry needs times >= 1.");
                for (var attempt = 1; ; attempt++)
                {
                    vars["attempt"] = (double)attempt;
                    try
                    {
                        await RunStepsAsync(s.Body, vars, depth + 1, childPrefix, path + ".body.", ct);
                        break;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && attempt < s.Times)
                    {
                        MarkHandled(childPrefix);
                        _log($"{new string(' ', depth * 2)}  attempt {attempt}/{s.Times} failed: {RootMessage(ex)}; retrying in {s.Delay.TotalSeconds:0.#} s");
                        await Task.Delay(s.Delay, ct);
                    }
                }
                break;
            }

            case FailStep s:
                throw new FlowFailedException(vars.Interpolate(s.Message));

            case CloseStep s:
                foreach (var w in engine.MatchWindows(Interpolate(new Selector { Window = s.Window }, vars).Window).ToList())
                    desktop.Close(w.Handle);
                break;

            default:
                var handler = _handlers.FirstOrDefault(h => h.CanHandle(step))
                    ?? throw new NotSupportedException($"Step type '{StepType(step)}' needs a handler that this robot does not have.");
                await handler.ExecuteAsync(step, new StepContext
                {
                    Variables = vars, Desktop = desktop, Engine = engine, BaseDirectory = _baseDirectory, Timeout = timeout, Log = _log,
                }, ct);
                break;
        }
    }

    /// <summary>Failures inside a try or retry that were handled: Failed becomes FailedHandled.</summary>
    private void MarkHandled(string childPrefix)
    {
        for (var i = 0; i < _records.Count; i++)
            if (_records[i] is { Status: StepStatus.Failed } r && r.Id.StartsWith(childPrefix, StringComparison.Ordinal))
                _records[i] = r with { Status = StepStatus.FailedHandled };
    }

    /// <summary>The error object for a catch list: message (the root cause), step (id of the failing step) and type.</summary>
    private static Dictionary<string, object?> ErrorInfo(Exception ex)
    {
        StepFailedException? deepest = null;
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is StepFailedException sf) deepest = sf;
        return new(StringComparer.OrdinalIgnoreCase)
        {
            ["message"] = RootMessage(ex),
            ["step"] = deepest?.StepId,
            ["type"] = deepest?.StepType,
        };
    }

    private static string RootMessage(Exception ex)
    {
        var e = ex;
        while (e is StepFailedException && e.InnerException is not null) e = e.InnerException;
        return e.Message;
    }

    /// <summary>Waits for a window matching <paramref name="window"/>, then brings it to the foreground.</summary>
    private async Task<WindowRef> ActivateWindowAsync(WindowMatch window, Variables vars, TimeSpan timeout, string stepType, CancellationToken ct)
    {
        var match = Interpolate(new Selector { Window = window }, vars).Window;
        var deadline = DateTime.UtcNow + timeout;
        WindowRef? w;
        while ((w = engine.MatchWindows(match).FirstOrDefault()) is null)
        {
            if (DateTime.UtcNow >= deadline) throw new InvalidOperationException($"No window matches the {stepType} step's window.");
            await Task.Delay(SelectorEngine.PollInterval, ct);
        }
        desktop.Activate(w.Handle);
        return w;
    }

    /// <summary>"x,y" with integer pixels, e.g. "120,45".</summary>
    internal static (int X, int Y) ParsePoint(string at)
    {
        var parts = at.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 2
            && int.TryParse(parts[0], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var x)
            && int.TryParse(parts[1], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var y))
            return (x, y);
        throw new FormatException($"'at' must be \"x,y\" in pixels, e.g. \"120,45\" (got \"{at}\").");
    }

    /// <summary>Find, then activate the owning window so real input (mouse, keyboard) lands in it.</summary>
    private async Task<SelectorEngine.Found> FindActiveAsync(Selector target, Variables vars, TimeSpan timeout, CancellationToken ct)
    {
        var f = await engine.FindAsync(Interpolate(target, vars), timeout, ct);
        desktop.Activate(f.Window.Handle);
        return f;
    }

    private static Selector Interpolate(Selector s, Variables vars) => s with
    {
        Window = new WindowMatch
        {
            Title = s.Window.Title is null ? null : vars.Interpolate(s.Window.Title),
            Class = s.Window.Class is null ? null : vars.Interpolate(s.Window.Class),
            Process = s.Window.Process is null ? null : vars.Interpolate(s.Window.Process),
        },
        Paths = s.Paths.Select(p => p with
        {
            Steps = p.Steps.Select(st => st with
            {
                Match = st.Match.ToDictionary(kv => kv.Key, kv => vars.Interpolate(kv.Value)),
            }).ToList(),
        }).ToList(),
    };

    private static MouseButton ParseButton(string b) => b.ToLowerInvariant() switch
    {
        "right" => MouseButton.Right,
        "middle" => MouseButton.Middle,
        _ => MouseButton.Left,
    };

    private static string StepType(FlowStep s) => s.GetType().Name.Replace("Step", "") switch
    {
        "TypeText" => "typeText",
        "GetText" => "getText",
        var n => char.ToLowerInvariant(n[0]) + n[1..],
    };
}

public sealed record FlowResult(bool Success, string? Error, IReadOnlyDictionary<string, object?> Variables, TimeSpan Elapsed,
    IReadOnlyList<StepRecord> Steps);

/// <summary>One executed step. <see cref="Id"/> is its position, e.g. "3.2" = second step inside the third.
/// <see cref="Path"/> locates it in the flow's JSON: "2.then.1" (indexes from 0, with branch names).</summary>
public sealed record StepRecord(string Id, string Type, string? Label, StepStatus Status, TimeSpan Elapsed, string? Error, string? Screenshot,
    string? Path = null);

/// <summary>FailedContinued: continueOnError. FailedHandled: the failure was handled by an enclosing try or retry.</summary>
public enum StepStatus { Ok, Failed, FailedContinued, FailedHandled }

public sealed class StepFailedException(string step, Exception inner) : Exception($"{step.Trim()} failed: {inner.Message}", inner)
{
    public string? StepId { get; init; }
    public string? StepType { get; init; }
}

/// <summary>Raised by the fail step.</summary>
public sealed class FlowFailedException(string message) : Exception(message);

public sealed class AssertionFailedException(string message) : Exception(message);
