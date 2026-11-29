using Rpa.Core.Drivers;
using Rpa.Core.Flows;
using Rpa.Core.Runtime;

namespace Rpa.Core.Tests;

public class DebuggerTests
{
    private sealed class NoDesktop : IDesktop
    {
        public IReadOnlyList<WindowRef> Windows() => [];
        public int Launch(string path, string? arguments, string? workingDirectory) => 0;
        public void Activate(nint windowHandle) { }
        public void Close(nint windowHandle) { }
        public void PressKeys(IReadOnlyList<KeyChord> chords) { }
        public void Screenshot(string path) { }
    }

    // 0 set i, 1 loop (body: 0 set x, 1 if (then: 0 log)), 2 log end
    private static readonly Flow Sample = Flow.FromJson("""
    { "name": "d", "variables": { "items": ["a", "b"] }, "steps": [
      { "type": "set", "name": "i", "value": "0" },
      { "type": "loop", "over": "items", "as": "it", "body": [
          { "type": "set", "name": "x", "value": "${it}" },
          { "type": "if", "condition": "${it} == b", "then": [ { "type": "log", "message": "b!" } ] } ] },
      { "type": "log", "message": "end" } ] }
    """);

    /// <summary>Runs the sample, answering each pause with the next scripted command. Returns the paused paths.</summary>
    private static async Task<(List<string> Paths, FlowResult Result)> Run(DebugSession dbg, params DebugCommand[] script)
    {
        var paths = new List<string>();
        var next = 0;
        dbg.Paused += p =>
        {
            paths.Add(p.Position.Path);
            dbg.Send(next < script.Length ? script[next++] : DebugCommand.Continue);
        };
        var desktop = new NoDesktop();
        var runner = new FlowRunner(new SelectorEngine(new DriverRegistry(), desktop), desktop, debugger: dbg);
        var r = await runner.RunAsync(Sample, ct: TestContext.Current.CancellationToken);
        return (paths, r);
    }

    [Fact]
    public async Task Breakpoints_pause_on_every_loop_iteration()
    {
        var (paths, r) = await Run(new DebugSession(["1.body.0", "1.body.1.then.0"]));
        Assert.True(r.Success, r.Error);
        Assert.Equal(["1.body.0", "1.body.0", "1.body.1.then.0"], paths);
    }

    [Fact]
    public async Task Step_into_visits_every_step()
    {
        var (paths, _) = await Run(new DebugSession(stopAtStart: true), Enumerable.Repeat(DebugCommand.StepInto, 20).ToArray());
        Assert.Equal(["0", "1", "1.body.0", "1.body.1", "1.body.0", "1.body.1", "1.body.1.then.0", "2"], paths);
    }

    [Fact]
    public async Task Step_over_skips_children()
    {
        var (paths, _) = await Run(new DebugSession(stopAtStart: true), Enumerable.Repeat(DebugCommand.StepOver, 20).ToArray());
        Assert.Equal(["0", "1", "2"], paths);
    }

    [Fact]
    public async Task Step_out_leaves_the_current_list()
    {
        // The breakpoint still fires on the next iteration; stepping out from there reaches the step after the loop.
        var (paths, _) = await Run(new DebugSession(["1.body.0"]), DebugCommand.StepOut, DebugCommand.StepOut);
        Assert.Equal(["1.body.0", "1.body.0", "2"], paths);
    }

    [Fact]
    public async Task Run_records_paths_and_pause_shows_variables()
    {
        var dbg = new DebugSession(["1.body.1"]);
        DebugPause? seen = null;
        dbg.Paused += p => seen ??= p;
        var (_, r) = await Run(dbg);
        Assert.Equal("1.body.1", seen!.Position.Path);
        Assert.Equal("2.2", seen.Position.Id);   // run ids count from 1, paths from 0
        Assert.Equal("breakpoint", seen.Reason);
        Assert.Equal("a", seen.Variables["x"]);
        Assert.Contains(r.Steps, s => s.Id == "2.2" && s.Path == "1.body.1");
    }

    [Fact]
    public async Task Paused_run_can_evaluate_and_change_variables()
    {
        var dbg = new DebugSession(["2"]);
        string? evaluated = null;
        dbg.Paused += p =>
        {
            evaluated = dbg.Evaluate("x=${x} items=${items.count}") + "|" + dbg.Evaluate("it");
            dbg.SetVariable("x", "changed");
            dbg.Send(DebugCommand.Continue);
        };
        var desktop = new NoDesktop();
        var r = await new FlowRunner(new SelectorEngine(new DriverRegistry(), desktop), desktop, debugger: dbg)
            .RunAsync(Sample, ct: TestContext.Current.CancellationToken);
        Assert.Equal("x=b items=2|b", evaluated);
        Assert.Equal("changed", r.Variables["x"]);
        Assert.Throws<InvalidOperationException>(() => dbg.Evaluate("x"));   // not paused any more
    }

    [Fact]
    public async Task Pause_request_and_commands_from_another_thread()
    {
        var dbg = new DebugSession(["0"]);
        var paused = new SemaphoreSlim(0);
        dbg.Paused += _ => paused.Release();
        var desktop = new NoDesktop();
        var run = new FlowRunner(new SelectorEngine(new DriverRegistry(), desktop), desktop, debugger: dbg)
            .RunAsync(Sample, ct: TestContext.Current.CancellationToken);

        await paused.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("0", dbg.Current!.Position.Path);
        Assert.False(dbg.Send(DebugCommand.Pause));      // already paused
        Assert.True(dbg.Send(DebugCommand.StepOver));
        await paused.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("1", dbg.Current!.Position.Path);
        dbg.SetBreakpoints([]);
        Assert.True(dbg.Send(DebugCommand.Continue));
        Assert.False(dbg.Send(DebugCommand.Continue));   // running: nothing to continue
        Assert.True((await run).Success);
    }

    [Fact]
    public async Task Cancelling_a_paused_run_stops_it()
    {
        using var cts = new CancellationTokenSource();
        var dbg = new DebugSession(stopAtStart: true);
        dbg.Paused += _ => cts.Cancel();
        var desktop = new NoDesktop();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new FlowRunner(new SelectorEngine(new DriverRegistry(), desktop), desktop, debugger: dbg).RunAsync(Sample, ct: cts.Token));
    }

    [Fact]
    public async Task Try_and_retry_branches_have_paths()
    {
        var flow = Flow.FromJson("""
        { "name": "t", "steps": [ { "type": "try",
            "try": [ { "type": "retry", "times": 2, "delay": "00:00:00.001", "body": [ { "type": "fail", "message": "x" } ] } ],
            "catch": [ { "type": "log", "message": "c" } ], "finally": [ { "type": "log", "message": "f" } ] } ] }
        """);
        var dbg = new DebugSession(stopAtStart: true);
        var paths = new List<string>();
        dbg.Paused += p => { paths.Add(p.Position.Path); dbg.Send(DebugCommand.StepInto); };
        var desktop = new NoDesktop();
        var r = await new FlowRunner(new SelectorEngine(new DriverRegistry(), desktop), desktop, debugger: dbg)
            .RunAsync(flow, ct: TestContext.Current.CancellationToken);
        Assert.True(r.Success, r.Error);
        Assert.Equal(["0", "0.try.0", "0.try.0.body.0", "0.try.0.body.0", "0.catch.0", "0.finally.0"], paths);
    }

    [Fact]
    public async Task Console_debugger_commands()
    {
        var dbg = new DebugSession(stopAtStart: true);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var input = new StringReader(string.Join('\n',
            "l", "b 2", "bl", "c",                    // at 0: outline, breakpoint on the last step, continue
            "v", "p ${x}-${it}", "set x=zz", "p x",   // at 2: inspect and change
            "c"));
        var output = new StringWriter();
        _ = new ConsoleDebugger(dbg, Sample, input, output, cts.Cancel);
        var desktop = new NoDesktop();
        var r = await new FlowRunner(new SelectorEngine(new DriverRegistry(), desktop), desktop, debugger: dbg).RunAsync(Sample, ct: cts.Token);

        Assert.True(r.Success, r.Error);
        Assert.Equal("zz", r.Variables["x"]);
        var o = output.ToString();
        Assert.Contains("-- paused (paused) before [1] set  path 0", o);
        Assert.Contains("-- paused (breakpoint) before [3] log  path 2", o);
        Assert.Contains(">  0", o);                        // outline marks the current step
        Assert.Contains("1.body.1.then.0", o);
        Assert.Contains("breakpoint set at 2", o);
        Assert.Contains("  x = b", o);
        Assert.Contains("  b-b", o);
        Assert.Contains("  zz", o);
    }

    [Fact]
    public async Task Console_debugger_quit_stops_the_run()
    {
        var dbg = new DebugSession(stopAtStart: true);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _ = new ConsoleDebugger(dbg, Sample, new StringReader("q"), new StringWriter(), cts.Cancel);
        var desktop = new NoDesktop();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new FlowRunner(new SelectorEngine(new DriverRegistry(), desktop), desktop, debugger: dbg).RunAsync(Sample, ct: cts.Token));
    }

    [Fact]
    public void Walk_lists_every_step_with_its_path()
    {
        Assert.Equal(["0", "1", "1.body.0", "1.body.1", "1.body.1.then.0", "2"], Sample.Walk().Select(w => w.Path));
        Assert.Equal(2, Sample.Walk().Single(w => w.Path == "1.body.1.then.0").Depth);
    }
}
