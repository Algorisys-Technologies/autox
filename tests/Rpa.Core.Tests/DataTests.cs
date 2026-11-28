using Rpa.Core.Drivers;
using Rpa.Core.Flows;
using Rpa.Core.Runtime;
using Rpa.Data;

namespace Rpa.Core.Tests;

public sealed class DataTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rpa-data-" + Guid.NewGuid().ToString("N"));

    public DataTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string F(string name) => Path.Combine(_dir, name);

    [Fact]
    public void Csv_quoting_round_trips()
    {
        File.WriteAllText(F("in.csv"), "﻿Name,Note,Amount\r\n\"Lovelace, Ada\",\"said \"\"hi\"\"\nnext line\",12.5\r\nGrace,,7\r\n,,\r\n");
        var t = TableIO.Read(F("in.csv"));
        Assert.Equal(["Name", "Note", "Amount"], t.Columns);
        Assert.Equal(2, t.Rows.Count);   // the blank row is skipped
        Assert.Equal("Lovelace, Ada", t.Rows[0]["name"]);
        Assert.Equal("said \"hi\"\nnext line", t.Rows[0]["Note"]);

        TableIO.Write(F("out.csv"), t);
        var back = TableIO.Read(F("out.csv"));
        Assert.Equal(t.Rows[0]["Note"], back.Rows[0]["Note"]);
        Assert.Equal("7", back.Rows[1]["Amount"]);
    }

    [Fact]
    public void Excel_round_trip_keeps_numbers_and_appends()
    {
        var path = F("book.xlsx");
        TableIO.Write(path, new Table(["Invoice", "Amount", "Paid"],
        [
            new(StringComparer.OrdinalIgnoreCase) { ["Invoice"] = "INV1001", ["Amount"] = 120.0, ["Paid"] = true },
            new(StringComparer.OrdinalIgnoreCase) { ["Invoice"] = "INV1002", ["Amount"] = 75.5, ["Paid"] = false },
        ]), "Invoices");
        TableIO.Append(path, new(StringComparer.OrdinalIgnoreCase) { ["Invoice"] = "INV1003", ["Amount"] = "310.25", ["Status"] = "new" }, "Invoices");

        var t = TableIO.Read(path, "invoices");
        Assert.Equal(["Invoice", "Amount", "Paid", "Status"], t.Columns);
        Assert.Equal(3, t.Rows.Count);
        Assert.Equal(75.5, t.Rows[1]["Amount"]);
        Assert.Equal(true, t.Rows[0]["Paid"]);
        Assert.Equal("new", t.Rows[2]["Status"]);
        Assert.Throws<KeyNotFoundException>(() => TableIO.Read(path, "Nope"));
    }

    [Fact]
    public void Headerless_tables_use_column_letters()
    {
        File.WriteAllText(F("raw.csv"), "a,b\nc,d\n");
        var t = TableIO.Read(F("raw.csv"), hasHeader: false);
        Assert.Equal(["A", "B"], t.Columns);
        Assert.Equal("c", t.Rows[1]["A"]);
    }

    private sealed class NoDesktop : IDesktop
    {
        public IReadOnlyList<WindowRef> Windows() => [];
        public int Launch(string path, string? arguments, string? workingDirectory) => 0;
        public void Activate(nint windowHandle) { }
        public void Close(nint windowHandle) { }
        public void PressKeys(IReadOnlyList<KeyChord> chords) { }
        public void Screenshot(string path) { }
    }

    [Fact]
    public async Task Flow_loops_over_excel_rows_and_writes_results()
    {
        TableIO.Write(F("people.xlsx"), new Table(["First Name", "Score"],
        [
            new(StringComparer.OrdinalIgnoreCase) { ["First Name"] = "Ada", ["Score"] = 91.0 },
            new(StringComparer.OrdinalIgnoreCase) { ["First Name"] = "Grace", ["Score"] = 78.0 },
        ]));
        var flow = Flow.FromJson("""
        { "name": "t", "steps": [
          { "type": "readTable", "file": "people.xlsx", "into": "people" },
          { "type": "assert", "condition": "${people.count} == 2" },
          { "type": "loop", "over": "people", "as": "p", "body": [
            { "type": "if", "condition": "${p.Score} >= 80",
              "then": [ { "type": "appendRow", "file": "out/results.csv", "values": { "Name": "${p.First Name}", "Result": "pass" } } ],
              "else": [ { "type": "appendRow", "file": "out/results.csv", "values": { "Name": "${p.First Name}", "Result": "review" } } ] } ] },
          { "type": "readTable", "file": "out/results.csv", "into": "results" },
          { "type": "set", "name": "second", "value": "${results.1.Name}:${results.1.Result}" }
        ] }
        """);
        var desktop = new NoDesktop();
        var runner = new FlowRunner(new SelectorEngine(new DriverRegistry(), desktop), desktop,
            handlers: [new DataStepHandler()], baseDirectory: _dir);
        var r = await runner.RunAsync(flow, ct: TestContext.Current.CancellationToken);
        Assert.True(r.Success, r.Error);
        Assert.Equal("Grace:review", r.Variables["second"]);
    }

    [Fact]
    public async Task Unknown_step_type_without_handler_fails_clearly()
    {
        var desktop = new NoDesktop();
        var runner = new FlowRunner(new SelectorEngine(new DriverRegistry(), desktop), desktop);
        var flow = Flow.FromJson("""{ "name": "t", "steps": [ { "type": "readTable", "file": "x.csv", "into": "x" } ] }""");
        var r = await runner.RunAsync(flow, ct: TestContext.Current.CancellationToken);
        Assert.False(r.Success);
        Assert.Contains("needs a handler", r.Error);
    }
}
