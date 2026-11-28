namespace Rpa.Vb6;

/// <summary>How a control can be automated.</summary>
public enum Reach
{
    /// <summary>Has its own window: win32/msaa/uia drivers work.</summary>
    Window,
    /// <summary>No window of its own: only gdihook (painted text) or vision can see it.</summary>
    Windowless,
    /// <summary>Has a window, but its content is painted: the window is found by win32/msaa, the content needs gdihook or vision.</summary>
    Painted,
    /// <summary>Not visible at run time (Timer, ImageList, CommonDialog, data controls without UI).</summary>
    Invisible,
    /// <summary>Menu items: reachable through msaa/uia menus.</summary>
    Menu,
    /// <summary>Unknown: check with rpa inspect.</summary>
    Unknown,
}

public sealed record ControlKind(string TypeName, Reach Reach, string? WindowClass, string Hint);

/// <summary>
/// What is known about VB intrinsic controls and common ActiveX controls.
/// Type codes are the byte stored in the compiled form data; each was confirmed against .frm sources.
/// </summary>
public static class ControlCatalog
{
    private static readonly Dictionary<int, ControlKind> Intrinsic = new()
    {
        [0x00] = new("VB.PictureBox", Reach.Painted, "ThunderRT6PictureBoxDC", "window found by win32; what it draws needs gdihook or vision"),
        [0x01] = new("VB.Label", Reach.Windowless, null, "windowless: gdihook (painted text) or vision"),
        [0x02] = new("VB.TextBox", Reach.Window, "ThunderRT6TextBox", "win32/msaa: read and set text"),
        [0x03] = new("VB.Frame", Reach.Window, "ThunderRT6Frame", "container; win32 finds it, the caption is painted"),
        [0x04] = new("VB.CommandButton", Reach.Window, "ThunderRT6CommandButton", "win32/msaa: click"),
        [0x05] = new("VB.CheckBox", Reach.Window, "ThunderRT6CheckBox", "win32/msaa: click, read state"),
        [0x06] = new("VB.OptionButton", Reach.Window, "ThunderRT6OptionButton", "win32/msaa: click, read state"),
        [0x07] = new("VB.ComboBox", Reach.Window, "ThunderRT6ComboBox", "win32/msaa: read and pick items"),
        [0x08] = new("VB.ListBox", Reach.Window, "ThunderRT6ListBox", "win32/msaa: read and pick items"),
        [0x09] = new("VB.HScrollBar", Reach.Window, "ThunderRT6HScrollBar", "win32/msaa"),
        [0x0A] = new("VB.VScrollBar", Reach.Window, "ThunderRT6VScrollBar", "win32/msaa"),
        [0x0B] = new("VB.Timer", Reach.Invisible, null, "not on screen"),
        [0x0D] = new("VB.Form", Reach.Window, "ThunderRT6FormDC", "top-level window: match by title or class"),
        [0x10] = new("VB.DriveListBox", Reach.Window, "ThunderRT6DriveListBox", "win32/msaa"),
        [0x11] = new("VB.DirListBox", Reach.Window, "ThunderRT6DirListBox", "win32/msaa"),
        [0x12] = new("VB.FileListBox", Reach.Window, "ThunderRT6FileListBox", "win32/msaa"),
        [0x13] = new("VB.Menu", Reach.Menu, null, "menu item: msaa/uia, or keyboard (Alt+letter)"),
        [0x16] = new("VB.Shape", Reach.Windowless, null, "windowless drawing: vision or image match"),
        [0x17] = new("VB.Line", Reach.Windowless, null, "windowless drawing: usually decoration"),
        [0x18] = new("VB.Image", Reach.Windowless, null, "windowless picture: click by image match (findImage) or position"),
        [0x28] = new("VB.UserControl", Reach.Painted, null, "custom control: usually draws itself, so gdihook or vision"),
    };

    /// <summary>ActiveX library prefix (from the ProgID) to the file that must be installed.</summary>
    private static readonly Dictionary<string, string> Libraries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MSComctlLib"] = "MSCOMCTL.OCX",
        ["ComctlLib"] = "COMCTL32.OCX",
        ["MSComCtl2"] = "MSCOMCT2.OCX",
        ["ComCtl2"] = "COMCT232.OCX",
        ["MSComDlg"] = "COMDLG32.OCX",
        ["MSDataGridLib"] = "MSDATGRD.OCX",
        ["MSDataListLib"] = "MSDATLST.OCX",
        ["MSAdodcLib"] = "MSADODC.OCX",
        ["MSFlexGridLib"] = "MSFLXGRD.OCX",
        ["MSHierarchicalFlexGridLib"] = "MSHFLXGD.OCX",
        ["RichTextLib"] = "RICHTX32.OCX",
        ["TabDlg"] = "TABCTL32.OCX",
        ["MSWinsockLib"] = "MSWINSCK.OCX",
        ["MSCommLib"] = "MSCOMM32.OCX",
        ["MSMask"] = "MSMASK32.OCX",
        ["MCI"] = "MCI32.OCX",
        ["Crystal"] = "CRYSTL32.OCX",
        ["SHDocVwCtl"] = "SHDOCVW.DLL (Internet Explorer WebBrowser)",
        ["Threed"] = "THREED32.OCX",
        ["MSChart20Lib"] = "MSCHRT20.OCX",
        ["MSDBGrid"] = "DBGRID32.OCX",
        ["MSDBCtls"] = "DBLIST32.OCX",
        ["DirectAnimationCtl"] = "DANIM.DLL (DirectAnimation)",
    };

    /// <summary>What is known about specific ActiveX classes. Anything else gets a generic hint.</summary>
    private static readonly Dictionary<string, (Reach Reach, string Hint)> Classes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MSComctlLib.ListView"] = (Reach.Window, "standard list view (SysListView32): uia/msaa read rows"),
        ["MSComctlLib.TreeView"] = (Reach.Window, "standard tree view (SysTreeView32): uia/msaa"),
        ["MSComctlLib.StatusBar"] = (Reach.Window, "status bar: uia/msaa read panels"),
        ["MSComctlLib.Toolbar"] = (Reach.Window, "toolbar: uia/msaa buttons"),
        ["MSComctlLib.TabStrip"] = (Reach.Window, "tab control: uia/msaa"),
        ["MSComctlLib.ProgressBar"] = (Reach.Window, "progress bar: uia/msaa"),
        ["MSComctlLib.Slider"] = (Reach.Window, "trackbar: uia/msaa"),
        ["MSComctlLib.ImageList"] = (Reach.Invisible, "not on screen"),
        ["ComctlLib.ImageList"] = (Reach.Invisible, "not on screen"),
        ["MSComDlg.CommonDialog"] = (Reach.Invisible, "not on screen; opens standard Windows dialogs, which uia handles"),
        ["MSComCtl2.DTPicker"] = (Reach.Window, "date picker: uia/msaa, or type the date"),
        ["MSComCtl2.MonthView"] = (Reach.Painted, "calendar: click by position or type dates"),
        ["MSDataGridLib.DataGrid"] = (Reach.Painted, "grid: cells are painted; msaa reaches little. Use gdihook or vision. Test early"),
        ["MSFlexGridLib.MSFlexGrid"] = (Reach.Painted, "grid: cells are painted; use gdihook or vision. Test early"),
        ["MSHierarchicalFlexGridLib.MSHFlexGrid"] = (Reach.Painted, "grid: cells are painted; use gdihook or vision. Test early"),
        ["MSAdodcLib.Adodc"] = (Reach.Painted, "data control: navigation bar, often hidden"),
        ["RichTextLib.RichTextBox"] = (Reach.Window, "rich edit: win32/uia read and set text"),
        ["TabDlg.SSTab"] = (Reach.Painted, "tab strip is painted: click tabs by position or text (gdihook)"),
        ["Crystal.CrystalReport"] = (Reach.Invisible, "not on screen; opens a report viewer window"),
        ["MSMask.MaskEdBox"] = (Reach.Window, "masked edit: win32/msaa; type text"),
        ["SHDocVwCtl.WebBrowser"] = (Reach.Window, "embedded Internet Explorer: uia/msaa reach the page"),
        ["MSWinsockLib.Winsock"] = (Reach.Invisible, "not on screen"),
        ["MSCommLib.MSComm"] = (Reach.Invisible, "not on screen"),
    };

    public static ControlKind ForTypeCode(int code) =>
        Intrinsic.TryGetValue(code, out var k) ? k : new($"VB type 0x{code:X2}", Reach.Unknown, null, "unknown intrinsic type: check with rpa inspect");

    /// <summary>An ActiveX or UserControl class by ProgID (Library.Class). <paramref name="projectName"/> marks the app's own UserControls.</summary>
    public static ControlKind ForProgId(string progId, string? projectName)
    {
        if (Classes.TryGetValue(progId, out var c)) return new(progId, c.Reach, null, c.Hint);
        var lib = LibraryOf(progId);
        if (projectName is not null && string.Equals(lib, projectName, StringComparison.OrdinalIgnoreCase))
            return new(progId, Reach.Painted, null, "the app's own UserControl: usually draws itself, so gdihook or vision");
        return new(progId, Reach.Unknown, null, "ActiveX control: check with rpa inspect; if it shows no children, use gdihook or vision");
    }

    public static string LibraryOf(string progId) => progId.Split('.')[0];

    /// <summary>The file that provides an ActiveX library, when known.</summary>
    public static string? FileOf(string library) => Libraries.GetValueOrDefault(library);

    /// <summary>Caption property id per intrinsic type: the first property in the form data when the caption is set.</summary>
    internal static int? CaptionProperty(int code) => code switch
    {
        0x0D or 0x01 or 0x03 or 0x04 or 0x05 or 0x06 => 1,
        0x13 => 3,
        _ => null,
    };
}
