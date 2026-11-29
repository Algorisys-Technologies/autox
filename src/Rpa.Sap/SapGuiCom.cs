using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace Rpa.Sap;

/// <summary>
/// The SAP GUI Scripting API over COM (Windows). Same entry point as VBScript's <c>GetObject("SAPGUI")</c>:
/// the "SAPGUI" object that SAP Logon registers, then <c>GetScriptingEngine</c>. Calls go through IDispatch
/// by name, as in VBScript, so no SAP type library is needed.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class SapGuiCom : ISapGui
{
    private readonly object _app;

    private SapGuiCom(object app) => _app = app;

    /// <summary>Attaches to SAP GUI, starting SAP Logon when it is not running.</summary>
    public static SapGuiCom Attach(TimeSpan timeout)
    {
        var rot = TryGetSapGuiObject();
        if (rot is null)
        {
            var exe = FindSapLogon() ?? throw new InvalidOperationException(
                "SAP GUI is not running and saplogon.exe was not found. Start SAP Logon, or install SAP GUI for Windows.");
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            var deadline = DateTime.UtcNow + timeout;
            while ((rot = TryGetSapGuiObject()) is null)
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("SAP Logon did not start in time.");
                Thread.Sleep(500);
            }
        }
        object? engine;
        try { engine = Invoke(rot, "GetScriptingEngine", BindingFlags.InvokeMethod | BindingFlags.GetProperty); }
        catch (Exception e) when (e is COMException or TargetInvocationException) { engine = null; }
        return new SapGuiCom(engine ?? throw new InvalidOperationException(
            "SAP GUI scripting is disabled. Enable it in SAP GUI Options > Accessibility & Scripting > Scripting, "
            + "and ask the SAP Basis team to set the profile parameter sapgui/user_scripting = TRUE."));
    }

    public IReadOnlyList<ISapConnection> Connections() =>
        Children(_app).Select(c => (ISapConnection)new Connection(c)).ToList();

    public ISapConnection OpenConnection(string description)
    {
        try { return new Connection(Invoke(_app, "OpenConnection", BindingFlags.InvokeMethod, description, true)!); }
        catch (Exception e) when (e is COMException or TargetInvocationException)
        {
            throw new InvalidOperationException($"Could not open the SAP Logon entry '{description}': {Unwrap(e).Message}");
        }
    }

    private sealed class Connection(object com) : ISapConnection
    {
        public string Description => Invoke(com, "Description", BindingFlags.GetProperty) as string ?? "";
        public IReadOnlyList<ISapSession> Sessions() => Children(com).Select(s => (ISapSession)new Session(s)).ToList();
    }

    private sealed class Session(object com) : ISapSession
    {
        public ISapComponent? FindById(string id)
        {
            // findById(id, raise:=False) returns Nothing for a missing element instead of raising.
            var c = Invoke(com, "findById", BindingFlags.InvokeMethod, id, false);
            return c is null ? null : new Component(c);
        }

        public void StartTransaction(string code) => Invoke(com, "StartTransaction", BindingFlags.InvokeMethod, code);

        public string Transaction
        {
            get
            {
                var info = Invoke(com, "Info", BindingFlags.GetProperty);
                return info is null ? "" : Invoke(info, "Transaction", BindingFlags.GetProperty) as string ?? "";
            }
        }
    }

    private sealed class Component(object com) : ISapComponent
    {
        public string Type => Invoke(com, "Type", BindingFlags.GetProperty) as string ?? "";
        public object? Get(string property) => Wrap(Invoke(com, property, BindingFlags.GetProperty));
        public void Set(string property, object? value) => Invoke(com, property, BindingFlags.SetProperty, value);
        public object? Call(string method, params object?[] args) => Wrap(Invoke(com, method, BindingFlags.InvokeMethod, args));
        public IReadOnlyList<object?> GetList(string property) =>
            Invoke(com, property, BindingFlags.GetProperty) is { } coll ? Items(coll).Select(Wrap).ToList() : [];

        /// <summary>COM objects returned by calls become components; plain values pass through.</summary>
        private static object? Wrap(object? v) => v is not null && Marshal.IsComObject(v) ? new Component(v) : v;
    }

    private static IEnumerable<object> Children(object parent) =>
        Invoke(parent, "Children", BindingFlags.GetProperty) is { } c ? Items(c) : [];

    /// <summary>GuiComponentCollection: Count and ElementAt(i).</summary>
    private static IEnumerable<object> Items(object collection)
    {
        var count = Convert.ToInt32(Invoke(collection, "Count", BindingFlags.GetProperty));
        for (var i = 0; i < count; i++)
            if (Invoke(collection, "ElementAt", BindingFlags.InvokeMethod, i) is { } item) yield return item;
    }

    private static object? Invoke(object target, string name, BindingFlags flags, params object?[] args)
    {
        try { return target.GetType().InvokeMember(name, flags, null, target, args); }
        catch (TargetInvocationException e) when (e.InnerException is not null) { throw Unwrap(e); }
    }

    private static Exception Unwrap(Exception e) => e is TargetInvocationException { InnerException: { } inner } ? inner : e;

    private static string? FindSapLogon()
    {
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
        {
            var p = Path.Combine(root, "SAP", "FrontEnd", "SAPgui", "saplogon.exe");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    // GetObject("SAPGUI"): parse the display name to a moniker and bind it. Returns null when SAP Logon is not running.
    private static object? TryGetSapGuiObject()
    {
        if (CreateBindCtx(0, out var ctx) != 0) return null;
        try
        {
            if (MkParseDisplayName(ctx, "SAPGUI", out _, out var moniker) != 0) return null;
            var iid = IID_IDispatch;
            moniker.BindToObject(ctx, null!, ref iid, out var obj);
            return obj;
        }
        catch (COMException) { return null; }
        finally { Marshal.ReleaseComObject(ctx); }
    }

    private static readonly Guid IID_IDispatch = new("00020400-0000-0000-C000-000000000046");

    [DllImport("ole32.dll")]
    private static extern int CreateBindCtx(uint reserved, out IBindCtx ctx);

    [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
    private static extern int MkParseDisplayName(IBindCtx ctx, string name, out uint eaten, out IMoniker moniker);
}
