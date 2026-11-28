using Rpa.Vb6;

// rpa-vbinfo app.exe [--json] [--summary]
var files = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
if (files.Count == 0 || args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("""
        Usage: rpa-vbinfo <app.exe|.dll|.ocx> [...] [--json] [--summary]

        Lists the forms, controls, ActiveX components and API declares of a compiled VB5/VB6 program,
        and says which controls need which driver. The file is only read, never run.
          --json      machine-readable output
          --summary   skip the per-form control lists
        """);
    return files.Count == 0 && !args.Contains("--help") && !args.Contains("-h") ? 2 : 0;
}

var rc = 0;
foreach (var f in files)
{
    try
    {
        var p = Vb6Binary.Read(f);
        Console.WriteLine(args.Contains("--json") ? Vb6Report.Json(p) : Vb6Report.Text(p, Path.GetFileName(f), details: !args.Contains("--summary")));
    }
    catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"{f}: {e.Message}");
        rc = 1;
    }
}
return rc;
