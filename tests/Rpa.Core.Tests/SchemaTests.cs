using System.Text.Json;
using Rpa.Core.Flows;

namespace Rpa.Core.Tests;

public class SchemaTests
{
    private static string RepoFile(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Rpa.slnx"))) dir = Path.GetDirectoryName(dir);
        return Path.Combine([dir ?? throw new DirectoryNotFoundException("repo root"), .. parts]);
    }

    [Fact]
    public void Schema_covers_every_step_type()
    {
        var text = Flow.JsonSchema().ToJsonString();
        foreach (var t in new[] { "launch", "click", "typeText", "getText", "wait", "if", "loop", "set", "log", "assert", "close" })
            Assert.Contains($"\"{t}\"", text);
    }

    /// <summary>schema/flow.schema.json is checked in for editors. Regenerate with: UPDATE_SCHEMA=1 dotnet test</summary>
    [Fact]
    public void Checked_in_schema_is_up_to_date()
    {
        var path = RepoFile("schema", "flow.schema.json");
        var current = Flow.JsonSchema().ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        if (Environment.GetEnvironmentVariable("UPDATE_SCHEMA") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, current);
        }
        Assert.True(File.Exists(path), "Missing schema/flow.schema.json. Run: UPDATE_SCHEMA=1 dotnet test --project tests/Rpa.Core.Tests");
        Assert.Equal(current, File.ReadAllText(path));
    }

    [Fact]
    public void Flow_files_may_reference_the_schema()
    {
        var flow = Flow.FromJson("""{ "$schema": "../schema/flow.schema.json", "name": "t", "steps": [ { "type": "log", "message": "hi" } ] }""");
        Assert.Single(flow.Steps);
    }
}
