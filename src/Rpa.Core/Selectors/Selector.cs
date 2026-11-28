using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rpa.Core.Selectors;

/// <summary>
/// Locates one element. Holds several alternative paths, often from different drivers.
/// Paths are tried in order until one resolves, so a UIA path can fall back to a GDI-hook path.
/// </summary>
public sealed record Selector
{
    public WindowMatch Window { get; init; } = new();
    public List<SelectorPath> Paths { get; init; } = [];

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static Selector FromJson(string json) =>
        JsonSerializer.Deserialize<Selector>(json, Json) ?? throw new JsonException("Empty selector.");
}

/// <summary>Identifies the top-level window. All values are match patterns (see <see cref="ValueMatcher"/>).</summary>
public sealed record WindowMatch
{
    public string? Process { get; init; }   // e.g. "app.exe"
    public string? Title { get; init; }     // e.g. "re:^Customer .*"
    public string? Class { get; init; }     // e.g. "ThunderRT6FormDC"
}

public sealed record SelectorPath
{
    /// <summary>Driver name, e.g. "uia", "win32", "gdihook".</summary>
    public required string Driver { get; init; }
    public List<SelectorStep> Steps { get; init; } = [];
}

/// <summary>One step down the element tree.</summary>
public sealed record SelectorStep
{
    /// <summary>Property name to pattern. Every entry must match.</summary>
    /// <remarks>Keys are case-insensitive. The setter re-wraps because JSON deserialization supplies a case-sensitive dictionary.</remarks>
    public Dictionary<string, string> Match
    {
        get => _match;
        init => _match = new Dictionary<string, string>(value, StringComparer.OrdinalIgnoreCase);
    }
    private readonly Dictionary<string, string> _match = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Zero-based index among the elements that match, when several do.</summary>
    public int? Index { get; init; }

    /// <summary>Search direct children only (default, fast and exact) or all descendants (survives layout changes).</summary>
    public SearchScope Scope { get; init; } = SearchScope.Children;
}

public enum SearchScope { Children, Descendants }
