using Rpa.Core.Flows;

namespace Rpa.Core.Runtime;

/// <summary>
/// Runs step types that live outside Core (data files, images, browser). The step records are declared in
/// <see cref="Flow"/> so flow files and the schema know them; the handler is registered with the runner.
/// </summary>
public interface IStepHandler
{
    bool CanHandle(FlowStep step);
    Task ExecuteAsync(FlowStep step, StepContext context, CancellationToken ct);
}

/// <summary>What a handler can use while running a step.</summary>
public sealed class StepContext
{
    public required Variables Variables { get; init; }
    public required IDesktop Desktop { get; init; }
    public required SelectorEngine Engine { get; init; }
    /// <summary>Folder of the flow file: relative paths in steps resolve against it.</summary>
    public required string BaseDirectory { get; init; }
    public required TimeSpan Timeout { get; init; }
    public required Action<string> Log { get; init; }

    public string Text(string template) => Variables.Interpolate(template);

    /// <summary>Interpolates, then resolves against <see cref="BaseDirectory"/> when relative.</summary>
    public string Path(string template)
    {
        var p = Text(template);
        return System.IO.Path.IsPathRooted(p) ? p : System.IO.Path.GetFullPath(System.IO.Path.Combine(BaseDirectory, p));
    }
}
