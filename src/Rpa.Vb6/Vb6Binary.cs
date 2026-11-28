using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Rpa.Vb6;

public enum Vb6ObjectKind { Module, Class, Form, UserControl }

public sealed record Vb6Object(string Name, Vb6ObjectKind Kind, uint Flags);

public sealed record Vb6Control(int Id, string Name, int? Index, int TypeCode, string TypeName, string? ProgId, string? Caption, Reach Reach, string? WindowClass, string Hint)
{
    public string DisplayName => Index is { } i ? $"{Name}({i})" : Name;
}

public sealed record Vb6Form(string Name, int TypeCode, string TypeName, string? Caption, IReadOnlyList<Vb6Control> Controls);

public sealed record Vb6Declare(string Library, string Function);

public sealed record Vb6Project(
    string ProjectName,
    string? Description,
    string? ExeName,
    string Runtime,
    bool PCode,
    int Lcid,
    IReadOnlyList<Vb6Object> Objects,
    IReadOnlyList<Vb6Form> Forms,
    IReadOnlyList<Vb6Declare> Declares,
    IReadOnlyList<string> ImportedDlls,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Reads the structures a VB5/VB6 compiler leaves in an executable: the VB header, project info, object table,
/// GUI table (form layouts with every control) and the external table (Declare statements). Nothing is executed.
/// Layouts follow the public VB6 internals notes and were checked against .frm sources of real apps.
/// </summary>
public static partial class Vb6Binary
{
    public static Vb6Project Read(string path) => Read(File.ReadAllBytes(path));

    public static Vb6Project Read(byte[] bytes)
    {
        var pe = new PeImage(bytes);
        var header = FindHeader(pe) ?? throw new InvalidDataException(
            "No VB5/VB6 header found. This is not a Visual Basic 5/6 executable (or it is packed).");
        var warnings = new List<string>();

        var lcid = (int)pe.U32(header, 0x24);
        var enc = AnsiEncoding(lcid);
        string? HeaderString(int at)
        {
            var off = pe.U32(header, at);
            return off == 0 ? null : pe.CString(header + off, enc, 260);
        }

        var runtime = pe.ImportedDlls.FirstOrDefault(d => d.StartsWith("msvbvm", StringComparison.OrdinalIgnoreCase)) ?? "msvbvm60.dll";
        var projectInfo = pe.U32(header, 0x30);
        var formCount = pe.U16(header, 0x44);
        var guiTable = pe.U32(header, 0x4C);

        var pcode = pe.U32(projectInfo, 0x20) == 0;   // lpNativeCode is 0 for p-code projects
        var objectTable = pe.U32(projectInfo, 0x04);
        var projectName = pe.CString(pe.U32(objectTable, 0x40), enc, 260) ?? HeaderString(0x64) ?? "(unnamed)";

        var objects = ReadObjects(pe, objectTable, enc, warnings);
        var forms = ReadForms(pe, guiTable, formCount, enc, projectName, warnings);
        var declares = ReadDeclares(pe, projectInfo, enc, warnings);

        return new Vb6Project(projectName, HeaderString(0x58), HeaderString(0x5C), runtime, pcode, lcid,
            objects, forms, declares, pe.ImportedDlls, warnings);
    }

    /// <summary>The entry point of a VB exe is "push VBHeader; call ThunRTMain". Fall back to scanning for the magic.</summary>
    private static uint? FindHeader(PeImage pe)
    {
        // The magic alone is not enough (any file can contain "VB5!"): the project info and object table must be valid too.
        static bool IsHeader(PeImage pe, uint va)
        {
            if (!pe.IsMapped(va, 0x68) || !pe.Bytes(va, 4).SequenceEqual("VB5!"u8)) return false;
            var projectInfo = pe.U32(va, 0x30);
            if (!pe.IsMapped(projectInfo, 0x23C)) return false;
            var objectTable = pe.U32(projectInfo, 0x04);
            if (!pe.IsMapped(objectTable, 0x54)) return false;
            var gui = pe.U32(va, 0x4C);
            return pe.U16(va, 0x44) == 0 || pe.IsMapped(gui, 0x50);
        }
        try
        {
            if (pe.IsMapped(pe.EntryPointVa, 5) && pe.U8(pe.EntryPointVa) == 0x68 && pe.U32(pe.EntryPointVa, 1) is var va && IsHeader(pe, va)) return va;
        }
        catch (InvalidDataException) { }
        var file = pe.File;
        for (var at = file.IndexOf("VB5!"u8); at >= 0;)
        {
            var va = pe.VaOf(at);
            if (va != 0 && IsHeader(pe, va)) return va;
            var next = file[(at + 1)..].IndexOf("VB5!"u8);
            at = next < 0 ? -1 : at + 1 + next;
        }
        return null;
    }

    private static Encoding AnsiEncoding(int lcid)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            var cp = lcid is 0 or 0x409 ? 1252 : CultureInfo.GetCultureInfo(lcid).TextInfo.ANSICodePage;
            return Encoding.GetEncoding(cp);
        }
        catch (Exception e) when (e is CultureNotFoundException or ArgumentException or NotSupportedException)
        {
            return Encoding.GetEncoding(1252);
        }
    }

    private static List<Vb6Object> ReadObjects(PeImage pe, uint objectTable, Encoding enc, List<string> warnings)
    {
        var list = new List<Vb6Object>();
        try
        {
            var count = pe.U16(objectTable, 0x2A);
            var array = pe.U32(objectTable, 0x30);
            for (var i = 0; i < count; i++)
            {
                var d = (uint)(array + i * 0x30);
                var name = pe.CString(pe.U32(d, 0x18), enc, 260) ?? $"(object {i})";
                var flags = pe.U32(d, 0x28);
                list.Add(new(name, KindOf(flags), flags));
            }
        }
        catch (InvalidDataException e) { warnings.Add($"Object table: {e.Message}"); }
        return list;
    }

    /// <summary>Object type flags: no 0x02 = module; 0x80 = form; 0x40000 = UserControl; else class.</summary>
    public static Vb6ObjectKind KindOf(uint flags) =>
        (flags & 0x02) == 0 ? Vb6ObjectKind.Module
        : (flags & 0x80) != 0 ? Vb6ObjectKind.Form
        : (flags & 0x40000) != 0 ? Vb6ObjectKind.UserControl
        : Vb6ObjectKind.Class;

    private static List<Vb6Declare> ReadDeclares(PeImage pe, uint projectInfo, Encoding enc, List<string> warnings)
    {
        var list = new List<Vb6Declare>();
        try
        {
            var table = pe.U32(projectInfo, 0x234);
            var count = pe.U32(projectInfo, 0x238);
            if (table == 0 || count > 100_000) return list;
            for (var i = 0u; i < count; i++)
            {
                var type = pe.U32(table + i * 8);
                if (type != 7) continue;   // 7 = Declare; 6 = type library reference
                var data = pe.U32(table + i * 8, 4);
                var lib = pe.CString(pe.U32(data, 0), enc, 260);
                var fn = pe.CString(pe.U32(data, 4), enc, 260);
                if (lib is { Length: > 0 } && fn is { Length: > 0 }) list.Add(new(lib, fn));
            }
        }
        catch (InvalidDataException e) { warnings.Add($"Declare table: {e.Message}"); }
        return list;
    }

    private static List<Vb6Form> ReadForms(PeImage pe, uint guiTable, int count, Encoding enc, string projectName, List<string> warnings)
    {
        var forms = new List<Vb6Form>();
        for (var i = 0; i < count; i++)
        {
            try
            {
                var entry = (uint)(guiTable + i * 0x50);
                var size = pe.U32(entry, 0x40);
                var data = pe.U32(entry, 0x48);
                if (size is 0 or > 16 * 1024 * 1024) { warnings.Add($"Form {i}: implausible size {size}."); continue; }
                var bytes = pe.Bytes(data, (int)size);
                if (bytes.Length < size) warnings.Add($"Form {i}: data is cut off at the end of the file.");
                forms.Add(ParseForm(bytes, enc, projectName));
            }
            catch (InvalidDataException e) { warnings.Add($"Form {i}: {e.Message}"); }
        }
        return forms;
    }

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]*$")]
    private static partial Regex Identifier();

    /// <summary>
    /// Form data: the form's name (u16 length at 0x62), NUL, its type byte, its properties, then each control.
    /// A control starts after 0xFF (end of the previous property list) and up to four structure bytes (1..5) with:
    /// u16 size, u16 flags (0x8000 = member of a control array), u8 id, [u16 array index], u16 name length,
    /// name, NUL, type byte (0xFF = ActiveX/UserControl, followed by its ProgID), then properties.
    /// </summary>
    internal static Vb6Form ParseForm(ReadOnlySpan<byte> d, Encoding enc, string projectName)
    {
        if (d.Length < 0x66) throw new InvalidDataException("Form data is too short.");
        var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(d[0x62..]);
        if (0x64 + nameLen + 2 > d.Length) throw new InvalidDataException("Form name runs past the form data.");
        var formName = enc.GetString(d.Slice(0x64, nameLen));
        var formType = d[0x64 + nameLen + 1];
        var formKind = ControlCatalog.ForTypeCode(formType);
        var formCaption = Caption(d, 0x64 + nameLen + 2, formType, enc);

        var controls = new List<Vb6Control>();
        var k = 0x64 + nameLen + 2;
        while (k < d.Length - 8)
        {
            if (d[k] == 0xFF && TryControlAfterMarker(d, k, enc, projectName, out var control, out var next))
            {
                controls.Add(control);
                k = next;
            }
            else k++;
        }
        return new Vb6Form(formName, formType, formKind.TypeName, formCaption, controls);
    }

    private static bool TryControlAfterMarker(ReadOnlySpan<byte> d, int k, Encoding enc, string projectName, out Vb6Control control, out int next)
    {
        control = null!;
        next = 0;
        var j = k + 1;
        while (j < d.Length && d[j] == 0xFF) j++;
        for (var m = j; m < d.Length && m < j + 4 && d[m] is >= 1 and <= 5;)
        {
            m++;
            if (TryHeader(d, m, enc, projectName, out control, out next)) return true;
        }
        return false;
    }

    private static bool TryHeader(ReadOnlySpan<byte> d, int p, Encoding enc, string projectName, out Vb6Control control, out int next)
    {
        control = null!;
        next = 0;
        if (p + 9 >= d.Length) return false;
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(d[(p + 2)..]);
        if (flags is not (0 or 0x8000)) return false;
        var q = p + 4;
        int id = d[q++];
        int? index = null;
        if (flags == 0x8000) { index = BinaryPrimitives.ReadUInt16LittleEndian(d[q..]); q += 2; }
        if (q + 2 > d.Length) return false;
        var len = BinaryPrimitives.ReadUInt16LittleEndian(d[q..]);
        q += 2;
        if (len is 0 or > 63 || q + len + 2 > d.Length || d[q + len] != 0) return false;
        var name = Encoding.ASCII.GetString(d.Slice(q, len));
        if (!Identifier().IsMatch(name)) return false;
        var type = d[q + len + 1];
        var after = q + len + 2;

        ControlKind kind;
        string? progId = null;
        if (type == 0xFF)
        {
            if (after + 2 > d.Length) return false;
            var plen = BinaryPrimitives.ReadUInt16LittleEndian(d[after..]);
            if (plen is 0 or > 200 || after + 2 + plen > d.Length) return false;
            progId = Encoding.ASCII.GetString(d.Slice(after + 2, plen)).TrimEnd('\0');
            kind = ControlCatalog.ForProgId(progId, projectName);
            after += 2 + plen;
        }
        else kind = ControlCatalog.ForTypeCode(type);

        var caption = type == 0xFF ? null : Caption(d, after, type, enc);
        control = new Vb6Control(id, name, index, type, kind.TypeName, progId, caption, kind.Reach, kind.WindowClass, kind.Hint);
        next = after;
        return true;
    }

    /// <summary>The caption when it is the first property (u8 property id, u16 length, text).</summary>
    private static string? Caption(ReadOnlySpan<byte> d, int at, int type, Encoding enc)
    {
        if (ControlCatalog.CaptionProperty(type) is not { } pid) return null;
        // Menus may store properties 1 and 2 (u16 values) before the caption, e.g. for control-array members.
        for (var skip = 0; type == 0x13 && skip < 2 && at + 3 <= d.Length && d[at] is 1 or 2 && d[at] < pid; skip++) at += 3;
        if (at + 3 > d.Length || d[at] != pid) return null;
        var len = BinaryPrimitives.ReadUInt16LittleEndian(d[(at + 1)..]);
        if (len > 4096 || at + 3 + len > d.Length) return null;
        var s = enc.GetString(d.Slice(at + 3, len)).TrimEnd('\0');
        return s.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ? null : s;
    }
}
