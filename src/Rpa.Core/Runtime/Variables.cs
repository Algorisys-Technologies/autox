using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rpa.Core.Runtime;

/// <summary>Flow variables. Values are string, double, bool, null, or List&lt;object?&gt;.</summary>
public sealed partial class Variables
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.OrdinalIgnoreCase);

    public object? this[string name]
    {
        get => _values.TryGetValue(name, out var v) ? v : throw new KeyNotFoundException($"Undefined variable '{name}'.");
        set => _values[name] = value;
    }

    public bool Contains(string name) => _values.ContainsKey(name);
    public IReadOnlyDictionary<string, object?> All => _values;

    public static object? FromJson(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => e.EnumerateArray().Select(FromJson).ToList(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => e.GetRawText(),   // objects stay JSON text for now
    };

    /// <summary>Replaces <c>${name}</c> with the variable's text. <c>$${</c> escapes a literal <c>${</c>.</summary>
    public string Interpolate(string template)
    {
        if (!template.Contains("${")) return template;
        var s = Ref().Replace(template, m => m.Value.StartsWith("$$") ? m.Value[1..] : ToText(this[m.Groups[1].Value]));
        return s;
    }

    public static string ToText(object? v) => v switch
    {
        null => string.Empty,
        bool b => b ? "true" : "false",
        double d => d.ToString(CultureInfo.InvariantCulture),
        List<object?> l => string.Join(",", l.Select(ToText)),
        _ => v.ToString() ?? string.Empty,
    };

    [GeneratedRegex(@"\$?\$\{([A-Za-z_][A-Za-z0-9_.]*)\}")]
    internal static partial Regex Ref();
}
