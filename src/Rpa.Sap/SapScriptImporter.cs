using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rpa.Core.Flows;

namespace Rpa.Sap;

/// <summary>
/// Converts a script from SAP GUI's script recorder (.vbs) into flow steps:
/// <c>session.findById("…").text = "…"</c> becomes sapSet, <c>.press</c> sapPress, <c>.sendVKey 0</c> sapSendKey,
/// other method calls sapCall. Recorder noise (caretPosition, setFocus, window size) is dropped.
/// </summary>
public static partial class SapScriptImporter
{
    public sealed record Result(List<FlowStep> Steps, List<string> Skipped);

    private static readonly HashSet<string> Noise = new(StringComparer.OrdinalIgnoreCase)
    {
        "caretPosition", "setFocus", "maximize", "resizeWorkingPane", "restore", "iconify", "verticalScrollbar.position",
    };

    // session.findById("id").member [= value | args]
    [GeneratedRegex("""^\s*session\.findById\("(?<id>(?:[^"]|"")*)"\)\.(?<member>[A-Za-z_][\w.]*)\s*(?:=\s*(?<value>.+?)|(?<args>\s.+?))?\s*$""", RegexOptions.IgnoreCase)]
    private static partial Regex FindByIdLine();

    [GeneratedRegex("""^\s*session\.StartTransaction\s*(?:\(\s*)?"(?<code>[^"]+)"\s*\)?\s*$""", RegexOptions.IgnoreCase)]
    private static partial Regex StartTransactionLine();

    // Set connection = application.Children(0) / Set session = connection.Children(1)
    [GeneratedRegex(@"^\s*Set\s+(?<var>connection|session)\s*=\s*\w+\.Children\(\s*(?<n>\d+)\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex ChildLine();

    public static Result Convert(string vbs)
    {
        var steps = new List<FlowStep>();
        var skipped = new List<string>();
        var session = 0;

        foreach (var raw in vbs.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('\'') || line.StartsWith("REM ", StringComparison.OrdinalIgnoreCase)) continue;

            if (ChildLine().Match(line) is { Success: true } child)
            {
                if (child.Groups["var"].Value.Equals("session", StringComparison.OrdinalIgnoreCase))
                    session = int.Parse(child.Groups["n"].Value, CultureInfo.InvariantCulture);
                continue;
            }
            if (StartTransactionLine().Match(line) is { Success: true } tx)
            {
                steps.Add(new SapTransactionStep { Code = tx.Groups["code"].Value });
                continue;
            }
            if (FindByIdLine().Match(line) is not { Success: true } m)
            {
                if (!IsBoilerplate(line)) skipped.Add(line);
                continue;
            }

            var id = m.Groups["id"].Value.Replace("\"\"", "\"");
            var member = m.Groups["member"].Value;
            if (Noise.Contains(member)) continue;

            if (m.Groups["value"].Success)
            {
                var value = Literal(m.Groups["value"].Value);
                if (value is null) { skipped.Add(line); continue; }
                steps.Add(new SapSetStep { Id = id, Property = member, Value = Text(value) });
                continue;
            }

            var args = m.Groups["args"].Success ? Args(m.Groups["args"].Value) : [];
            if (args is null) { skipped.Add(line); continue; }
            switch (member.ToLowerInvariant())
            {
                case "press" or "select" when args.Count == 0:
                    steps.Add(new SapPressStep { Id = id });
                    break;
                case "sendvkey" when args is [int vkey]:
                    steps.Add(new SapSendKeyStep { Window = id, Keys = SapKeys.Name(vkey) });
                    break;
                default:
                    steps.Add(new SapCallStep { Id = id, Method = member, Args = args.Select(a => JsonSerializer.SerializeToElement(a)).ToList() });
                    break;
            }
        }

        // The recorder attaches to an open session; the flow does the same.
        steps.Insert(0, new SapConnectStep { Session = session, Label = "Attach to the open SAP session" });
        return new Result(steps, skipped);
    }

    /// <summary>The recorder's header lines (GetObject, If Not IsObject..., WScript.ConnectObject...).</summary>
    private static bool IsBoilerplate(string line) =>
        Regex.IsMatch(line, @"^(If\b|End If\b|Set\s+\w+\s*=|WScript\.|application\.|connection\.|Dim\b|On Error\b)", RegexOptions.IgnoreCase);

    /// <summary>A VBScript literal: "text" (with "" escapes), a number, True or False.</summary>
    private static object? Literal(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') return s[1..^1].Replace("\"\"", "\"");
        if (s.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        if (int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i)) return i;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    private static string Text(object v) => v switch
    {
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString()!,
    };

    /// <summary>Comma-separated literals; null when one is not a literal (an expression the importer cannot keep).</summary>
    private static List<object>? Args(string s)
    {
        var list = new List<object>();
        foreach (Match part in ArgPart().Matches(s))
        {
            if (Literal(part.Value) is not { } v) return null;
            list.Add(v);
        }
        return list;
    }

    [GeneratedRegex("""("(?:[^"]|"")*"|[^,\s]+)""")]
    private static partial Regex ArgPart();
}
