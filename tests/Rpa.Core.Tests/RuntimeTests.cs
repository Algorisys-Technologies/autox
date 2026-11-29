using Rpa.Core.Drivers;
using Rpa.Core.Flows;
using Rpa.Core.Runtime;

namespace Rpa.Core.Tests;

public class ConditionTests
{
    private static Variables V(params (string K, object? V)[] kv)
    {
        var v = new Variables();
        foreach (var (k, val) in kv) v[k] = val;
        return v;
    }

    [Theory]
    [InlineData("${n} > 100", true)]
    [InlineData("${n}>=150.5", true)]
    [InlineData("${n} < 100", false)]
    [InlineData("${s} == 'Status: saved'", true)]
    [InlineData("${s} contains saved", true)]
    [InlineData("${s} startsWith 'status:'", true)]
    [InlineData(@"${s} matches '^Status: \w+$'", true)]
    [InlineData(@"${s} matches '^saved'", false)]
    [InlineData("${s} != \"x\" && ${n} > 1", true)]
    [InlineData("${empty} || ${flag}", true)]
    [InlineData("!${flag}", false)]
    [InlineData("${empty}", false)]
    [InlineData("${amount} == 1200", true)]
    public void Evaluates(string expr, bool expected)
    {
        var vars = V(("n", 150.5), ("s", "Status: saved"), ("empty", ""), ("flag", true), ("amount", "1,200.00"));
        Assert.Equal(expected, Condition.Evaluate(expr, vars));
    }

    [Fact]
    public void Undefined_variable_throws() =>
        Assert.Throws<KeyNotFoundException>(() => Condition.Evaluate("${nope} == 1", new Variables()));

    [Fact]
    public void Interpolate_and_escape()
    {
        var vars = V(("a", "Ada"), ("n", 2.0));
        Assert.Equal("Hi Ada x2 ${a}", vars.Interpolate("Hi ${a} x${n} $${a}"));
    }
}

public class FlowRunnerTests
{
    private sealed class FakeDesktop : IDesktop
    {
        public List<WindowRef> Open { get; } = [];
        public List<string> Launched { get; } = [];
        public List<nint> Activated { get; } = [];
        public Action<string>? OnLaunch;
        public IReadOnlyList<WindowRef> Windows() => Open;
        public int Launch(string path, string? arguments, string? workingDirectory) { Launched.Add(path); OnLaunch?.Invoke(path); return 42; }
        public void Activate(nint windowHandle) => Activated.Add(windowHandle);
        public void Close(nint windowHandle) => Open.RemoveAll(w => w.Handle == windowHandle);
        public List<string> Pressed { get; } = [];
        /// <summary>Keyboard and mouse input in order: "key:Tab", "type:Ada", "click:7@120,45 Right x2".</summary>
        public List<string> Input { get; } = [];
        public void PressKeys(IReadOnlyList<KeyChord> chords)
        {
            Pressed.AddRange(chords.Select(c => c.Text));
            Input.AddRange(chords.Select(c => $"key:{c.Text}"));
        }
        public void TypeText(string text) => Input.Add($"type:{text}");
        public void ClickAt(nint windowHandle, int x, int y, MouseButton button, bool doubleClick) =>
            Input.Add($"click:{windowHandle}@{x},{y} {button}{(doubleClick ? " x2" : "")}");
        public List<string> Screenshots { get; } = [];
        public void Screenshot(string path) { Screenshots.Add(path); File.WriteAllBytes(path, []); }
    }

    /// <summary>In-memory element with editable text and click counting.</summary>
    private sealed class Mem(string role, string name, params Mem[] kids) : IUiElement
    {
        public string Text = "";
        public int Clicks;
        public Action? OnClick;
        public string Driver => "mem";
        public ElementInfo Info => new() { Role = role, Name = name, Text = Text };
        public IEnumerable<IUiElement> Children() => kids;
        public void Click(MouseButton button = MouseButton.Left, bool doubleClick = false) { Clicks++; OnClick?.Invoke(); }
        public void SetText(string text) => Text = text;
        public string? GetText() => Text;
        public void Focus() { }
    }

    private sealed class MemDriver(Dictionary<nint, Mem> roots) : IAutomationDriver
    {
        public string Name => "mem";
        public int Priority => 0;
        public DriverFit Probe(nint windowHandle) => roots.ContainsKey(windowHandle) ? DriverFit.Full : DriverFit.None;
        public IUiElement? GetRoot(nint windowHandle) => roots.GetValueOrDefault(windowHandle);
    }

    private readonly Mem _first = new("edit", "First");
    private readonly Mem _save = new("button", "Save");
    private readonly Mem _status = new("text", "Status") { Text = "Status: ready" };
    private readonly FakeDesktop _desktop = new();
    private readonly FlowRunner _runner;
    private readonly List<string> _log = [];

    public FlowRunnerTests()
    {
        var root = new Mem("window", "Main", _first, _save, _status);
        _save.OnClick = () => _status.Text = $"Status: saved {_first.Text}";
        var registry = new DriverRegistry().Add(new MemDriver(new() { [7] = root }));
        _runner = new FlowRunner(new SelectorEngine(registry, _desktop), _desktop, _log.Add);
        // The app's window "appears" when it is launched.
        _desktop.OnLaunch = _ => _desktop.Open.Add(new WindowRef(7, "RPA Fixture - Test", "TestForm", "fixture.exe", 42));
    }

    private const string FlowJson = """
    {
      "name": "t",
      "variables": { "first": "Ada", "people": ["Ada", "Grace"] },
      "steps": [
        { "type": "launch", "path": "fixture.exe" },
        { "type": "wait", "timeout": "00:00:02", "for": { "window": { "title": "RPA Fixture*" }, "paths": [{ "driver": "mem" }] } },
        { "type": "loop", "over": "people", "as": "p", "body": [
            { "type": "typeText", "text": "${p}", "target": { "window": { "process": "fixture.exe" },
              "paths": [{ "driver": "mem", "steps": [{ "match": { "role": "edit" } }] }] } },
            { "type": "click", "target": { "window": { "process": "fixture.exe" },
              "paths": [{ "driver": "mem", "steps": [{ "match": { "name": "Save" } }] }] } }
        ]},
        { "type": "getText", "into": "status", "target": { "window": { "class": "TestForm" },
          "paths": [{ "driver": "mem", "steps": [{ "match": { "name": "Status" } }] }] } },
        { "type": "if", "condition": "${status} contains Grace",
          "then": [ { "type": "set", "name": "result", "value": "ok:${status}" } ],
          "else": [ { "type": "set", "name": "result", "value": "bad" } ] },
        { "type": "assert", "condition": "${result} startsWith ok" },
        { "type": "press", "keys": "Ctrl+S Enter", "window": { "title": "RPA Fixture*" } },
        { "type": "log", "message": "done ${result}" },
        { "type": "close", "window": { "title": "RPA Fixture*" } }
      ]
    }
    """;

    [Fact]
    public async Task Runs_full_flow()
    {
        var result = await _runner.RunAsync(Flow.FromJson(FlowJson), ct: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal("ok:Status: saved Grace", result.Variables["result"]);
        Assert.Equal(2, _save.Clicks);
        Assert.Equal(["fixture.exe"], _desktop.Launched);
        Assert.All(_desktop.Activated, h => Assert.Equal(7, h));
        Assert.Contains(_log, l => l.Contains("> done ok:"));
        Assert.Empty(_desktop.Open);   // closed
        Assert.Equal(["Ctrl+S", "Enter"], _desktop.Pressed);
    }

    [Fact]
    public async Task Types_into_the_focused_control_after_tab()
    {
        _desktop.OnLaunch!("x");
        var flow = Flow.FromJson("""
        { "name": "t", "variables": { "name": "Ada" }, "steps": [
          { "type": "press", "keys": "Tab Tab", "window": { "title": "RPA Fixture*" } },
          { "type": "typeText", "text": "${name}", "window": { "title": "RPA Fixture*" } },
          { "type": "press", "keys": "Tab" },
          { "type": "typeText", "text": "x", "clearFirst": true } ] }
        """);
        var r = await _runner.RunAsync(flow, ct: TestContext.Current.CancellationToken);
        Assert.True(r.Success, r.Error);
        Assert.Equal(["key:Tab", "key:Tab", "type:Ada", "key:Tab", "key:Home", "key:Shift+End", "key:Delete", "type:x"], _desktop.Input);
        Assert.Equal([7, 7], _desktop.Activated);   // the steps with a window brought it to the front
        Assert.Equal("", _first.Text);              // no element was touched
    }

    [Fact]
    public async Task Clicks_a_point_in_a_window()
    {
        _desktop.OnLaunch!("x");
        var flow = Flow.FromJson("""
        { "name": "t", "variables": { "px": "120" }, "steps": [
          { "type": "click", "window": { "title": "RPA Fixture*" }, "at": "${px}, 45" },
          { "type": "click", "window": { "title": "RPA Fixture*" }, "at": "-3,0", "button": "right", "double": true } ] }
        """);
        var r = await _runner.RunAsync(flow, ct: TestContext.Current.CancellationToken);
        Assert.True(r.Success, r.Error);
        Assert.Equal(["click:7@120,45 Left", "click:7@-3,0 Right x2"], _desktop.Input);
        Assert.Equal([7, 7], _desktop.Activated);
    }

    [Theory]
    [InlineData("""{ "type": "click" }""", "needs a target, or a window and at")]
    [InlineData("""{ "type": "click", "window": { "title": "RPA*" } }""", "needs a target, or a window and at")]
    [InlineData("""{ "type": "click", "window": { "title": "RPA*" }, "at": "12" }""", "'at' must be")]
    [InlineData("""{ "type": "click", "window": { "title": "RPA*" }, "at": "1.5,2" }""", "'at' must be")]
    [InlineData("""{ "type": "click", "at": "1,2", "target": { "window": {}, "paths": [{ "driver": "mem" }] } }""", "not both")]
    [InlineData("""{ "type": "click", "timeout": "00:00:00.200", "window": { "title": "Nope*" }, "at": "1,2" }""", "No window matches the click step")]
    public async Task Bad_click_steps_fail_clearly(string step, string error)
    {
        _desktop.OnLaunch!("x");
        var r = await _runner.RunAsync(Flow.FromJson($$"""{ "name": "t", "steps": [ {{step}} ] }"""), ct: TestContext.Current.CancellationToken);
        Assert.False(r.Success);
        Assert.Contains(error, r.Error);
        Assert.Empty(_desktop.Input);
    }

    private Task<FlowResult> Run(string stepsJson) =>
        _runner.RunAsync(Flow.FromJson($$"""{ "name": "t", "steps": {{stepsJson}} }"""), ct: TestContext.Current.CancellationToken);

    [Fact]
    public async Task Try_catches_runs_finally_and_marks_the_failure_handled()
    {
        var r = await Run("""
        [ { "type": "try",
            "try": [ { "type": "set", "name": "a", "value": "1" },
                     { "type": "fail", "label": "boom", "message": "no stock for ${a}" },
                     { "type": "set", "name": "never", "value": "x" } ],
            "catch": [ { "type": "set", "name": "caught", "value": "${error.message}|${error.step}|${error.type}" } ],
            "finally": [ { "type": "set", "name": "cleaned", "value": "yes" } ] },
          { "type": "set", "name": "after", "value": "ok" } ]
        """);
        Assert.True(r.Success, r.Error);
        Assert.Equal("no stock for 1|1.2|fail", r.Variables["caught"]);
        Assert.Equal("yes", r.Variables["cleaned"]);
        Assert.Equal("ok", r.Variables["after"]);
        Assert.False(r.Variables.ContainsKey("never"));
        Assert.Equal(StepStatus.FailedHandled, r.Steps.Single(x => x.Label == "boom").Status);
        Assert.DoesNotContain(r.Steps, x => x.Status == StepStatus.Failed);
    }

    [Fact]
    public async Task Try_without_catch_runs_finally_and_passes_the_error_on()
    {
        var r = await Run("""
        [ { "type": "try", "try": [ { "type": "fail", "message": "bad row" } ],
            "finally": [ { "type": "set", "name": "cleaned", "value": "yes" } ] },
          { "type": "set", "name": "after", "value": "x" } ]
        """);
        Assert.False(r.Success);
        Assert.Contains("bad row", r.Error);
        Assert.Equal("yes", r.Variables["cleaned"]);
        Assert.False(r.Variables.ContainsKey("after"));
    }

    [Fact]
    public async Task Failing_catch_still_runs_finally()
    {
        var r = await Run("""
        [ { "type": "try", "try": [ { "type": "fail", "message": "first" } ],
            "catch": [ { "type": "fail", "message": "rethrown: ${error.message}" } ],
            "finally": [ { "type": "set", "name": "cleaned", "value": "yes" } ] } ]
        """);
        Assert.False(r.Success);
        Assert.Contains("rethrown: first", r.Error);
        Assert.Equal("yes", r.Variables["cleaned"]);
    }

    [Fact]
    public async Task Retry_reruns_until_success()
    {
        var r = await Run("""
        [ { "type": "retry", "times": 3, "delay": "00:00:00.010", "body": [
              { "type": "set", "name": "seen", "value": "${attempt}" },
              { "type": "assert", "label": "third time lucky", "condition": "${attempt} >= 3" } ] } ]
        """);
        Assert.True(r.Success, r.Error);
        Assert.Equal("3", r.Variables["seen"]);
        Assert.Equal(2, r.Steps.Count(x => x.Label == "third time lucky" && x.Status == StepStatus.FailedHandled));
        Assert.Contains(_log, l => l.Contains("attempt 2/3 failed"));
    }

    [Fact]
    public async Task Retry_passes_on_the_last_failure()
    {
        var r = await Run("""
        [ { "type": "retry", "times": 2, "delay": "00:00:00.010", "body": [ { "type": "fail", "message": "down ${attempt}" } ] } ]
        """);
        Assert.False(r.Success);
        Assert.Contains("down 2", r.Error);
        Assert.Single(r.Steps, x => x.Status == StepStatus.FailedHandled);
        Assert.Contains(r.Steps, x => x.Type == "fail" && x.Status == StepStatus.Failed);
    }

    [Fact]
    public async Task Retry_around_a_missing_element_then_catch()
    {
        _desktop.OnLaunch!("x");
        var r = await Run("""
        [ { "type": "try",
            "try": [ { "type": "retry", "times": 2, "delay": "00:00:00.010", "body": [
                { "type": "click", "timeout": "00:00:00.100",
                  "target": { "window": { "title": "RPA*" }, "paths": [{ "driver": "mem", "steps": [{ "match": { "name": "Missing" } }] }] } } ] } ],
            "catch": [ { "type": "set", "name": "why", "value": "${error.type}: ${error.message}" } ] } ]
        """);
        Assert.True(r.Success, r.Error);
        Assert.StartsWith("click: Element not found", (string)r.Variables["why"]!);
    }

    [Fact]
    public async Task Inputs_override_variables()
    {
        _desktop.OnLaunch!("x");
        var flow = Flow.FromJson("""
        { "name": "t", "variables": { "first": "Ada" }, "steps": [
          { "type": "typeText", "text": "${first}",
            "target": { "window": {}, "paths": [{ "driver": "mem", "steps": [{ "match": { "role": "edit" } }] }] } } ] }
        """);
        var r = await _runner.RunAsync(flow, new Dictionary<string, string> { ["first"] = "Grace" }, TestContext.Current.CancellationToken);
        Assert.True(r.Success, r.Error);
        Assert.Equal("Grace", _first.Text);
    }

    [Fact]
    public async Task Missing_element_fails_with_step_name_after_timeout()
    {
        _desktop.OnLaunch!("x");
        var flow = Flow.FromJson("""
        { "name": "t", "steps": [
          { "type": "click", "label": "Press OK", "timeout": "00:00:00.300",
            "target": { "window": { "title": "RPA*" }, "paths": [{ "driver": "mem", "steps": [{ "match": { "name": "OK" } }] }] } } ] }
        """);
        var r = await _runner.RunAsync(flow, ct: TestContext.Current.CancellationToken);
        Assert.False(r.Success);
        Assert.Contains("Press OK", r.Error);
        Assert.Contains("not found", r.Error);
    }

    [Fact]
    public async Task Failure_is_recorded_with_one_screenshot_at_the_failing_step()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rpa-test-" + Guid.NewGuid().ToString("N"));
        var runner = new FlowRunner(new SelectorEngine(new DriverRegistry(), _desktop), _desktop, artifactsDirectory: dir);
        var flow = Flow.FromJson("""
        { "name": "t", "steps": [
          { "type": "set", "name": "x", "value": "1" },
          { "type": "if", "condition": "${x} == 1", "then": [
              { "type": "log", "message": "inside" },
              { "type": "assert", "label": "must fail", "condition": "${x} == 2" } ] } ] }
        """);
        try
        {
            var r = await runner.RunAsync(flow, ct: TestContext.Current.CancellationToken);
            Assert.False(r.Success);
            Assert.Equal(["1", "2.1", "2.2", "2"], r.Steps.Select(s => s.Id));
            var failed = r.Steps.Single(s => s.Id == "2.2");
            Assert.Equal(StepStatus.Failed, failed.Status);
            Assert.Equal("must fail", failed.Label);
            Assert.NotNull(failed.Screenshot);
            Assert.Null(r.Steps.Single(s => s.Id == "2").Screenshot);   // the enclosing if does not capture again
            Assert.Single(_desktop.Screenshots);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class BrokenDriver : IAutomationDriver
    {
        public string Name => "broken";
        public int Priority => 0;
        public DriverFit Probe(nint windowHandle) => DriverFit.Partial;
        public IUiElement? GetRoot(nint windowHandle) => throw new InvalidOperationException("injection blocked");
    }

    [Fact]
    public async Task Not_found_explains_driver_errors_and_window_count()
    {
        _desktop.OnLaunch!("x");
        var engine = new SelectorEngine(new DriverRegistry().Add(new BrokenDriver()), _desktop);
        var sel = Selectors.Selector.FromJson("""{ "window": { "title": "RPA*" }, "paths": [{ "driver": "broken" }] }""");
        var ex = await Assert.ThrowsAsync<ElementNotFoundException>(() => engine.FindAsync(sel, TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken));
        Assert.Contains("1 matching window", ex.Message);
        Assert.Contains("broken: injection blocked", ex.Message);

        var none = Selectors.Selector.FromJson("""{ "window": { "title": "Nope*" }, "paths": [{ "driver": "broken" }] }""");
        var ex2 = await Assert.ThrowsAsync<ElementNotFoundException>(() => engine.FindAsync(none, TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken));
        Assert.Contains("no matching window", ex2.Message);
    }

    [Fact]
    public async Task ContinueOnError_keeps_going()
    {
        var flow = Flow.FromJson("""
        { "name": "t", "steps": [
          { "type": "assert", "condition": "false", "continueOnError": true },
          { "type": "set", "name": "after", "value": "yes" } ] }
        """);
        var r = await _runner.RunAsync(flow, ct: TestContext.Current.CancellationToken);
        Assert.True(r.Success, r.Error);
        Assert.Equal("yes", r.Variables["after"]);
    }
}
