namespace Rpa.Core.Drivers;

/// <summary>
/// Driver-neutral snapshot of an element's identifying properties.
/// Selectors match against <see cref="Properties"/>; the typed members are conveniences.
/// </summary>
public sealed record ElementInfo
{
    public string? Role { get; init; }          // "button", "edit", "text", "window", ...
    public string? Name { get; init; }
    public string? ClassName { get; init; }
    public string? AutomationId { get; init; }
    public string? Text { get; init; }
    public Rect Bounds { get; init; } = Rect.Empty;
    public nint WindowHandle { get; init; }
    public int ProcessId { get; init; }

    /// <summary>Driver-specific extra properties (e.g. "ctrlId", "framework").</summary>
    public IReadOnlyDictionary<string, string> Extra { get; init; } = new Dictionary<string, string>();

    /// <summary>All non-empty properties as name/value pairs, used by selector matching.</summary>
    public IReadOnlyDictionary<string, string> Properties
    {
        get
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void Add(string k, string? v) { if (!string.IsNullOrEmpty(v)) d[k] = v; }
            Add(SelectorProps.Role, Role);
            Add(SelectorProps.Name, Name);
            Add(SelectorProps.ClassName, ClassName);
            Add(SelectorProps.AutomationId, AutomationId);
            Add(SelectorProps.Text, Text);
            foreach (var (k, v) in Extra) Add(k, v);
            return d;
        }
    }
}

public static class SelectorProps
{
    public const string Role = "role";
    public const string Name = "name";
    public const string ClassName = "class";
    public const string AutomationId = "id";
    public const string Text = "text";
}
