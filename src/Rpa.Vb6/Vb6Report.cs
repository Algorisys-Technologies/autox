using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rpa.Vb6;

/// <summary>Automation-oriented findings derived from a <see cref="Vb6Project"/>.</summary>
public sealed record Vb6Analysis(
    int Controls,
    IReadOnlyDictionary<Reach, int> ByReach,
    IReadOnlyList<(string TypeName, int Count, Reach Reach, string Hint)> Types,
    IReadOnlyList<string> Components,
    IReadOnlyList<string> Notes)
{
    public static Vb6Analysis Of(Vb6Project p)
    {
        var all = p.Forms.SelectMany(f => f.Controls).ToList();
        var byReach = all.GroupBy(c => c.Reach).ToDictionary(g => g.Key, g => g.Count());
        var types = all.GroupBy(c => c.TypeName)
            .Select(g => (g.Key, g.Count(), g.First().Reach, g.First().Hint))
            .OrderByDescending(t => t.Item2).ThenBy(t => t.Key).ToList();

        var libraries = all.Where(c => c.ProgId is not null)
            .Select(c => ControlCatalog.LibraryOf(c.ProgId!))
            .Where(l => !string.Equals(l, p.ProjectName, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        var components = libraries.Select(l => ControlCatalog.FileOf(l) is { } f ? $"{f} ({l})" : $"{l} (unknown file: look up the library on the source machine)").ToList();

        var notes = new List<string>();
        var fns = p.Declares.Select(d => d.Function).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Has(params string[] names) => names.Any(fns.Contains);

        if ((Has("SetWindowLongA", "SetWindowLongW", "SetWindowLong") && Has("CallWindowProcA", "CallWindowProcW", "CallWindowProc"))
            || p.Objects.Any(o => o.Name.Contains("subclass", StringComparison.OrdinalIgnoreCase)))
            notes.Add("Subclassing: the app intercepts window messages. Message-based actions (BM_CLICK, WM_SETTEXT) may be "
                + "ignored; real input (the default for click and typeText) is safer.");

        var textApis = p.Declares.Select(d => d.Function)
            .Where(f => f.StartsWith("DrawText", StringComparison.OrdinalIgnoreCase) || f.StartsWith("TextOut", StringComparison.OrdinalIgnoreCase)
                || f.StartsWith("ExtTextOut", StringComparison.OrdinalIgnoreCase) || f.StartsWith("DrawState", StringComparison.OrdinalIgnoreCase)
                || f.StartsWith("PolyTextOut", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList();
        if (textApis.Count > 0)
        {
            var unhooked = textApis.Where(f => f.StartsWith("DrawState", StringComparison.OrdinalIgnoreCase)
                || f.StartsWith("PolyTextOut", StringComparison.OrdinalIgnoreCase)).ToList();
            notes.Add($"Draws its own text with {string.Join(", ", textApis)}: gdihook reads ExtTextOut, TextOut, DrawText and DrawTextEx."
                + (unhooked.Count > 0 ? $" {string.Join(", ", unhooked)} is not hooked yet: check that text with gdihook, else use vision." : ""));
        }

        var userControls = p.Objects.Where(o => o.Kind == Vb6ObjectKind.UserControl).Select(o => o.Name).ToList();
        if (userControls.Count > 0)
            notes.Add($"Own UserControls ({string.Join(", ", userControls)}): they usually draw themselves, so expect gdihook or vision.");

        if (byReach.GetValueOrDefault(Reach.Windowless) is var wl and > 0)
            notes.Add($"{wl} windowless controls: win32, msaa and uia cannot see them. Plan on gdihook (text) or vision.");

        var grids = all.Where(c => c.ProgId is { } id && id.Contains("Grid", StringComparison.OrdinalIgnoreCase)).Select(c => c.ProgId!).Distinct().ToList();
        if (grids.Count > 0) notes.Add($"Grids ({string.Join(", ", grids)}): reading cells is the riskiest part. Test them first in the VM.");

        if (p.PCode) notes.Add("Compiled to p-code (not native). This does not change automation.");
        return new(all.Count, byReach, types, components, notes);
    }
}

public static class Vb6Report
{
    public static string Text(Vb6Project p, string? fileName = null, bool details = true)
    {
        var a = Vb6Analysis.Of(p);
        var sb = new StringBuilder();
        var kinds = p.Objects.GroupBy(o => o.Kind).ToDictionary(g => g.Key, g => g.Count());
        sb.AppendLine($"VB6 project {p.ProjectName}{(fileName is null ? "" : $"  ({fileName})")}");
        if (!string.IsNullOrWhiteSpace(p.Description) && p.Description != p.ProjectName) sb.AppendLine($"  {p.Description}");
        sb.AppendLine($"  runtime {p.Runtime}, {(p.PCode ? "p-code" : "native code")}, "
            + $"{kinds.GetValueOrDefault(Vb6ObjectKind.Form)} forms, {kinds.GetValueOrDefault(Vb6ObjectKind.UserControl)} user controls, "
            + $"{kinds.GetValueOrDefault(Vb6ObjectKind.Module)} modules, {kinds.GetValueOrDefault(Vb6ObjectKind.Class)} classes");
        if (a.Components.Count > 0) sb.AppendLine($"  needs {string.Join(", ", a.Components)}");
        var libs = p.Declares.GroupBy(d => LibraryKey(d.Library)).Select(g => $"{g.Key} ({g.Count()})").ToList();
        if (libs.Count > 0) sb.AppendLine($"  calls {string.Join(", ", libs)}");

        sb.AppendLine();
        sb.AppendLine($"Automation outlook: {a.Controls} controls");
        foreach (var r in new[] { Reach.Window, Reach.Windowless, Reach.Painted, Reach.Menu, Reach.Invisible, Reach.Unknown })
            if (a.ByReach.GetValueOrDefault(r) is var n and > 0)
                sb.AppendLine($"  {ReachLabel(r),-11} {n,4}  {string.Join(", ", a.Types.Where(t => t.Reach == r).Select(t => $"{Short(t.TypeName)} {t.Count}"))}");
        sb.AppendLine();
        foreach (var t in a.Types.Where(t => t.Reach is not (Reach.Window or Reach.Invisible or Reach.Menu)))
            sb.AppendLine($"  {Short(t.TypeName)}: {t.Hint}");
        if (a.Notes.Count > 0)
        {
            sb.AppendLine();
            foreach (var n in a.Notes) sb.AppendLine($"  * {n}");
        }

        if (details)
            foreach (var f in p.Forms)
            {
                sb.AppendLine();
                sb.AppendLine($"{Short(f.TypeName)} {f.Name}{(f.Caption is { Length: > 0 } fc ? $"  \"{fc}\"" : "")}  ({f.Controls.Count} controls)");
                foreach (var c in f.Controls)
                {
                    var cap = c.Caption is { Length: > 0 } cc ? $"\"{Clip(cc, 40)}\"" : "";
                    sb.AppendLine($"  {c.DisplayName,-26} {Short(c.TypeName),-22} {ReachLabel(c.Reach),-10} {cap}");
                }
            }

        if (p.Warnings.Count > 0)
        {
            sb.AppendLine();
            foreach (var w in p.Warnings) sb.AppendLine($"warning: {w}");
        }
        return sb.ToString();
    }

    public static string Json(Vb6Project p) => JsonSerializer.Serialize(new { project = p, analysis = AnalysisJson(Vb6Analysis.Of(p)) }, Options);

    private static object AnalysisJson(Vb6Analysis a) => new
    {
        a.Controls,
        byReach = a.ByReach.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
        types = a.Types.Select(t => new { type = t.TypeName, count = t.Count, reach = t.Reach.ToString(), hint = t.Hint }),
        a.Components,
        a.Notes,
    };

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private static string ReachLabel(Reach r) => r switch
    {
        Reach.Window => "window",
        Reach.Windowless => "windowless",
        Reach.Painted => "painted",
        Reach.Menu => "menu",
        Reach.Invisible => "invisible",
        _ => "unknown",
    };

    /// <summary>"USER32.DLL" and "user32" are the same library.</summary>
    private static string LibraryKey(string lib)
    {
        var l = lib.Trim().ToLowerInvariant();
        return l.EndsWith(".dll", StringComparison.Ordinal) ? l[..^4] : l;
    }

    private static string Short(string typeName) => typeName.StartsWith("VB.", StringComparison.Ordinal) ? typeName[3..] : typeName;

    private static string Clip(string s, int max)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}
