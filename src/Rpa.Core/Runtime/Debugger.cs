namespace Rpa.Core.Runtime;

/// <summary>Where the runner is: <see cref="Id"/> as in run results ("3.2"), <see cref="Path"/> as in the flow's JSON ("2.then.0").</summary>
public sealed record StepPosition(string Id, string Path, string Type, string? Label, int Depth);

/// <summary>Called by <see cref="FlowRunner"/> before every step. It may pause the run by not completing.</summary>
public interface IFlowDebugger
{
    ValueTask BeforeStepAsync(StepPosition position, Variables variables, CancellationToken ct);
}

public enum DebugCommand { Continue, StepOver, StepInto, StepOut, Pause }

/// <summary>The run is paused before <see cref="Position"/>. <see cref="Variables"/> are the values at that moment, as text.</summary>
public sealed record DebugPause(StepPosition Position, IReadOnlyDictionary<string, string> Variables, string Reason);

/// <summary>
/// Breakpoints and stepping for one run. Breakpoints are step paths ("0", "2.then.0", "3.body.1"), which stay
/// the same across loop iterations. Thread-safe: commands come from other threads (Studio requests, a console).
/// </summary>
public sealed class DebugSession : IFlowDebugger
{
    private readonly Lock _lock = new();
    private HashSet<string> _breakpoints;
    private DebugCommand? _mode;          // the stepping command being carried out, if any
    private int _anchorDepth;             // depth of the step where stepping started
    private bool _pauseRequested;
    private TaskCompletionSource<DebugCommand>? _resume;
    private Variables? _variables;

    /// <param name="stopAtStart">Pause before the first step (like "step into" at launch).</param>
    public DebugSession(IEnumerable<string>? breakpoints = null, bool stopAtStart = false)
    {
        _breakpoints = new(breakpoints ?? [], StringComparer.Ordinal);
        _pauseRequested = stopAtStart;
    }

    /// <summary>Raised on the runner's thread when the run pauses.</summary>
    public event Action<DebugPause>? Paused;
    /// <summary>Raised when a paused run continues.</summary>
    public event Action<DebugCommand>? Resumed;

    public DebugPause? Current { get; private set; }

    public IReadOnlyCollection<string> Breakpoints
    {
        get { lock (_lock) return [.. _breakpoints]; }
    }

    public void SetBreakpoints(IEnumerable<string> paths)
    {
        lock (_lock) _breakpoints = new(paths, StringComparer.Ordinal);
    }

    /// <summary>Continue or step when paused; Pause when running. Returns false when the command does not apply now.</summary>
    public bool Send(DebugCommand command)
    {
        TaskCompletionSource<DebugCommand>? resume;
        lock (_lock)
        {
            if (command == DebugCommand.Pause)
            {
                if (_resume is not null) return false;   // already paused
                _pauseRequested = true;
                return true;
            }
            if (_resume is null) return false;
            resume = _resume;
            _resume = null;
            _mode = command == DebugCommand.Continue ? null : command;
            _anchorDepth = Current?.Position.Depth ?? 0;
            Current = null;
            _variables = null;
        }
        resume.TrySetResult(command);
        Resumed?.Invoke(command);
        return true;
    }

    /// <summary>While paused: the text of a template such as <c>${row.Name}</c> or <c>Total ${total}</c>.</summary>
    public string Evaluate(string template)
    {
        lock (_lock)
        {
            if (_variables is null) throw new InvalidOperationException("The run is not paused.");
            return _variables.Interpolate(template.Contains("${") ? template : $"${{{template}}}");
        }
    }

    /// <summary>While paused: change a variable (as text) before the run continues.</summary>
    public void SetVariable(string name, string value)
    {
        lock (_lock)
        {
            if (_variables is null) throw new InvalidOperationException("The run is not paused.");
            _variables[name] = value;
            if (Current is not null) Current = Current with { Variables = Snapshot(_variables) };
        }
    }

    public async ValueTask BeforeStepAsync(StepPosition position, Variables variables, CancellationToken ct)
    {
        TaskCompletionSource<DebugCommand> resume;
        DebugPause pause;
        lock (_lock)
        {
            var reason =
                _pauseRequested ? "paused"
                : _breakpoints.Contains(position.Path) ? "breakpoint"
                : _mode == DebugCommand.StepInto ? "step"
                : _mode == DebugCommand.StepOver && position.Depth <= _anchorDepth ? "step"
                : _mode == DebugCommand.StepOut && position.Depth < _anchorDepth ? "step"
                : null;
            if (reason is null) return;
            _pauseRequested = false;
            _mode = null;
            _variables = variables;
            pause = new DebugPause(position, Snapshot(variables), reason);
            Current = pause;
            resume = _resume = new TaskCompletionSource<DebugCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Paused?.Invoke(pause);
        await resume.Task.WaitAsync(ct);
    }

    private static Dictionary<string, string> Snapshot(Variables v) =>
        v.All.ToDictionary(kv => kv.Key, kv => Variables.ToText(kv.Value), StringComparer.OrdinalIgnoreCase);
}
