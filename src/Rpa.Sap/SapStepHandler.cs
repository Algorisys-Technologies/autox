using System.Globalization;
using System.Text.Json;
using Rpa.Core.Flows;
using Rpa.Core.Runtime;

namespace Rpa.Sap;

/// <summary>Runs the sap* steps. One current session per robot: sapConnect sets it, the other steps use it.</summary>
public sealed class SapStepHandler(Func<TimeSpan, ISapGui>? attach = null) : IStepHandler
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(200);
    private readonly Func<TimeSpan, ISapGui> _attach = attach ?? (t => OperatingSystem.IsWindows()
        ? SapGuiCom.Attach(t)
        : throw new PlatformNotSupportedException("SAP GUI steps need Windows with SAP GUI installed."));
    private ISapGui? _gui;
    private ISapSession? _session;

    public bool CanHandle(FlowStep step) => step is SapConnectStep or SapTransactionStep or SapSetStep or SapPressStep or SapSendKeyStep
        or SapGetTextStep or SapWaitStep or SapStatusStep or SapReadGridStep or SapCallStep;

    public async Task ExecuteAsync(FlowStep step, StepContext ctx, CancellationToken ct)
    {
        switch (step)
        {
            case SapConnectStep s:
                await ConnectAsync(s, ctx, ct);
                break;
            case SapTransactionStep s:
                Session().StartTransaction(ctx.Text(s.Code));
                break;
            case SapSetStep s:
            {
                var property = ctx.Text(s.Property);
                (await FindAsync(ctx.Text(s.Id), ctx, ct)).Set(property, Convert(property, ctx.Text(s.Value)));
                break;
            }
            case SapPressStep s:
                Press(await FindAsync(ctx.Text(s.Id), ctx, ct));
                break;
            case SapSendKeyStep s:
                (await FindAsync(ctx.Text(s.Window), ctx, ct)).Call("sendVKey", SapKeys.Parse(ctx.Text(s.Keys)));
                break;
            case SapGetTextStep s:
                ctx.Variables[s.Into] = ToVariable((await FindAsync(ctx.Text(s.Id), ctx, ct)).Get(ctx.Text(s.Property)));
                break;
            case SapWaitStep s:
            {
                var ok = await WaitAsync(ctx.Text(s.Id), s.Gone, ctx.Timeout, ct);
                if (s.Into is not null) ctx.Variables[s.Into] = ok;
                if (!ok && s.Required)
                    throw new TimeoutException($"SAP element '{ctx.Text(s.Id)}' {(s.Gone ? "is still there" : "did not appear")} after {ctx.Timeout.TotalSeconds:0.#} s.");
                break;
            }
            case SapStatusStep s:
            {
                var (text, type) = Status();
                ctx.Variables[s.Into] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["text"] = text, ["type"] = type };
                if (s.FailOnError && type is "E" or "A") throw new InvalidOperationException($"SAP {(type == "A" ? "abort" : "error")}: {text}");
                break;
            }
            case SapReadGridStep s:
                ctx.Variables[s.Into] = ReadGrid(await FindAsync(ctx.Text(s.Id), ctx, ct), s.Columns?.Select(ctx.Text).ToList(), s.MaxRows, ct);
                break;
            case SapCallStep s:
            {
                var args = s.Args.Select(a => Arg(a, ctx)).ToArray();
                var result = (await FindAsync(ctx.Text(s.Id), ctx, ct)).Call(ctx.Text(s.Method), args);
                if (s.Into is not null) ctx.Variables[s.Into] = ToVariable(result);
                break;
            }
        }
    }

    private ISapSession Session() => _session ?? throw new InvalidOperationException("No SAP session: start the flow with a sapConnect step.");

    private async Task ConnectAsync(SapConnectStep s, StepContext ctx, CancellationToken ct)
    {
        _gui ??= _attach(ctx.Timeout);
        var wanted = s.Connection is null ? null : ctx.Text(s.Connection);
        var connections = _gui.Connections();
        var conn = wanted is null
            ? connections.FirstOrDefault() ?? throw new InvalidOperationException("No SAP connection is open. Set connection to the SAP Logon entry to open.")
            : connections.FirstOrDefault(c => string.Equals(c.Description, wanted, StringComparison.OrdinalIgnoreCase)) ?? Open(wanted, ctx);

        var deadline = DateTime.UtcNow + ctx.Timeout;
        IReadOnlyList<ISapSession> sessions;
        while ((sessions = conn.Sessions()).Count <= s.Session)
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException($"SAP connection '{conn.Description}' has no session {s.Session} (it has {sessions.Count}).");
            await Task.Delay(Poll, ct);
        }
        _session = sessions[s.Session];

        if (s.User is not null && _session.FindById(LogonUser) is not null) await LogOnAsync(s, ctx, ct);
        ctx.Log($"    SAP session: {conn.Description} #{s.Session}, transaction {_session.Transaction}");
    }

    private ISapConnection Open(string description, StepContext ctx)
    {
        ctx.Log($"    opening SAP Logon entry '{description}'");
        return _gui!.OpenConnection(description);
    }

    private const string LogonClient = "wnd[0]/usr/txtRSYST-MANDT", LogonUser = "wnd[0]/usr/txtRSYST-BNAME",
        LogonPassword = "wnd[0]/usr/pwdRSYST-BCODE", LogonLanguage = "wnd[0]/usr/txtRSYST-LANGU";

    private async Task LogOnAsync(SapConnectStep s, StepContext ctx, CancellationToken ct)
    {
        var session = Session();
        void Field(string id, string? value)
        {
            if (value is not null) (session.FindById(id) ?? throw new InvalidOperationException($"Logon field '{id}' not found.")).Set("text", ctx.Text(value));
        }
        Field(LogonClient, s.Client);
        Field(LogonUser, s.User);
        Field(LogonPassword, s.Password);
        Field(LogonLanguage, s.Language);
        (session.FindById("wnd[0]") ?? throw new InvalidOperationException("SAP window wnd[0] not found.")).Call("sendVKey", 0);

        // SAP answers synchronously; give a moment for the next screen, then check what happened.
        await Task.Delay(Poll, ct);
        var (text, type) = Status();
        if (type is "E" or "A") throw new InvalidOperationException($"SAP logon failed: {text}");
        if (session.FindById(LogonUser) is not null) throw new InvalidOperationException($"SAP logon screen still shown{(text.Length > 0 ? $": {text}" : ".")}");
        if (session.FindById("wnd[1]") is not null)
            ctx.Log("    note: a popup (wnd[1]) is open after logon, e.g. the multiple-logon dialog; handle it with sapWait and sapPress.");
    }

    private (string Text, string Type) Status()
    {
        var bar = Session().FindById("wnd[0]/sbar");
        return bar is null ? ("", "") : (bar.Get("Text") as string ?? "", bar.Get("MessageType") as string ?? "");
    }

    /// <summary>Waits until the element exists, within the step's timeout.</summary>
    private async Task<ISapComponent> FindAsync(string id, StepContext ctx, CancellationToken ct)
    {
        var session = Session();
        var deadline = DateTime.UtcNow + ctx.Timeout;
        while (true)
        {
            if (session.FindById(id) is { } c) return c;
            if (DateTime.UtcNow > deadline)
            {
                var (text, _) = Status();
                throw new InvalidOperationException($"SAP element '{id}' not found in transaction {session.Transaction}"
                    + (text.Length > 0 ? $" (status bar: {text})" : "") + ". Check the id with SAP's script recorder.");
            }
            await Task.Delay(Poll, ct);
        }
    }

    private async Task<bool> WaitAsync(string id, bool gone, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while ((Session().FindById(id) is null) != gone)
        {
            if (DateTime.UtcNow > deadline) return false;
            await Task.Delay(Poll, ct);
        }
        return true;
    }

    /// <summary>Buttons press; tabs, radio buttons and menu items select; check boxes toggle.</summary>
    private static void Press(ISapComponent c)
    {
        switch (c.Type)
        {
            case "GuiTab" or "GuiRadioButton" or "GuiMenu":
                c.Call("select");
                break;
            case "GuiCheckBox":
                c.Set("selected", c.Get("selected") is not true);
                break;
            default:
                c.Call("press");
                break;
        }
    }

    /// <summary>Text and key stay text; selected is a boolean; other properties take true/false and integers as such.</summary>
    public static object Convert(string property, string value)
    {
        if (property.Equals("text", StringComparison.OrdinalIgnoreCase) || property.Equals("key", StringComparison.OrdinalIgnoreCase)) return value;
        if (bool.TryParse(value, out var b)) return b;
        if (property.Equals("selected", StringComparison.OrdinalIgnoreCase))
            throw new FormatException($"selected must be true or false (got '{value}').");
        return int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i) ? i : value;
    }

    private static object? Arg(JsonElement a, StepContext ctx) => a.ValueKind switch
    {
        JsonValueKind.String => ctx.Text(a.GetString()!),
        JsonValueKind.Number => a.TryGetInt32(out var i) ? (object)i : a.GetDouble(),   // not "? i : d", which makes every number a double
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static object? ToVariable(object? v) => v switch
    {
        null or string or bool => v,
        int or long or short or double or float or decimal => System.Convert.ToDouble(v, CultureInfo.InvariantCulture),
        ISapComponent c => c.Type,
        _ => v.ToString(),
    };

    /// <summary>ALV grid rows. Rows load as they scroll into view, so page through with FirstVisibleRow.</summary>
    private static List<object?> ReadGrid(ISapComponent grid, List<string>? columns, int maxRows, CancellationToken ct)
    {
        columns ??= grid.GetList("ColumnOrder").Select(c => c?.ToString() ?? "").ToList();
        var rowCount = System.Convert.ToInt32(grid.Get("RowCount"), CultureInfo.InvariantCulture);
        var visible = Math.Max(1, System.Convert.ToInt32(grid.Get("VisibleRowCount") ?? 1, CultureInfo.InvariantCulture));
        var rows = new List<object?>();
        for (var r = 0; r < Math.Min(rowCount, maxRows); r++)
        {
            ct.ThrowIfCancellationRequested();
            if (r % visible == 0) grid.Set("FirstVisibleRow", r);
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var col in columns) row[col] = grid.Call("GetCellValue", r, col)?.ToString();
            rows.Add(row);
        }
        return rows;
    }
}
