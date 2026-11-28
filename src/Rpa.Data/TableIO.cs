using System.Globalization;
using System.Text;
using ClosedXML.Excel;

namespace Rpa.Data;

/// <summary>A table: column names in order, and rows keyed by column name (case-insensitive).</summary>
public sealed record Table(List<string> Columns, List<Dictionary<string, object?>> Rows);

/// <summary>Reads and writes tables as .xlsx/.xlsm (ClosedXML) or .csv/.tsv (RFC 4180 quoting).</summary>
public static class TableIO
{
    public static bool IsExcel(string path) => Path.GetExtension(path).ToLowerInvariant() is ".xlsx" or ".xlsm";

    public static Table Read(string path, string? sheet = null, bool hasHeader = true)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"No such file: {path}", path);
        return IsExcel(path) ? ReadExcel(path, sheet, hasHeader) : ReadDelimited(path, Delimiter(path), hasHeader);
    }

    public static void Write(string path, Table table, string? sheet = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (IsExcel(path)) WriteExcel(path, table, sheet);
        else File.WriteAllText(path, ToDelimited(table, Delimiter(path)), new UTF8Encoding(true));
    }

    /// <summary>Appends a row; new columns are added at the end. Creates the file (and header) when missing.</summary>
    public static void Append(string path, Dictionary<string, object?> row, string? sheet = null)
    {
        var table = File.Exists(path) ? Read(path, sheet) : new Table([], []);
        foreach (var k in row.Keys)
            if (!table.Columns.Contains(k, StringComparer.OrdinalIgnoreCase)) table.Columns.Add(k);
        table.Rows.Add(new Dictionary<string, object?>(row, StringComparer.OrdinalIgnoreCase));
        Write(path, table, sheet);
    }

    // ---------------------------------------------------------------- Excel

    private static Table ReadExcel(string path, string? sheet, bool hasHeader)
    {
        using var wb = new XLWorkbook(path);
        var ws = sheet is null ? wb.Worksheets.First()
            : wb.Worksheets.FirstOrDefault(w => string.Equals(w.Name, sheet, StringComparison.OrdinalIgnoreCase))
              ?? throw new KeyNotFoundException($"No sheet '{sheet}' in {path}. Sheets: {string.Join(", ", wb.Worksheets.Select(w => w.Name))}");
        var used = ws.RangeUsed();
        if (used is null) return new Table([], []);
        var first = used.FirstRow().RowNumber();
        var last = used.LastRow().RowNumber();
        var lastCol = used.LastColumn().ColumnNumber();
        var firstCol = used.FirstColumn().ColumnNumber();

        var columns = new List<string>();
        for (var c = firstCol; c <= lastCol; c++)
            columns.Add(hasHeader ? Unique(columns, ws.Cell(first, c).GetFormattedString().Trim(), c) : XLHelper.GetColumnLetterFromNumber(c));

        var rows = new List<Dictionary<string, object?>>();
        for (var r = hasHeader ? first + 1 : first; r <= last; r++)
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var any = false;
            for (var c = firstCol; c <= lastCol; c++)
            {
                var v = CellValue(ws.Cell(r, c));
                any |= v is not null && !(v is string s && s.Length == 0);
                row[columns[c - firstCol]] = v;
            }
            if (any) rows.Add(row);
        }
        return new Table(columns, rows);
    }

    /// <summary>Numbers stay numbers (double), booleans stay booleans, dates become ISO text, the rest text.</summary>
    private static object? CellValue(IXLCell cell)
    {
        var v = cell.Value;
        if (v.IsBlank) return "";
        if (v.IsNumber) return v.GetNumber();
        if (v.IsBoolean) return v.GetBoolean();
        if (v.IsDateTime) return v.GetDateTime().ToString(v.GetDateTime().TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        return cell.GetFormattedString();
    }

    private static void WriteExcel(string path, Table table, string? sheet)
    {
        using var wb = File.Exists(path) ? new XLWorkbook(path) : new XLWorkbook();
        var name = sheet ?? (wb.Worksheets.Count > 0 ? wb.Worksheets.First().Name : "Sheet1");
        if (wb.Worksheets.TryGetWorksheet(name, out var existing)) existing.Clear();
        var ws = existing ?? wb.Worksheets.Add(name);
        for (var c = 0; c < table.Columns.Count; c++)
        {
            ws.Cell(1, c + 1).Value = table.Columns[c];
            ws.Cell(1, c + 1).Style.Font.Bold = true;
        }
        for (var r = 0; r < table.Rows.Count; r++)
        for (var c = 0; c < table.Columns.Count; c++)
        {
            table.Rows[r].TryGetValue(table.Columns[c], out var v);
            var cell = ws.Cell(r + 2, c + 1);
            switch (v)
            {
                case null: break;
                case double d: cell.Value = d; break;
                case bool b: cell.Value = b; break;
                default: cell.Value = Convert.ToString(v, CultureInfo.InvariantCulture); break;
            }
        }
        if (File.Exists(path)) wb.Save(); else wb.SaveAs(path);
    }

    // ---------------------------------------------------------------- CSV / TSV

    private static char Delimiter(string path) => Path.GetExtension(path).Equals(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',';

    private static Table ReadDelimited(string path, char sep, bool hasHeader)
    {
        var records = Parse(File.ReadAllText(path), sep);
        if (records.Count == 0) return new Table([], []);
        var width = records.Max(r => r.Count);
        var columns = new List<string>();
        for (var c = 0; c < width; c++)
            columns.Add(hasHeader ? Unique(columns, c < records[0].Count ? records[0][c].Trim() : "", c + 1) : ColumnLetter(c + 1));
        var rows = records.Skip(hasHeader ? 1 : 0)
            .Where(r => r.Any(f => f.Length > 0))
            .Select(r =>
            {
                var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (var c = 0; c < width; c++) d[columns[c]] = c < r.Count ? r[c] : "";
                return d;
            })
            .ToList();
        return new Table(columns, rows);
    }

    /// <summary>RFC 4180: quoted fields may contain the separator, newlines and doubled quotes.</summary>
    internal static List<List<string>> Parse(string text, char sep)
    {
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        var records = new List<List<string>>();
        var record = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else field.Append(ch);
                continue;
            }
            if (ch == '"' && field.Length == 0) quoted = true;
            else if (ch == sep) { record.Add(field.ToString()); field.Clear(); }
            else if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                record.Add(field.ToString()); field.Clear();
                records.Add(record); record = [];
            }
            else field.Append(ch);
        }
        if (field.Length > 0 || record.Count > 0) { record.Add(field.ToString()); records.Add(record); }
        return records;
    }

    private static string ToDelimited(Table t, char sep)
    {
        var sb = new StringBuilder();
        string Esc(object? v)
        {
            var s = v switch { null => "", double d => d.ToString(CultureInfo.InvariantCulture), bool b => b ? "true" : "false", _ => v.ToString() ?? "" };
            return s.IndexOfAny([sep, '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
        sb.AppendJoin(sep, t.Columns.Select(Esc)).Append("\r\n");
        foreach (var row in t.Rows)
            sb.AppendJoin(sep, t.Columns.Select(c => Esc(row.TryGetValue(c, out var v) ? v : null))).Append("\r\n");
        return sb.ToString();
    }

    private static string Unique(List<string> existing, string name, int position)
    {
        if (name.Length == 0) name = ColumnLetter(position);
        var candidate = name;
        for (var n = 2; existing.Contains(candidate, StringComparer.OrdinalIgnoreCase); n++) candidate = $"{name}_{n}";
        return candidate;
    }

    private static string ColumnLetter(int n)
    {
        var s = "";
        for (; n > 0; n = (n - 1) / 26) s = (char)('A' + (n - 1) % 26) + s;
        return s;
    }
}
