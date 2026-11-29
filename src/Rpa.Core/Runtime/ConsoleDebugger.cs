using Rpa.Core.Flows;

namespace Rpa.Core.Runtime;

/// <summary>
/// A command-line front end for <see cref="DebugSession"/> (<c>rpa run --debug</c>). When the run pauses it
/// reads commands until one resumes it. End of input continues the run.
/// </summary>
public sealed class ConsoleDebugger
{
    public const string Help = """
        c  continue          n  step over        s  step into        o  step out
        v  variables         p <expr>  print (row.Name, or text with ${...})
        set <name>=<value>   b <path>  toggle a breakpoint   bl  list breakpoints
        l  outline with paths                   q  stop the run      h  help
        """;

    private readonly DebugSession _session;
    private readonly Flow _flow;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly Action _quit;

    public ConsoleDebugger(DebugSession session, Flow flow, TextReader input, TextWriter output, Action quit)
    {
        (_session, _flow, _input, _output, _quit) = (session, flow, input, output, quit);
        session.Paused += OnPaused;
    }

    private void OnPaused(DebugPause p)
    {
        var step = p.Position;
        _output.WriteLine($"-- paused ({p.Reason}) before [{step.Id}] {step.Type}{(step.Label is null ? "" : $" \"{step.Label}\"")}  path {step.Path}");
        while (true)
        {
            _output.Write("debug> ");
            var line = _input.ReadLine();
            if (line is null) { _session.Send(DebugCommand.Continue); return; }
            line = line.Trim();
            var (cmd, arg) = line.IndexOf(' ') is var sp and > 0 ? (line[..sp], line[(sp + 1)..].Trim()) : (line, "");
            switch (cmd)
            {
                case "c": _session.Send(DebugCommand.Continue); return;
                case "n" or "": _session.Send(DebugCommand.StepOver); return;
                case "s": _session.Send(DebugCommand.StepInto); return;
                case "o": _session.Send(DebugCommand.StepOut); return;
                case "q":
                    _quit();   // cancels the run's token: the paused wait ends with OperationCanceledException
                    return;
                case "v":
                    foreach (var (k, v) in _session.Current?.Variables ?? new Dictionary<string, string>())
                        _output.WriteLine($"  {k} = {v}");
                    break;
                case "p":
                    try { _output.WriteLine($"  {_session.Evaluate(arg)}"); }
                    catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException) { _output.WriteLine($"  error: {e.Message}"); }
                    break;
                case "set" when arg.IndexOf('=') is var eq and > 0:
                    _session.SetVariable(arg[..eq].Trim(), arg[(eq + 1)..]);
                    _output.WriteLine($"  {arg[..eq].Trim()} = {arg[(eq + 1)..]}");
                    break;
                case "b" when arg.Length > 0:
                {
                    var bps = _session.Breakpoints.ToHashSet();
                    var on = bps.Add(arg);
                    if (!on) bps.Remove(arg);
                    _session.SetBreakpoints(bps);
                    var known = _flow.Walk().Any(w => w.Path == arg);
                    _output.WriteLine($"  breakpoint {(on ? "set" : "removed")} at {arg}{(known ? "" : " (no step has this path: see l)")}");
                    break;
                }
                case "bl":
                    _output.WriteLine(_session.Breakpoints.Count == 0 ? "  no breakpoints" : $"  {string.Join(", ", _session.Breakpoints.Order())}");
                    break;
                case "l":
                    foreach (var line2 in Outline(_flow, step.Path, _session.Breakpoints)) _output.WriteLine(line2);
                    break;
                default:
                    _output.WriteLine(Help);
                    break;
            }
        }
    }

    /// <summary>The flow as an indented list: "*" marks breakpoints, "&gt;" the current step.</summary>
    public static IEnumerable<string> Outline(Flow flow, string? current = null, IReadOnlyCollection<string>? breakpoints = null) =>
        flow.Walk().Select(w =>
            $"{(w.Path == current ? ">" : " ")}{(breakpoints?.Contains(w.Path) == true ? "*" : " ")} {w.Path,-16} {new string(' ', w.Depth * 2)}"
            + $"{TypeName(w.Step)}{(w.Step.Label is null ? "" : $" \"{w.Step.Label}\"")}");

    private static string TypeName(FlowStep s)
    {
        var n = s.GetType().Name.Replace("Step", "");
        return char.ToLowerInvariant(n[0]) + n[1..];
    }
}
