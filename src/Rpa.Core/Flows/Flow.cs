using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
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

    public static readonly JsonSerializerOptions Json = new(Selector.Json) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    /// <summary>JSON Schema (draft 2020-12) for flow files, for editor completion and validation.</summary>
    public static JsonNode JsonSchema()
    {
        var schema = Json.GetJsonSchemaAsNode(typeof(Flow), new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true });
        var obj = schema.AsObject();
        obj.Insert(0, "$schema", "https://json-schema.org/draft/2020-12/schema");
        obj.Insert(1, "title", "rpa flow");
        // Allow "$schema" in flow files so editors can find this schema.
        if (obj["properties"] is JsonObject props) props.Insert(0, "$schema", new JsonObject { ["type"] = "string" });
        return schema;
    }

    /// <summary>
    /// Every step with its path, depth-first in flow order. Paths match the debugger and Studio:
    /// "0", "2.then.0", "3.body.1", "4.try.0", "4.catch.0", "4.finally.0".
    /// </summary>
    public IEnumerable<(string Path, int Depth, FlowStep Step)> Walk() => Walk(Steps, "", 0);

    private static IEnumerable<(string, int, FlowStep)> Walk(List<FlowStep> steps, string prefix, int depth)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            var path = prefix + i;
            yield return (path, depth, steps[i]);
            foreach (var (branch, list) in Branches(steps[i]))
                foreach (var child in Walk(list, $"{path}.{branch}.", depth + 1))
                    yield return child;
        }
    }

    /// <summary>The child step lists of a container step, with their JSON names.</summary>
    public static IEnumerable<(string Name, List<FlowStep> Steps)> Branches(FlowStep step) => step switch
    {
        IfStep s => [("then", s.Then), ("else", s.Else)],
        LoopStep s => [("body", s.Body)],
        TryStep s => s.Catch is null ? [("try", s.Body), ("finally", s.Finally)] : [("try", s.Body), ("catch", s.Catch), ("finally", s.Finally)],
        RetryStep s => [("body", s.Body)],
        _ => [],
    };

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
[JsonDerivedType(typeof(PressStep), "press")]
[JsonDerivedType(typeof(TryStep), "try")]
[JsonDerivedType(typeof(RetryStep), "retry")]
[JsonDerivedType(typeof(FailStep), "fail")]
[JsonDerivedType(typeof(ReadTableStep), "readTable")]
[JsonDerivedType(typeof(WriteTableStep), "writeTable")]
[JsonDerivedType(typeof(AppendRowStep), "appendRow")]
[JsonDerivedType(typeof(FindImageStep), "findImage")]
[JsonDerivedType(typeof(BrowserOpenStep), "browserOpen")]
[JsonDerivedType(typeof(BrowserGotoStep), "browserGoto")]
[JsonDerivedType(typeof(BrowserClickStep), "browserClick")]
[JsonDerivedType(typeof(BrowserTypeStep), "browserType")]
[JsonDerivedType(typeof(BrowserGetTextStep), "browserGetText")]
[JsonDerivedType(typeof(BrowserWaitStep), "browserWait")]
[JsonDerivedType(typeof(BrowserEvalStep), "browserEval")]
[JsonDerivedType(typeof(BrowserCloseStep), "browserClose")]
[JsonDerivedType(typeof(SapConnectStep), "sapConnect")]
[JsonDerivedType(typeof(SapTransactionStep), "sapTransaction")]
[JsonDerivedType(typeof(SapSetStep), "sapSet")]
[JsonDerivedType(typeof(SapPressStep), "sapPress")]
[JsonDerivedType(typeof(SapSendKeyStep), "sapSendKey")]
[JsonDerivedType(typeof(SapGetTextStep), "sapGetText")]
[JsonDerivedType(typeof(SapWaitStep), "sapWait")]
[JsonDerivedType(typeof(SapStatusStep), "sapStatus")]
[JsonDerivedType(typeof(SapReadGridStep), "sapReadGrid")]
[JsonDerivedType(typeof(SapCallStep), "sapCall")]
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

/// <summary>
/// Clicks an element (<see cref="Target"/>), or a point in a window: <see cref="Window"/> plus <see cref="At"/>.
/// </summary>
public sealed record ClickStep : FlowStep
{
    /// <summary>The element to click. Leave it out to click a point with <see cref="Window"/> and <see cref="At"/>.</summary>
    public Selector? Target { get; init; }
    /// <summary>With <see cref="At"/>: the window to click in. Ignored when <see cref="Target"/> is set.</summary>
    public WindowMatch? Window { get; init; }
    /// <summary>
    /// Point to click as "x,y": physical pixels from the top-left of the window's client area, the same
    /// coordinates as <c>rpa pick --client</c> and <c>rpa snip</c>. The last resort for screens no driver can read.
    /// </summary>
    public string? At { get; init; }
    public bool Double { get; init; }
    public string Button { get; init; } = "left";
}

/// <summary>
/// Types text into an element (<see cref="Target"/>), or with real keystrokes into whatever control has the
/// keyboard focus (no target; optionally in <see cref="Window"/>), e.g. after pressing Tab to reach a field.
/// </summary>
public sealed record TypeTextStep : FlowStep
{
    /// <summary>The element to type into. Leave it out to type into the focused control.</summary>
    public Selector? Target { get; init; }
    /// <summary>Without <see cref="Target"/>: bring this window to the foreground first. Ignored when Target is set.</summary>
    public WindowMatch? Window { get; init; }
    public required string Text { get; init; }
    /// <summary>
    /// Replace the existing text. Default: true with a target, false for the focused control. For the focused
    /// control, clearing sends Home, Shift+End, Delete: it clears a single-line field (or the current line).
    /// </summary>
    public bool? ClearFirst { get; init; }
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

/// <summary>
/// Runs <see cref="Body"/>. If a step in it fails, runs <see cref="Catch"/> with the error in a variable
/// (default <c>error</c>: <c>${error.message}</c>, <c>${error.step}</c>, <c>${error.type}</c>).
/// <see cref="Finally"/> runs in every case. Without a catch list the error is passed on after finally.
/// </summary>
public sealed record TryStep : FlowStep
{
    [JsonPropertyName("try")]
    public List<FlowStep> Body { get; init; } = [];
    public List<FlowStep>? Catch { get; init; }
    public List<FlowStep> Finally { get; init; } = [];
    /// <summary>Variable that receives the error object in the catch list.</summary>
    public string ErrorInto { get; init; } = "error";
}

/// <summary>
/// Runs <see cref="Body"/> again when one of its steps fails, up to <see cref="Times"/> attempts in total,
/// waiting <see cref="Delay"/> between attempts. <c>${attempt}</c> is the attempt number (1, 2, ...).
/// The last failure is passed on.
/// </summary>
public sealed record RetryStep : FlowStep
{
    public int Times { get; init; } = 3;
    public TimeSpan Delay { get; init; } = TimeSpan.FromSeconds(1);
    public List<FlowStep> Body { get; init; } = [];
}

/// <summary>Stops with an error, e.g. in a catch list after logging, or when a business rule is broken.</summary>
public sealed record FailStep : FlowStep
{
    public required string Message { get; init; }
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

/// <summary>
/// Presses keys in the foreground window, e.g. <c>"Enter"</c>, <c>"Ctrl+S"</c>, <c>"Tab Tab Enter"</c>.
/// With <see cref="Window"/>, that window is brought to the foreground first.
/// </summary>
public sealed record PressStep : FlowStep
{
    public required string Keys { get; init; }
    public WindowMatch? Window { get; init; }
}

// ---------------------------------------------------------------- data files (Rpa.Data)

/// <summary>
/// Reads a table into a list of rows; each row is an object keyed by the header row
/// (<c>${row.Name}</c> in a loop). .xlsx/.xlsm via ClosedXML (no Office needed), .csv and .tsv as text.
/// </summary>
public sealed record ReadTableStep : FlowStep
{
    public required string File { get; init; }
    /// <summary>Worksheet name (Excel). Default: the first sheet.</summary>
    public string? Sheet { get; init; }
    public required string Into { get; init; }
    /// <summary>False: columns are named A, B, C... and the first row is data.</summary>
    public bool HasHeader { get; init; } = true;
}

/// <summary>Writes a list of rows (from <see cref="From"/>) to a file, replacing the sheet or file.</summary>
public sealed record WriteTableStep : FlowStep
{
    public required string File { get; init; }
    public string? Sheet { get; init; }
    /// <summary>Variable holding a list of objects (e.g. from readTable, possibly modified).</summary>
    public required string From { get; init; }
}

/// <summary>Appends one row; creates the file and header row if needed. Values are interpolated.</summary>
public sealed record AppendRowStep : FlowStep
{
    public required string File { get; init; }
    public string? Sheet { get; init; }
    public required Dictionary<string, string> Values { get; init; }
}

// ---------------------------------------------------------------- images (Rpa.Drivers.Vision)

/// <summary>
/// Finds a reference image (PNG, cut from a screenshot) inside a window. Optionally clicks it.
/// <see cref="Into"/> receives the match as an object: x, y, width, height, score; or null when not found
/// and <see cref="Required"/> is false.
/// </summary>
public sealed record FindImageStep : FlowStep
{
    public required WindowMatch Window { get; init; }
    public required string Image { get; init; }
    /// <summary>Minimum similarity, 0..1 (normalized cross-correlation).</summary>
    public double Threshold { get; init; } = 0.9;
    public bool Click { get; init; }
    public string Button { get; init; } = "left";
    public bool Double { get; init; }
    public string? Into { get; init; }
    /// <summary>When true (default) the step fails if the image is not found within the timeout.</summary>
    public bool Required { get; init; } = true;
}

// ---------------------------------------------------------------- browser (Rpa.Browser, Chrome DevTools Protocol)

/// <summary>Starts (or attaches to) Edge or Chrome with a debugging port and opens a page.</summary>
public sealed record BrowserOpenStep : FlowStep
{
    public string? Url { get; init; }
    /// <summary>edge (default) or chrome, or a path to a Chromium-based browser.</summary>
    public string Browser { get; init; } = "edge";
    /// <summary>Profile folder. Default: a dedicated profile under the robot's data folder (not your daily profile).</summary>
    public string? Profile { get; init; }
    public bool Headless { get; init; }
}

public sealed record BrowserGotoStep : FlowStep
{
    public required string Url { get; init; }
}

/// <summary>CSS selector of the element to act on. The browser steps wait up to the step timeout for it.</summary>
public abstract record BrowserTargetStep : FlowStep
{
    public required string Css { get; init; }
}

public sealed record BrowserClickStep : BrowserTargetStep;

public sealed record BrowserTypeStep : BrowserTargetStep
{
    public required string Text { get; init; }
    public bool ClearFirst { get; init; } = true;
}

public sealed record BrowserGetTextStep : BrowserTargetStep
{
    public required string Into { get; init; }
    /// <summary>Read this attribute or property instead of the text, e.g. value, href.</summary>
    public string? Attribute { get; init; }
}

public sealed record BrowserWaitStep : BrowserTargetStep
{
    /// <summary>visible (default), present, or gone.</summary>
    public string State { get; init; } = "visible";
}

/// <summary>Runs JavaScript in the page; the result (JSON-compatible) goes into <see cref="Into"/>.</summary>
public sealed record BrowserEvalStep : FlowStep
{
    public required string Script { get; init; }
    public string? Into { get; init; }
}

public sealed record BrowserCloseStep : FlowStep;

// ---------------------------------------------------------------- SAP GUI (Rpa.Sap, SAP GUI Scripting API)
// Elements are addressed by SAP GUI scripting ids, e.g. "wnd[0]/usr/txtRSYST-BNAME", "wnd[0]/tbar[1]/btn[8]".
// SAP's script recorder (Customize Local Layout > Script Recording) shows them; rpa sap-import converts its .vbs.

/// <summary>
/// Attaches to an SAP GUI session, opening the connection first when <see cref="Connection"/> is not open yet.
/// With <see cref="User"/>, logs on when the logon screen is shown. Later sap* steps use this session.
/// </summary>
public sealed record SapConnectStep : FlowStep
{
    /// <summary>SAP Logon entry (its description, e.g. "PRD - Production"). Without it: the first open connection.</summary>
    public string? Connection { get; init; }
    /// <summary>Session number within the connection (0 = the first window).</summary>
    public int Session { get; init; }
    public string? Client { get; init; }
    public string? User { get; init; }
    /// <summary>Use a vault secret: "${secrets.sapPassword}".</summary>
    public string? Password { get; init; }
    public string? Language { get; init; }
}

/// <summary>Starts a transaction, e.g. "VA01" (like typing /nVA01).</summary>
public sealed record SapTransactionStep : FlowStep
{
    public required string Code { get; init; }
}

/// <summary>Sets a property of an element: text by default; key for combo boxes; selected (true/false) for check boxes.</summary>
public sealed record SapSetStep : FlowStep
{
    public required string Id { get; init; }
    public required string Value { get; init; }
    public string Property { get; init; } = "text";
}

/// <summary>Presses a button, or selects a tab, radio button or menu item.</summary>
public sealed record SapPressStep : FlowStep
{
    public required string Id { get; init; }
}

/// <summary>Sends a function key to a window: "Enter", "F8", "Shift+F3", "Ctrl+F1", "Back", "Save", or a VKey number.</summary>
public sealed record SapSendKeyStep : FlowStep
{
    public string Keys { get; init; } = "Enter";
    public string Window { get; init; } = "wnd[0]";
}

public sealed record SapGetTextStep : FlowStep
{
    public required string Id { get; init; }
    public required string Into { get; init; }
    public string Property { get; init; } = "text";
}

/// <summary>Waits until an element exists (a popup such as "wnd[1]") or, with <see cref="Gone"/>, until it is gone.</summary>
public sealed record SapWaitStep : FlowStep
{
    public required string Id { get; init; }
    public bool Gone { get; init; }
    /// <summary>When false, a timeout does not fail the step; <see cref="Into"/> gets true or false.</summary>
    public bool Required { get; init; } = true;
    public string? Into { get; init; }
}

/// <summary>
/// Reads the status bar into <see cref="Into"/>: <c>${status.text}</c> and <c>${status.type}</c>
/// (S success, W warning, E error, A abort, I info, empty when there is no message).
/// </summary>
public sealed record SapStatusStep : FlowStep
{
    public string Into { get; init; } = "status";
    /// <summary>Fail the step when the message type is E (error) or A (abort).</summary>
    public bool FailOnError { get; init; }
}

/// <summary>Reads an ALV grid (GuiGridView) into a list of rows keyed by column name.</summary>
public sealed record SapReadGridStep : FlowStep
{
    public required string Id { get; init; }
    public required string Into { get; init; }
    /// <summary>Column names to read (technical names, e.g. MATNR). Default: all columns in display order.</summary>
    public List<string>? Columns { get; init; }
    public int MaxRows { get; init; } = 10_000;
}

/// <summary>Calls any scripting method on an element, e.g. setCurrentCell, doubleClickCurrentCell, selectContextMenuItem.</summary>
public sealed record SapCallStep : FlowStep
{
    public required string Id { get; init; }
    public required string Method { get; init; }
    /// <summary>Arguments: strings are interpolated; numbers and booleans pass as they are.</summary>
    public List<JsonElement> Args { get; init; } = [];
    public string? Into { get; init; }
}
