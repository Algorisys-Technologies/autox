using Rpa.Core.Selectors;
using static Rpa.Core.Tests.FakeElement;

namespace Rpa.Core.Tests;

public class SelectorTests
{
    // window
    //   group "Customer"
    //     edit "First"   class ThunderRT6TextBox
    //     edit "Last"    class ThunderRT6TextBox
    //     button "Save"
    //   group "Orders"
    //     button "Save"
    private static readonly FakeElement Tree =
        E("window", "Main", "ThunderRT6FormDC",
            E("group", "Customer", null,
                E("edit", "First", "ThunderRT6TextBox"),
                E("edit", "Last", "ThunderRT6TextBox"),
                E("button", "Save")),
            E("group", "Orders", null,
                E("button", "Save")));

    private static SelectorStep Step(SearchScope scope = SearchScope.Children, int? index = null, params (string K, string V)[] m) =>
        new() { Scope = scope, Index = index, Match = m.ToDictionary(x => x.K, x => x.V, StringComparer.OrdinalIgnoreCase) };

    [Theory]
    [InlineData("Save", "save", true)]
    [InlineData("Save", "Saved", false)]
    [InlineData("Cust*", "Customer", true)]
    [InlineData("C?stomer", "Customer", true)]
    [InlineData(@"re:^Inv\d+$", "INV1042", true)]
    [InlineData(@"re:^Inv\d+$", "Inv10x", false)]
    [InlineData("", null, true)]
    public void ValueMatcher_patterns(string pattern, string? value, bool expected) =>
        Assert.Equal(expected, ValueMatcher.IsMatch(pattern, value));

    [Fact]
    public void Resolves_child_path()
    {
        var el = SelectorResolver.Resolve(Tree,
        [
            Step(m: [("role", "group"), ("name", "Orders")]),
            Step(m: [("role", "button"), ("name", "Save")]),
        ]);
        Assert.NotNull(el);
        Assert.Equal("Save", el.Info.Name);
    }

    [Fact]
    public void Index_picks_nth_match()
    {
        var el = SelectorResolver.Resolve(Tree,
        [
            Step(m: [("name", "Customer")]),
            Step(index: 1, m: [("class", "ThunderRT6TextBox")]),
        ]);
        Assert.Equal("Last", el?.Info.Name);
    }

    [Fact]
    public void Descendant_scope_skips_levels_and_prefers_shallow()
    {
        var el = SelectorResolver.Resolve(Tree, [Step(SearchScope.Descendants, m: [("role", "edit")])]);
        Assert.Equal("First", el?.Info.Name);
    }

    [Fact]
    public void Missing_element_returns_null()
    {
        Assert.Null(SelectorResolver.Resolve(Tree, [Step(m: [("name", "Nope")])]));
    }

    [Fact]
    public void Selector_json_round_trips()
    {
        var s = new Selector
        {
            Window = new WindowMatch { Process = "legacy.exe", Class = "ThunderRT6FormDC" },
            Paths =
            [
                new SelectorPath { Driver = "uia", Steps = [Step(m: [("id", "txtFirst")])] },
                new SelectorPath { Driver = "gdihook", Steps = [Step(SearchScope.Descendants, m: [("text", "First name:")])] },
            ],
        };
        var back = Selector.FromJson(s.ToJson());
        Assert.Equal(2, back.Paths.Count);
        Assert.Equal("gdihook", back.Paths[1].Driver);
        Assert.Equal(SearchScope.Descendants, back.Paths[1].Steps[0].Scope);
        Assert.Equal("First name:", back.Paths[1].Steps[0].Match["TEXT"]);   // keys are case-insensitive
    }
}
