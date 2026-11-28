using System.Globalization;

namespace Rpa.Core.Runtime;

/// <summary>
/// Minimal condition language for <c>if</c> steps:
/// <c>operand [op operand]</c>, where operand is <c>${var}</c>, <c>'text'</c>, <c>"text"</c>, a number, <c>true</c> or <c>false</c>,
/// and op is one of <c>== != &gt; &gt;= &lt; &lt;= contains startsWith matches</c>. Combine with <c>&amp;&amp;</c>, <c>||</c>; prefix <c>!</c> to negate.
/// No operator means "truthy" (non-empty, non-zero, true). Numbers compare numerically when both sides parse.
/// </summary>
public static class Condition
{
    private static readonly string[] Ops = ["==", "!=", ">=", "<=", ">", "<", "contains", "startsWith", "matches"];

    public static bool Evaluate(string expression, Variables vars)
    {
        foreach (var orPart in SplitTopLevel(expression, "||"))
        {
            if (SplitTopLevel(orPart, "&&").All(p => Single(p.Trim(), vars))) return true;
        }
        return false;
    }

    private static bool Single(string expr, Variables vars)
    {
        if (expr.StartsWith('!') && !expr.StartsWith("!=")) return !Single(expr[1..].Trim(), vars);

        var tokens = Tokenize(expr);
        if (tokens.Count == 1) return Truthy(Value(tokens[0], vars));
        if (tokens.Count != 3 || !Ops.Contains(tokens[1], StringComparer.OrdinalIgnoreCase))
            throw new FormatException($"Cannot parse condition '{expr}'. Expected: operand op operand.");

        var left = Value(tokens[0], vars);
        var right = Value(tokens[2], vars);
        var op = tokens[1];
        var ls = Variables.ToText(left);
        var rs = Variables.ToText(right);
        var numeric = TryNum(left, out var ln) & TryNum(right, out var rn);

        return op.ToLowerInvariant() switch
        {
            "==" => numeric ? ln == rn : string.Equals(ls, rs, StringComparison.OrdinalIgnoreCase),
            "!=" => numeric ? ln != rn : !string.Equals(ls, rs, StringComparison.OrdinalIgnoreCase),
            ">" => Cmp() > 0,
            ">=" => Cmp() >= 0,
            "<" => Cmp() < 0,
            "<=" => Cmp() <= 0,
            "contains" => ls.Contains(rs, StringComparison.OrdinalIgnoreCase),
            "startswith" => ls.StartsWith(rs, StringComparison.OrdinalIgnoreCase),
            "matches" => Selectors.ValueMatcher.IsMatch("re:" + rs, ls),
            _ => throw new FormatException($"Unknown operator '{op}'."),
        };

        int Cmp() => numeric ? ln.CompareTo(rn) : string.Compare(ls, rs, StringComparison.OrdinalIgnoreCase);
    }

    private static object? Value(string token, Variables vars)
    {
        if (token.StartsWith("${") && token.EndsWith('}')) return vars[token[2..^1]];
        if (token.Length >= 2 && (token[0] == '\'' || token[0] == '"') && token[^1] == token[0]) return token[1..^1];
        if (bool.TryParse(token, out var b)) return b;
        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return token;
    }

    private static bool Truthy(object? v) => v switch
    {
        null => false,
        bool b => b,
        double d => d != 0,
        string s => s.Length > 0 && !s.Equals("false", StringComparison.OrdinalIgnoreCase) && s != "0",
        List<object?> l => l.Count > 0,
        _ => true,
    };

    private static bool TryNum(object? v, out double d)
    {
        switch (v)
        {
            case double x: d = x; return true;
            case string s when double.TryParse(s.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out d): return true;
            default: d = 0; return false;
        }
    }

    /// <summary>Splits on whitespace, keeping quoted strings and ${...} together. Operators may be glued: ${a}>1.</summary>
    private static List<string> Tokenize(string s)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < s.Length)
        {
            if (char.IsWhiteSpace(s[i])) { i++; continue; }
            if (s[i] is '\'' or '"')
            {
                var q = s[i]; var end = s.IndexOf(q, i + 1);
                if (end < 0) throw new FormatException($"Unterminated string in '{s}'.");
                tokens.Add(s[i..(end + 1)]); i = end + 1; continue;
            }
            if (s[i] is '=' or '!' or '<' or '>')
            {
                var len = i + 1 < s.Length && s[i + 1] == '=' ? 2 : 1;
                tokens.Add(s.Substring(i, len)); i += len; continue;
            }
            var start = i;
            if (s.AsSpan(i).StartsWith("${"))
            {
                var end = s.IndexOf('}', i);
                if (end < 0) throw new FormatException($"Unterminated variable in '{s}'.");
                i = end + 1;
            }
            else
            {
                while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] is not ('=' or '!' or '<' or '>')) i++;
            }
            tokens.Add(s[start..i]);
        }
        return tokens;
    }

    private static IEnumerable<string> SplitTopLevel(string s, string sep)
    {
        var parts = new List<string>();
        var start = 0; char? quote = null;
        for (var i = 0; i < s.Length; i++)
        {
            if (quote is not null) { if (s[i] == quote) quote = null; continue; }
            if (s[i] is '\'' or '"') { quote = s[i]; continue; }
            if (string.CompareOrdinal(s, i, sep, 0, sep.Length) == 0) { parts.Add(s[start..i]); start = i + sep.Length; i += sep.Length - 1; }
        }
        parts.Add(s[start..]);
        return parts;
    }
}
