using Rpa.Core.Drivers;
using Rpa.Core.Flows;
using Rpa.Core.Runtime;
using Rpa.Sap;

namespace Rpa.Core.Tests;

public class SapTests
{
    // ------------------------------------------------------------ a fake SAP GUI

    private sealed class FakeComponent(string type) : ISapComponent
    {
        public string Type => type;
        public Dictionary<string, object?> Props { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Func<object?[], object?>> Methods { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Calls { get; } = [];
        public object? Get(string property) => Props.TryGetValue(property, out var v) ? v : throw new InvalidOperationException($"no property {property}");
        public void Set(string property, object? value) { Props[property] = value; Calls.Add($"{property}={value}"); }
        public object? Call(string method, params object?[] args)
        {
            Calls.Add($"{method}({string.Join(",", args)})");
            return Methods.TryGetValue(method, out var f) ? f(args) : null;
        }
        public IReadOnlyList<object?> GetList(string property) => (IReadOnlyList<object?>)Get(property)!;
    }

    private sealed class FakeSession : ISapSession
    {
        public Dictionary<string, FakeComponent> Elements { get; } = new(StringComparer.Ordinal);
        public string Transaction { get; set; } = "SESSION_MANAGER";
        public ISapComponent? FindById(string id) { lock (Elements) return Elements.GetValueOrDefault(id); }
        public void StartTransaction(string code) => Transaction = code;
        public FakeComponent Add(string id, string type)
        {
            var c = new FakeComponent(type);
            lock (Elements) Elements[id] = c;
            return c;
        }
        public void Remove(string id) { lock (Elements) Elements.Remove(id); }
        public FakeComponent Status => Elements["wnd[0]/sbar"];
    }

    private sealed class FakeConnection(string description) : ISapConnection
    {
        public string Description => description;
        public List<FakeSession> SessionList { get; } = [];
        public IReadOnlyList<ISapSession> Sessions() => SessionList;
    }

    private sealed class FakeGui : ISapGui
    {
        public List<FakeConnection> Open { get; } = [];
        public IReadOnlyList<ISapConnection> Connections() => Open;
        public ISapConnection OpenConnection(string description)
        {
            var c = new FakeConnection(description);
            c.SessionList.Add(LogonScreen());
            Open.Add(c);
            return c;
        }
    }

    /// <summary>A session on the logon screen: Enter logs on when the password is "secret".</summary>
    private static FakeSession LogonScreen()
    {
        var s = new FakeSession();
        var bar = s.Add("wnd[0]/sbar", "GuiStatusbar");
        bar.Props["Text"] = ""; bar.Props["MessageType"] = "";
        foreach (var f in new[] { "txtRSYST-MANDT", "txtRSYST-BNAME", "pwdRSYST-BCODE", "txtRSYST-LANGU" })
            s.Add($"wnd[0]/usr/{f}", f.StartsWith("pwd") ? "GuiPasswordField" : "GuiTextField").Props["text"] = "";
        s.Add("wnd[0]", "GuiMainWindow").Methods["sendVKey"] = _ =>
        {
            if (s.FindById("wnd[0]/usr/txtRSYST-BNAME") is null) return null;
            if ((string?)s.Elements["wnd[0]/usr/pwdRSYST-BCODE"].Props["text"] == "secret")
            {
                foreach (var id in s.Elements.Keys.Where(k => k.Contains("RSYST")).ToList()) s.Remove(id);
                s.Transaction = "SESSION_MANAGER";
            }
            else { bar.Props["Text"] = "Name or password is incorrect (repeat logon)"; bar.Props["MessageType"] = "E"; }
            return null;
        };
        return s;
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

    private readonly FakeGui _gui = new();
    private readonly List<string> _log = [];

    private Task<FlowResult> Run(string steps, IReadOnlyDictionary<string, object?>? objects = null)
    {
        var desktop = new NoDesktop();
        var runner = new FlowRunner(new SelectorEngine(new DriverRegistry(), desktop), desktop, _log.Add,
            handlers: [new SapStepHandler(_ => _gui)]);
        return runner.RunAsync(Flow.FromJson($$"""{ "name": "sap", "steps": {{steps}} }"""), ct: TestContext.Current.CancellationToken, objects: objects);
    }

    private const string Connect = """
        { "type": "sapConnect", "connection": "PRD - Production", "client": "100", "user": "RPA", "password": "${secrets.sap}", "language": "EN" }
        """;
    private static readonly Dictionary<string, object?> Secrets = new() { ["secrets"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["sap"] = "secret" } };

    // ------------------------------------------------------------ tests

    [Fact]
    public async Task Connect_opens_the_logon_entry_and_logs_on()
    {
        var r = await Run($"[ {Connect} ]", Secrets);
        Assert.True(r.Success, r.Error);
        var session = _gui.Open.Single().SessionList[0];
        Assert.Null(session.FindById("wnd[0]/usr/txtRSYST-BNAME"));   // past the logon screen
        Assert.Contains(_log, l => l.Contains("opening SAP Logon entry 'PRD - Production'"));
        Assert.DoesNotContain(_log, l => l.Contains("secret"));
    }

    [Fact]
    public async Task Wrong_password_fails_with_the_status_bar_text()
    {
        var r = await Run($"[ {Connect} ]", new Dictionary<string, object?> { ["secrets"] = new Dictionary<string, object?> { ["sap"] = "nope" } });
        Assert.False(r.Success);
        Assert.Contains("SAP logon failed: Name or password is incorrect", r.Error);
    }

    [Fact]
    public async Task Attaches_to_an_open_connection_without_logging_on_again()
    {
        var conn = new FakeConnection("DEV");
        var s0 = new FakeSession(); s0.Add("wnd[0]/sbar", "GuiStatusbar");
        var s1 = new FakeSession(); s1.Add("wnd[0]/sbar", "GuiStatusbar");
        conn.SessionList.AddRange([s0, s1]);
        _gui.Open.Add(conn);
        var r = await Run("""[ { "type": "sapConnect", "session": 1 }, { "type": "sapTransaction", "code": "MM03" } ]""");
        Assert.True(r.Success, r.Error);
        Assert.Equal("MM03", s1.Transaction);
        Assert.Equal("SESSION_MANAGER", s0.Transaction);
    }

    [Fact]
    public async Task Order_entry_flow_sets_presses_and_reads()
    {
        var conn = new FakeConnection("PRD - Production");
        var s = new FakeSession();
        conn.SessionList.Add(s);
        _gui.Open.Add(conn);
        var bar = s.Add("wnd[0]/sbar", "GuiStatusbar");
        bar.Props["Text"] = ""; bar.Props["MessageType"] = "";
        var main = s.Add("wnd[0]", "GuiMainWindow");
        var orderType = s.Add("wnd[0]/usr/ctxtVBAK-AUART", "GuiCTextField");
        var partial = s.Add("wnd[0]/usr/chkPARTIAL", "GuiCheckBox"); partial.Props["selected"] = false;
        var tab = s.Add("wnd[0]/usr/tabsTAXI/tabpT02", "GuiTab");
        var save = s.Add("wnd[0]/tbar[0]/btn[11]", "GuiButton");
        save.Methods["press"] = _ => { bar.Props["Text"] = "Order 4711 has been saved"; bar.Props["MessageType"] = "S"; return null; };
        s.Add("wnd[0]/usr/txtNET", "GuiTextField").Props["text"] = "120.50";

        var r = await Run("""
        [ { "type": "sapConnect", "connection": "PRD - Production" },
          { "type": "sapTransaction", "code": "VA01" },
          { "type": "sapSet", "id": "wnd[0]/usr/ctxtVBAK-AUART", "value": "${kind}" },
          { "type": "sapSendKey", "keys": "Enter" },
          { "type": "sapPress", "id": "wnd[0]/usr/tabsTAXI/tabpT02" },
          { "type": "sapPress", "id": "wnd[0]/usr/chkPARTIAL" },
          { "type": "sapGetText", "id": "wnd[0]/usr/txtNET", "into": "net" },
          { "type": "sapPress", "id": "wnd[0]/tbar[0]/btn[11]" },
          { "type": "sapStatus", "into": "st", "failOnError": true },
          { "type": "set", "name": "result", "value": "${st.type}:${st.text}" } ]
        """.Replace("${kind}", "OR"));
        Assert.True(r.Success, r.Error);
        Assert.Equal("VA01", s.Transaction);
        Assert.Equal("OR", orderType.Props["text"]);
        Assert.Equal(["sendVKey(0)"], main.Calls);
        Assert.Equal(["select()"], tab.Calls);
        Assert.Equal(true, partial.Props["selected"]);   // check box toggled
        Assert.Equal("120.50", r.Variables["net"]);
        Assert.Equal("S:Order 4711 has been saved", r.Variables["result"]);
    }

    [Fact]
    public async Task Status_error_fails_when_asked()
    {
        var conn = new FakeConnection("X"); var s = new FakeSession(); conn.SessionList.Add(s); _gui.Open.Add(conn);
        var bar = s.Add("wnd[0]/sbar", "GuiStatusbar"); bar.Props["Text"] = "Material 99 does not exist"; bar.Props["MessageType"] = "E";
        var r = await Run("""[ { "type": "sapConnect" }, { "type": "sapStatus", "failOnError": true } ]""");
        Assert.False(r.Success);
        Assert.Contains("SAP error: Material 99 does not exist", r.Error);
    }

    [Fact]
    public async Task Waits_for_a_popup_and_reports_missing_elements()
    {
        var conn = new FakeConnection("X"); var s = new FakeSession(); conn.SessionList.Add(s); _gui.Open.Add(conn);
        var bar = s.Add("wnd[0]/sbar", "GuiStatusbar");
        bar.Props["Text"] = "Enter a customer"; bar.Props["MessageType"] = "I";
        s.Transaction = "VA01";
        _ = Task.Delay(300, TestContext.Current.CancellationToken).ContinueWith(_ => s.Add("wnd[1]", "GuiModalWindow"), TestContext.Current.CancellationToken);

        var r = await Run("""
        [ { "type": "sapConnect" },
          { "type": "sapWait", "id": "wnd[1]", "timeout": "00:00:03" },
          { "type": "sapWait", "id": "wnd[2]", "timeout": "00:00:00.300", "required": false, "into": "second" },
          { "type": "sapSet", "id": "wnd[0]/usr/txtMISSING", "value": "x", "timeout": "00:00:00.300" } ]
        """);
        Assert.False(r.Success);
        Assert.Equal(false, r.Variables["second"]);
        Assert.Contains("SAP element 'wnd[0]/usr/txtMISSING' not found in transaction VA01 (status bar: Enter a customer)", r.Error);
    }

    [Fact]
    public async Task Reads_an_alv_grid_page_by_page()
    {
        var conn = new FakeConnection("X"); var s = new FakeSession(); conn.SessionList.Add(s); _gui.Open.Add(conn);
        s.Add("wnd[0]/sbar", "GuiStatusbar");
        var grid = s.Add("wnd[0]/usr/cntlGRID/shellcont/shell", "GuiShell");
        grid.Props["ColumnOrder"] = new List<object?> { "MATNR", "MAKTX" };
        grid.Props["RowCount"] = 5;
        grid.Props["VisibleRowCount"] = 2;
        grid.Methods["GetCellValue"] = a => $"{a[1]}-{a[0]}";
        var r = await Run("""
        [ { "type": "sapConnect" },
          { "type": "sapReadGrid", "id": "wnd[0]/usr/cntlGRID/shellcont/shell", "into": "rows" },
          { "type": "set", "name": "last", "value": "${rows.count} ${rows.4.MATNR} ${rows.4.maktx}" } ]
        """);
        Assert.True(r.Success, r.Error);
        Assert.Equal("5 MATNR-4 MAKTX-4", r.Variables["last"]);
        Assert.Equal(["FirstVisibleRow=0", "FirstVisibleRow=2", "FirstVisibleRow=4"], grid.Calls.Where(c => c.StartsWith("FirstVisibleRow")));
    }

    [Fact]
    public async Task Call_passes_typed_arguments_and_returns_the_result()
    {
        var conn = new FakeConnection("X"); var s = new FakeSession(); conn.SessionList.Add(s); _gui.Open.Add(conn);
        s.Add("wnd[0]/sbar", "GuiStatusbar");
        var grid = s.Add("wnd[0]/usr/cntlGRID/shellcont/shell", "GuiShell");
        grid.Methods["setCurrentCell"] = a => $"{a[0]?.GetType().Name}:{a[0]} {a[1]} {a[2]}";
        var r = await Run("""
        [ { "type": "sapConnect" }, { "type": "set", "name": "col", "value": "MATNR" },
          { "type": "sapCall", "id": "wnd[0]/usr/cntlGRID/shellcont/shell", "method": "setCurrentCell", "args": [3, "${col}", true], "into": "out" } ]
        """);
        Assert.True(r.Success, r.Error);
        Assert.Equal("Int32:3 MATNR True", r.Variables["out"]);
    }

    [Fact]
    public async Task Steps_need_a_session_first()
    {
        var r = await Run("""[ { "type": "sapTransaction", "code": "VA01" } ]""");
        Assert.False(r.Success);
        Assert.Contains("start the flow with a sapConnect step", r.Error);
    }

    [Theory]
    [InlineData("Enter", 0)]
    [InlineData("F8", 8)]
    [InlineData("shift+f3", 15)]
    [InlineData("Ctrl+F1", 25)]
    [InlineData("Ctrl+Shift+F12", 48)]
    [InlineData("Back", 3)]
    [InlineData("Save", 11)]
    [InlineData("82", 82)]
    public void Keys_map_to_vkeys(string keys, int vkey)
    {
        Assert.Equal(vkey, SapKeys.Parse(keys));
        if (vkey <= 48 && keys is not ("Back" or "Save")) Assert.Equal(vkey, SapKeys.Parse(SapKeys.Name(vkey)));
    }

    [Fact]
    public void Unknown_keys_and_bad_values_are_rejected()
    {
        Assert.Throws<FormatException>(() => SapKeys.Parse("Alt+F4"));
        Assert.Throws<FormatException>(() => SapStepHandler.Convert("selected", "yes"));
        Assert.Equal("007", SapStepHandler.Convert("text", "007"));
        Assert.Equal(7, SapStepHandler.Convert("caretPosition", "7"));
    }

    [Fact]
    public void Imports_a_recorded_script()
    {
        const string vbs = """"
        If Not IsObject(application) Then
           Set SapGuiAuto  = GetObject("SAPGUI")
           Set application = SapGuiAuto.GetScriptingEngine
        End If
        If Not IsObject(connection) Then
           Set connection = application.Children(0)
        End If
        If Not IsObject(session) Then
           Set session    = connection.Children(1)
        End If
        If IsObject(WScript) Then
           WScript.ConnectObject session,     "on"
           WScript.ConnectObject application, "on"
        End If
        session.findById("wnd[0]").maximize
        session.findById("wnd[0]/tbar[0]/okcd").text = "/nva01"
        session.findById("wnd[0]").sendVKey 0
        session.findById("wnd[0]/usr/ctxtVBAK-AUART").text = "OR"
        session.findById("wnd[0]/usr/ctxtVBAK-AUART").caretPosition = 2
        session.findById("wnd[0]/usr/txtNOTE").text = "said ""hi"""
        session.findById("wnd[0]/usr/chkPARTIAL").selected = true
        session.findById("wnd[0]/usr/tabsTAXI/tabpT02").select
        session.findById("wnd[0]/usr/cntlGRID/shellcont/shell").setCurrentCell 3,"MATNR"
        session.findById("wnd[0]/usr/cntlGRID/shellcont/shell").doubleClickCurrentCell
        session.findById("wnd[0]/tbar[1]/btn[8]").press
        session.findById("wnd[0]").sendVKey 15
        session.findById("wnd[0]/usr/txtX").text = someVariable
        """";
        var (steps, skipped) = SapScriptImporter.Convert(vbs);

        Assert.Equal(1, Assert.IsType<SapConnectStep>(steps[0]).Session);
        Assert.Collection(steps.Skip(1),
            s => Assert.Equal(("wnd[0]/tbar[0]/okcd", "text", "/nva01"), (((SapSetStep)s).Id, ((SapSetStep)s).Property, ((SapSetStep)s).Value)),
            s => Assert.Equal("Enter", ((SapSendKeyStep)s).Keys),
            s => Assert.Equal("OR", ((SapSetStep)s).Value),
            s => Assert.Equal("said \"hi\"", ((SapSetStep)s).Value),
            s => Assert.Equal(("selected", "true"), (((SapSetStep)s).Property, ((SapSetStep)s).Value)),
            s => Assert.Equal("wnd[0]/usr/tabsTAXI/tabpT02", ((SapPressStep)s).Id),
            s => Assert.Equal(("setCurrentCell", "[3,\"MATNR\"]"), (((SapCallStep)s).Method, System.Text.Json.JsonSerializer.Serialize(((SapCallStep)s).Args))),
            s => Assert.Equal("doubleClickCurrentCell", ((SapCallStep)s).Method),
            s => Assert.Equal("wnd[0]/tbar[1]/btn[8]", ((SapPressStep)s).Id),
            s => Assert.Equal(("wnd[0]", "Shift+F3"), (((SapSendKeyStep)s).Window, ((SapSendKeyStep)s).Keys)));
        Assert.Equal(["""session.findById("wnd[0]/usr/txtX").text = someVariable"""], skipped);

        // The steps round-trip through flow JSON.
        var flow = Flow.FromJson(new Flow { Name = "imported", Steps = steps }.ToJson());
        Assert.Equal(steps.Count, flow.Steps.Count);
    }
}
