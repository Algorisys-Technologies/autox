using Rpa.Core.Flows;

namespace Rpa.Core.Tests;

public class FlowTests
{
    [Fact]
    public void Sample_flow_parses()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "samples", "fill-customer.flow.json");
        var flow = Flow.FromJson(File.ReadAllText(path));

        Assert.Equal("fill-customer", flow.Name);
        Assert.IsType<LaunchStep>(flow.Steps[0]);
        var type = Assert.IsType<TypeTextStep>(flow.Steps[2]);
        Assert.Equal("${firstName}", type.Text);
        Assert.Equal(TimeSpan.FromSeconds(10), flow.Steps[1].Timeout);
    }

    [Fact]
    public void All_samples_parse_and_reference_known_drivers()
    {
        var known = new HashSet<string> { "uia", "uia2", "msaa", "win32", "gdihook", "vision", "java" };
        var files = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "samples"), "*.flow.json");
        Assert.True(files.Length >= 3);
        foreach (var f in files)
        {
            var json = File.ReadAllText(f);
            Assert.NotEmpty(Flow.FromJson(json).Steps);
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(json, "\"driver\":\\s*\"(\\w+)\""))
                Assert.Contains(m.Groups[1].Value, known);
        }
    }

    [Fact]
    public void Polymorphic_steps_round_trip()
    {
        var flow = new Flow
        {
            Name = "t",
            Steps = [new IfStep { Condition = "${x} > 1", Then = [new WaitStep { Timeout = TimeSpan.FromSeconds(1) }] }],
        };
        var back = Flow.FromJson(flow.ToJson());
        var ifStep = Assert.IsType<IfStep>(back.Steps[0]);
        Assert.IsType<WaitStep>(ifStep.Then[0]);
    }
}
