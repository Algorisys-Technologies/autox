using System.Text.Json;
using System.Text.Json.Serialization;
using Rpa.Core.Selectors;

namespace Rpa.Core.Flows;

/// <summary>
/// A flow is a JSON document: variables plus a list of steps.
/// Executed by <see cref="Runtime.FlowRunner"/>.
/// String values may reference variables as <c>${name}</c>.
/// </summary>
public sealed record Flow
{
    public required string Name { get; init; }
    public int Version { get; init; } = 1;
    public Dictionary<string, JsonElement> Variables { get; init; } = [];
    public List<FlowStep> Steps { get; init; } = [];

    public static readonly JsonSerializerOptions Json = new(Selector.Json);

    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static Flow FromJson(string json) =>
        JsonSerializer.Deserialize<Flow>(json, Json) ?? throw new JsonException("Empty flow.");
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(LaunchStep), "launch")]
[JsonDerivedType(typeof(ClickStep), "click")]
[JsonDerivedType(typeof(TypeTextStep), "typeText")]
[JsonDerivedType(typeof(GetTextStep), "getText")]
[JsonDerivedType(typeof(WaitStep), "wait")]
[JsonDerivedType(typeof(IfStep), "if")]
[JsonDerivedType(typeof(LoopStep), "loop")]
[JsonDerivedType(typeof(SetStep), "set")]
[JsonDerivedType(typeof(LogStep), "log")]
[JsonDerivedType(typeof(AssertStep), "assert")]
[JsonDerivedType(typeof(CloseStep), "close")]
public abstract record FlowStep
{
    /// <summary>Optional label shown in Studio and logs.</summary>
    public string? Label { get; init; }
    public TimeSpan? Timeout { get; init; }
    public bool ContinueOnError { get; init; }
}

public sealed record LaunchStep : FlowStep
{
    public required string Path { get; init; }
    public string? Arguments { get; init; }
    public string? WorkingDirectory { get; init; }
}

public sealed record ClickStep : FlowStep
{
    public required Selector Target { get; init; }
    public bool Double { get; init; }
    public string Button { get; init; } = "left";
}

public sealed record TypeTextStep : FlowStep
{
    public required Selector Target { get; init; }
    public required string Text { get; init; }
    public bool ClearFirst { get; init; } = true;
}

public sealed record GetTextStep : FlowStep
{
    public required Selector Target { get; init; }
    /// <summary>Variable that receives the text.</summary>
    public required string Into { get; init; }
}

public sealed record WaitStep : FlowStep
{
    /// <summary>Wait for this element to appear. If null, just sleep for <see cref="FlowStep.Timeout"/>.</summary>
    public Selector? For { get; init; }
}

public sealed record IfStep : FlowStep
{
    /// <summary>Condition, e.g. <c>${total} &gt; 100</c>. See <see cref="Runtime.Condition"/>.</summary>
    public required string Condition { get; init; }
    public List<FlowStep> Then { get; init; } = [];
    public List<FlowStep> Else { get; init; } = [];
}

public sealed record LoopStep : FlowStep
{
    /// <summary>Variable holding a list. Each item is bound to <see cref="As"/>.</summary>
    public required string Over { get; init; }
    public string As { get; init; } = "item";
    public List<FlowStep> Body { get; init; } = [];
}

public sealed record SetStep : FlowStep
{
    public required string Name { get; init; }
    /// <summary>Interpolated text value.</summary>
    public required string Value { get; init; }
}

public sealed record LogStep : FlowStep
{
    public required string Message { get; init; }
}

/// <summary>Fails the flow when the condition is false. Useful in tests and for guarding business rules.</summary>
public sealed record AssertStep : FlowStep
{
    public required string Condition { get; init; }
    public string? Message { get; init; }
}

/// <summary>Asks every matching top-level window to close (WM_CLOSE). No error if none match.</summary>
public sealed record CloseStep : FlowStep
{
    public required WindowMatch Window { get; init; }
}
