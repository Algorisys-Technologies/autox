using System.Text.Json;
using System.Text.RegularExpressions;
using Rpa.Vb6;

namespace Rpa.Core.Tests;

public partial class Vb6BinaryTests
{
    private static readonly string Clix = Path.Combine(AppContext.BaseDirectory, "vb6", "Clix.exe");

    [Fact]
    public void Reads_project_objects_and_forms()
    {
        var p = Vb6Binary.Read(Clix);
        Assert.Equal("Project1", p.ProjectName);
        Assert.False(p.PCode);
        Assert.Equal("MSVBVM60.DLL", p.Runtime, ignoreCase: true);
        Assert.Empty(p.Warnings);
        Assert.Equal(["frmMain", "frmSplashScreen", "frmSlike"], p.Forms.Select(f => f.Name));
        Assert.Contains(p.Objects, o => o.Name == "modGame" && o.Kind == Vb6ObjectKind.Module);
        Assert.Equal(3, p.Objects.Count(o => o.Kind == Vb6ObjectKind.Form));
        Assert.Equal("frmNew", p.Forms[0].Caption);
        Assert.Equal(32, p.Forms[0].Controls.Count);
    }

    [Fact]
    public void Decodes_types_captions_arrays_and_reach()
    {
        var main = Vb6Binary.Read(Clix).Forms[0].Controls.ToDictionary(c => c.DisplayName);

        var undo = main["cmdUndo"];
        Assert.Equal(("VB.CommandButton", "<-- UNDO (zadnji potez)", Reach.Window, "ThunderRT6CommandButton"),
            (undo.TypeName, undo.Caption, undo.Reach, undo.WindowClass));

        Assert.Equal(("VB.Label", "JOCKER", Reach.Windowless), (main["lblJocker"].TypeName, main["lblJocker"].Caption, main["lblJocker"].Reach));
        Assert.Equal(Reach.Windowless, main["shpKuglaBonus(1)"].Reach);
        Assert.Equal(("VB.Line", 0), (main["lineGrid(0)"].TypeName, main["lineGrid(0)"].Index!.Value));
        Assert.Equal(Reach.Invisible, main["tmrAutoPlay"].Reach);
        Assert.Equal("&3. Shifter", main["mnuGameModeSelect(3)"].Caption);
        Assert.Equal(Reach.Menu, main["mnuGameModeSelect(3)"].Reach);
    }

    [Fact]
    public void Analysis_flags_windowless_controls()
    {
        var a = Vb6Analysis.Of(Vb6Binary.Read(Clix));
        Assert.Equal(33, a.Controls);
        Assert.Equal(12, a.ByReach[Reach.Windowless]);   // 8 Labels, 3 Shapes, 1 Line
        Assert.Contains(a.Notes, n => n.StartsWith("12 windowless controls"));
        Assert.Empty(a.Components);
    }

    [Fact]
    public void Text_and_json_reports_render()
    {
        var p = Vb6Binary.Read(Clix);
        var text = Vb6Report.Text(p, "Clix.exe");
        Assert.Contains("VB6 project Project1  (Clix.exe)", text);
        Assert.Contains("windowless", text);
        Assert.Contains("cmdUndo", text);
        Assert.DoesNotContain("cmdUndo", Vb6Report.Text(p, details: false));

        using var doc = JsonDocument.Parse(Vb6Report.Json(p));
        var forms = doc.RootElement.GetProperty("project").GetProperty("forms");
        Assert.Equal(3, forms.GetArrayLength());
        Assert.Equal("Windowless", forms[0].GetProperty("controls").EnumerateArray()
            .First(c => c.GetProperty("name").GetString() == "lblJocker").GetProperty("reach").GetString());
    }

    [Fact]
    public void Rejects_files_that_are_not_vb6()
    {
        var notPe = Assert.Throws<InvalidDataException>(() => Vb6Binary.Read("hello"u8.ToArray()));
        Assert.Contains("Not a Windows executable", notPe.Message);

        // A .NET assembly is a PE32 file without a VB header. This one even contains the "VB5!" magic in its code.
        var dotnet = Assert.Throws<InvalidDataException>(() => Vb6Binary.Read(typeof(Vb6Binary).Assembly.Location));
        Assert.Contains("No VB5/VB6 header", dotnet.Message);
    }

    [Fact]
    public void Damaged_files_fail_cleanly()
    {
        var good = File.ReadAllBytes(Clix);
        var rng = new Random(7);
        for (var round = 0; round < 300; round++)
        {
            var b = (byte[])good.Clone();
            if (round % 3 == 0) Array.Resize(ref b, rng.Next(0x200, b.Length));   // truncated
            for (var i = 0; i < 40; i++) b[rng.Next(0x200, b.Length)] = (byte)rng.Next(256);   // corrupted
            try
            {
                var p = Vb6Binary.Read(b);
                _ = Vb6Report.Text(p);
                _ = Vb6Report.Json(p);
            }
            catch (InvalidDataException) { }   // the only acceptable failure
        }
    }

    [Theory]
    [InlineData(0x018001u, Vb6ObjectKind.Module)]
    [InlineData(0x118803u, Vb6ObjectKind.Class)]
    [InlineData(0x118003u, Vb6ObjectKind.Class)]
    [InlineData(0x018083u, Vb6ObjectKind.Form)]
    [InlineData(0x1DA003u, Vb6ObjectKind.UserControl)]
    public void Object_kinds_from_flags(uint flags, Vb6ObjectKind kind) => Assert.Equal(kind, Vb6Binary.KindOf(flags));

    /// <summary>
    /// Optional: set RPA_VB6_CORPUS to a folder of VB6 repos (each with .exe and .frm files) to check the
    /// parser against the sources. Every control found must exist in the form's .frm, and captions must match.
    /// </summary>
    [Fact]
    public void Corpus_matches_frm_sources()
    {
        var root = Environment.GetEnvironmentVariable("RPA_VB6_CORPUS");
        Assert.SkipWhen(string.IsNullOrEmpty(root) || !Directory.Exists(root), "Set RPA_VB6_CORPUS to run this test.");

        int checkedForms = 0, captionsOk = 0, captionsBad = 0;
        var invented = new List<string>();
        foreach (var repo in Directory.GetDirectories(root!))
        {
            var sources = Directory.EnumerateFiles(repo, "*.*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".frm", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".ctl", StringComparison.OrdinalIgnoreCase))
                .Select(ParseFrm).GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                // Repos with several builds have several sources per form name: accept a control from any of them.
                .ToDictionary(g => g.Key, g => new FrmSource(g.Key, [.. g.SelectMany(f => f.Controls)],
                    g.SelectMany(f => f.Captions).GroupBy(kv => kv.Key).ToDictionary(kv => kv.Key, kv => kv.First().Value)), StringComparer.OrdinalIgnoreCase);
            foreach (var exe in Directory.EnumerateFiles(repo, "*.exe", SearchOption.AllDirectories))
            {
                Vb6Project p;
                try { p = Vb6Binary.Read(exe); }
                catch (InvalidDataException) { continue; }   // setup programs and other non-VB files
                foreach (var form in p.Forms)
                {
                    if (!sources.TryGetValue(form.Name, out var src)) continue;
                    checkedForms++;
                    foreach (var c in form.Controls)
                    {
                        if (!src.Controls.Contains(c.Name)) invented.Add($"{Path.GetFileName(exe)}:{form.Name}.{c.Name}");
                        if (c.Caption is null || !src.Captions.TryGetValue(c.DisplayName, out var want)) continue;
                        if (c.Caption == want) captionsOk++; else captionsBad++;
                    }
                }
            }
        }
        Assert.True(checkedForms > 0, "No exe forms matched a .frm file.");
        // A different build can rename a control, so allow a few; the parser itself should invent none.
        Assert.True(invented.Count <= checkedForms / 20, $"Controls not in the sources: {string.Join(", ", invented.Take(20))}");
        Assert.True(captionsOk >= 20 * Math.Max(1, captionsBad), $"captions ok {captionsOk}, wrong {captionsBad}");
        TestContext.Current.SendDiagnosticMessage($"forms {checkedForms}, captions ok {captionsOk}, wrong {captionsBad}, unknown names {invented.Count}");
    }

    private sealed record FrmSource(string Name, HashSet<string> Controls, Dictionary<string, string> Captions);

    [GeneratedRegex(@"^\s*Begin\s+(\S+)\s+(\S+)")]
    private static partial Regex BeginLine();

    [GeneratedRegex(@"^\s*Caption\s*=\s*""(.*)""\s*$")]
    private static partial Regex CaptionLine();

    /// <summary>Control names and captions from a .frm/.ctl. Captions are keyed like Vb6Control.DisplayName: "name" or "name(index)".</summary>
    private static FrmSource ParseFrm(string path)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        string? form = null, current = null, caption = null, index = null;
        var controls = new HashSet<string>(StringComparer.Ordinal);
        var captions = new Dictionary<string, string>(StringComparer.Ordinal);
        void Flush()
        {
            if (current is not null && caption is not null) captions.TryAdd(index is null ? current : $"{current}({index})", caption);
            current = caption = index = null;
        }
        foreach (var line in File.ReadAllLines(path, System.Text.Encoding.GetEncoding(1252)))
        {
            if (BeginLine().Match(line) is { Success: true } b)
            {
                Flush();
                current = b.Groups[2].Value;
                form ??= current;
                controls.Add(current);
            }
            else if (line.Trim() == "End") Flush();
            else if (current is null) continue;
            else if (CaptionLine().Match(line) is { Success: true } c) caption ??= c.Groups[1].Value.Replace("\"\"", "\"");
            else if (IndexLine().Match(line) is { Success: true } i) index = i.Groups[1].Value;
        }
        Flush();
        return new(form ?? Path.GetFileNameWithoutExtension(path), controls, captions);
    }

    [GeneratedRegex(@"^\s*Index\s*=\s*(\d+)")]
    private static partial Regex IndexLine();
}
