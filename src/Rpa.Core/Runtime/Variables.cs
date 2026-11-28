using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rpa.Core.Runtime;

/// <summary>
/// Flow variables. Values are string, double, bool, null, List&lt;object?&gt; or Dictionary&lt;string, object?&gt;
/// (a table row, a JSON object). Dotted names reach inside: <c>row.Name</c>, <c>rows.0.Name</c>, <c>rows.count</c>.
/// </summary>
public sealed partial class Variables
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.OrdinalIgnoreCase);

    public object? this[string name]
    {
        get => Resolve(name);
        set => _values[name] = value;
    }

    private object? Resolve(string path)
    {
        if (_values.TryGetValue(path, out var direct)) return direct;   // a plain name (may itself contain dots)
        var parts = path.Split('.');
        if (!_values.TryGetValue(parts[0], out var v)) throw new KeyNotFoundException($"Undefined variable '{parts[0]}'.");
        for (var i = 1; i < parts.Length; i++)
        {
            var p = parts[i];
            v = v switch
            {
                IDictionary<string, object?> d when TryGet(d, p, out var x) => x,
                List<object?> l when p.Equals("count", StringComparison.OrdinalIgnoreCase) => (double)l.Count,
                List<object?> l when int.TryParse(p, out var idx) && idx >= 0 && idx < l.Count => l[idx],
                _ => throw new KeyNotFoundException($"'{string.Join('.', parts[..i])}' has no '{p}' (in '{path}')."),
            };
        }
        return v;
    }

    private static bool TryGet(IDictionary<string, object?> d, string key, out object? value)
    {
        if (d.TryGetValue(key, out value)) return true;
        foreach (var (k, v) in d)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) { value = v; return true; }
        return false;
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
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => FromJson(p.Value), StringComparer.OrdinalIgnoreCase),
        _ => e.GetRawText(),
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
        IDictionary<string, object?> d => JsonSerializer.Serialize(d),
        _ => v.ToString() ?? string.Empty,
    };

    [GeneratedRegex(@"\$?\$\{([A-Za-z_][A-Za-z0-9_.\- ]*)\}")]
    internal static partial Regex Ref();
}
