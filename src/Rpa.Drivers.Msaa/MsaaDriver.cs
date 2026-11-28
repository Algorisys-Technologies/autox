using System.Runtime.InteropServices;
using Accessibility;
using Rpa.Core.Drivers;
using Rpa.Drivers.Win32;

namespace Rpa.Drivers.Msaa;

/// <summary>
/// MSAA / IAccessible through oleacc.dll. Older MFC, ActiveX (including VB6 OCX controls) and Delphi
/// apps often expose better names and default actions here than through UIA.
///
/// Tree shape: the root is the window's client object (OBJID_CLIENT). Child *window* objects are replaced
/// by their client object, so the tree follows the control hierarchy rather than MSAA's
/// window/titlebar/scrollbar/client wrapper levels.
/// </summary>
public sealed class MsaaDriver : IAutomationDriver
{
    public string Name => "msaa";
    public int Priority => 20;

    public DriverFit Probe(nint windowHandle)
    {
        var acc = Oleacc.FromWindow(windowHandle, Oleacc.OBJID_CLIENT);
        if (acc is null) return DriverFit.None;
        return Oleacc.SafeGet(() => acc.accChildCount, 0) > 0 ? DriverFit.Full : DriverFit.Partial;
    }

    public IUiElement? GetRoot(nint windowHandle)
    {
        var acc = Oleacc.FromWindow(windowHandle, Oleacc.OBJID_CLIENT);
        return acc is null ? null : new MsaaElement(acc, Oleacc.CHILDID_SELF, windowHandle, nameOverride: null);
    }
}

/// <summary>An IAccessible object, or a "simple element" (parent object plus child id).</summary>
internal sealed class MsaaElement(IAccessible acc, int childId, nint hwnd, string? nameOverride) : IUiElement
{
    /// <summary>Default actions that mean "activate". accDoDefaultAction is used for these instead of the mouse.</summary>
    private static readonly HashSet<string> ClickActions =
        new(["Press", "Click", "Jump", "Execute", "Check", "Uncheck", "Toggle", "Select", "Switch", "Open"], StringComparer.OrdinalIgnoreCase);

    private ElementInfo? _info;

    public string Driver => "msaa";

    public ElementInfo Info => _info ??= Read();

    public IEnumerable<IUiElement> Children()
    {
        if (childId != Oleacc.CHILDID_SELF) return [];   // simple elements have no children
        var result = new List<IUiElement>();
        foreach (var child in Oleacc.Children(acc))
        {
            switch (child)
            {
                case IAccessible obj:
                    result.Add(Normalize(obj));
                    break;
                case int id:
                    result.Add(new MsaaElement(acc, id, hwnd, null));
                    break;
            }
        }
        return result;
    }

    /// <summary>Window object for a child HWND: use its client object, but keep the window's name (the client's is often empty).</summary>
    private MsaaElement Normalize(IAccessible obj)
    {
        // Roles are usually ints, but MSAA allows a string (BSTR) role: treat that as unknown.
        var role = Oleacc.SafeGet(() => obj.get_accRole(Oleacc.CHILDID_SELF) is int r ? r : 0, 0);
        var childHwnd = Oleacc.WindowOf(obj);
        if (role == MsaaRoles.ROLE_SYSTEM_WINDOW && childHwnd != 0)
        {
            var client = Oleacc.FromWindow(childHwnd, Oleacc.OBJID_CLIENT);
            if (client is not null)
            {
                var name = Oleacc.SafeGet(() => obj.get_accName(Oleacc.CHILDID_SELF), null);
                return new MsaaElement(client, Oleacc.CHILDID_SELF, childHwnd, name);
            }
        }
        return new MsaaElement(obj, Oleacc.CHILDID_SELF, childHwnd != 0 ? childHwnd : hwnd, null);
    }

    public void Click(MouseButton button = MouseButton.Left, bool doubleClick = false)
    {
        if (button == MouseButton.Left && !doubleClick && Info.Extra.TryGetValue("defaultAction", out var action) && ClickActions.Contains(action))
        {
            try { acc.accDoDefaultAction(childId); return; }
            catch (COMException) { /* fall back to a real click */ }
        }
        Input.Click(Info.Bounds, button, doubleClick);
    }

    /// <summary>accValue when the control accepts it (verified), else WM_SETTEXT on its own edit HWND, else focus and type.</summary>
    public void SetText(string text)
    {
        try
        {
            acc.set_accValue(childId, text);
            if (GetText() == text) return;
        }
        catch (COMException) { }
        catch (NotImplementedException) { }

        if (childId == Oleacc.CHILDID_SELF && Info.Role == "edit" && Win32Window.SetText(hwnd, text) && Win32Window.Text(hwnd) == text)
            return;

        Focus();
        Input.SelectAllAndDelete();
        Input.Type(text);
    }

    public string? GetText()
    {
        var value = Oleacc.SafeGet(() => acc.get_accValue(childId), null);
        return string.IsNullOrEmpty(value) ? Oleacc.SafeGet(() => acc.get_accName(childId), null) : value;
    }

    public void Focus()
    {
        try { acc.accSelect(Oleacc.SELFLAG_TAKEFOCUS, childId); }
        catch (COMException) { Input.Click(Info.Bounds); }
    }

    private ElementInfo Read()
    {
        var roleId = Oleacc.SafeGet(() => acc.get_accRole(childId) is int r ? r : 0, 0);
        var state = Oleacc.SafeGet(() => acc.get_accState(childId) is int s ? s : 0, 0);
        var bounds = Rect.Empty;
        try
        {
            acc.accLocation(out var l, out var t, out var w, out var h, childId);
            bounds = new Rect(l, t, w, h);
        }
        catch (COMException) { }

        var extra = new Dictionary<string, string>
        {
            ["msaaRole"] = roleId.ToString(),
            ["state"] = MsaaRoles.StateText(state),
        };
        void Add(string k, string? v) { if (!string.IsNullOrEmpty(v)) extra[k] = v; }
        Add("defaultAction", Oleacc.SafeGet(() => acc.get_accDefaultAction(childId), null));
        Add("description", Oleacc.SafeGet(() => acc.get_accDescription(childId), null));
        Add("shortcut", Oleacc.SafeGet(() => acc.get_accKeyboardShortcut(childId), null));
        if (childId != Oleacc.CHILDID_SELF) extra["childId"] = childId.ToString();
        else if (hwnd != 0) extra["ctrlId"] = Win32Window.ControlId(hwnd).ToString();

        var name = Oleacc.SafeGet(() => acc.get_accName(childId), null);
        if (string.IsNullOrEmpty(name)) name = nameOverride;
        var cls = childId == Oleacc.CHILDID_SELF && hwnd != 0 ? Win32Window.ClassName(hwnd) : null;

        return new ElementInfo
        {
            Role = MsaaRoles.Name(roleId),
            Name = name,
            ClassName = cls,
            Text = Oleacc.SafeGet(() => acc.get_accValue(childId), null),
            Bounds = bounds,
            WindowHandle = hwnd,
            ProcessId = hwnd != 0 ? Win32Window.ProcessId(hwnd) : 0,
            Extra = extra,
        };
    }
}

internal static class Oleacc
{
    public const int OBJID_WINDOW = 0;
    public const int OBJID_CLIENT = unchecked((int)0xFFFFFFFC);
    public const int CHILDID_SELF = 0;
    public const int SELFLAG_TAKEFOCUS = 1;
    private static readonly Guid IID_IAccessible = new("618736E0-3C3D-11CF-810C-00AA00389B71");

    public static IAccessible? FromWindow(nint hwnd, int objectId)
    {
        var iid = IID_IAccessible;
        return AccessibleObjectFromWindow(hwnd, objectId, ref iid, out var obj) >= 0 ? obj as IAccessible : null;
    }

    /// <summary>Children as IAccessible objects or int child ids (simple elements).</summary>
    public static object[] Children(IAccessible acc)
    {
        var count = SafeGet(() => acc.accChildCount, 0);
        if (count <= 0) return [];
        var children = new object[count];
        return AccessibleChildren(acc, 0, count, children, out var obtained) >= 0 ? children[..obtained] : [];
    }

    public static nint WindowOf(IAccessible acc) => WindowFromAccessibleObject(acc, out var hwnd) >= 0 ? hwnd : 0;

    /// <summary>Servers throw for unsupported properties (DISP_E_MEMBERNOTFOUND, E_NOTIMPL, ...). Treat those as "no value".</summary>
    public static T SafeGet<T>(Func<T> get, T fallback)
    {
        try { return get(); }
        catch (COMException) { return fallback; }
        catch (NotImplementedException) { return fallback; }
        catch (InvalidCastException) { return fallback; }
        catch (ArgumentException) { return fallback; }
    }

    // DllImport, not LibraryImport: these marshal COM interfaces and VARIANT arrays through built-in COM interop.
    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(nint hwnd, int objectId, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out object? accessible);

    [DllImport("oleacc.dll")]
    private static extern int AccessibleChildren([MarshalAs(UnmanagedType.Interface)] IAccessible container, int start, int count,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.Struct, SizeParamIndex = 2)] object[] children, out int obtained);

    [DllImport("oleacc.dll")]
    private static extern int WindowFromAccessibleObject([MarshalAs(UnmanagedType.Interface)] IAccessible acc, out nint hwnd);
}

/// <summary>MSAA role ids mapped to the generic role names the other drivers use.</summary>
internal static class MsaaRoles
{
    public const int ROLE_SYSTEM_WINDOW = 0x09;

    private static readonly Dictionary<int, string> Names = new()
    {
        [0x01] = "titlebar", [0x02] = "menubar", [0x03] = "scrollbar", [0x09] = "window", [0x0A] = "pane",
        [0x0B] = "menu", [0x0C] = "menuitem", [0x0D] = "tooltip", [0x0F] = "document", [0x10] = "pane", [0x12] = "dialog", [0x14] = "group",
        [0x16] = "toolbar", [0x17] = "statusbar", [0x18] = "table", [0x19] = "header", [0x1A] = "header", [0x1C] = "row",
        [0x1D] = "cell", [0x1E] = "hyperlink", [0x21] = "list", [0x22] = "listitem", [0x23] = "tree",
        [0x24] = "treeitem", [0x25] = "tabitem", [0x26] = "propertypage", [0x28] = "image", [0x29] = "text",
        [0x2A] = "edit", [0x2B] = "button", [0x2C] = "checkbox", [0x2D] = "radio", [0x2E] = "combobox",
        [0x2F] = "combobox", [0x30] = "progressbar", [0x33] = "slider", [0x34] = "spinner",
        [0x38] = "buttondropdown", [0x39] = "buttonmenu", [0x3C] = "tab", [0x3E] = "splitbutton",
    };

    public static string Name(int role) => Names.TryGetValue(role, out var n) ? n : $"role{role}";

    // STATE_SYSTEM_* flags (oleacc.h)
    private static readonly (int Bit, string Name)[] States =
    [
        (0x1, "unavailable"), (0x2, "selected"), (0x4, "focused"), (0x8, "pressed"), (0x10, "checked"),
        (0x20, "mixed"), (0x40, "readonly"), (0x100, "default"), (0x200, "expanded"), (0x400, "collapsed"),
        (0x800, "busy"), (0x8000, "invisible"), (0x10000, "offscreen"), (0x100000, "focusable"),
        (0x200000, "selectable"), (0x20000000, "protected"),
    ];

    public static string StateText(int state) =>
        string.Join(",", States.Where(s => (state & s.Bit) != 0).Select(s => s.Name));
}
