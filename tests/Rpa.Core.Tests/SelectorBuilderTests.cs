using Rpa.Core.Drivers;
using Rpa.Core.Selectors;

namespace Rpa.Core.Tests;

public class SelectorBuilderTests
{
    private static FakeElement B(string role, string? name, Rect bounds, string? id = null, string? cls = null,
        Dictionary<string, string>? extra = null, params FakeElement[] kids) =>
        new(new ElementInfo { Role = role, Name = name, AutomationId = id, ClassName = cls, Bounds = bounds, Extra = extra ?? [] }, kids);

    // window 0,0 500x300
    //   pane  0,0 500x300 (full-size client container)
    //     group "Customer" 10,10 300x100
    //       edit (no name) class Edit ctrlId 101   20,20 100x20
    //       edit (no name) class Edit ctrlId 102   20,50 100x20
    //       button "Save"                          20,80 60x20
    //     group "Orders" 10,150 300x100
    //       button "Save"                          20,220 60x20
    //       button "Delete" #btnDel                90,220 60x20
    private static readonly FakeElement Edit1 = B("edit", null, new(20, 20, 100, 20), cls: "Edit", extra: new() { ["ctrlId"] = "101" });
    private static readonly FakeElement Edit2 = B("edit", null, new(20, 50, 100, 20), cls: "Edit", extra: new() { ["ctrlId"] = "102" });
    private static readonly FakeElement Save1 = B("button", "Save", new(20, 80, 60, 20));
    private static readonly FakeElement Save2 = B("button", "Save", new(20, 220, 60, 20));
    private static readonly FakeElement Del = B("button", "Delete", new(90, 220, 60, 20), id: "btnDel");

    private static readonly FakeElement Root =
        B("window", "Main", new(0, 0, 500, 300), kids:
            B("pane", null, new(0, 0, 500, 300), kids:
            [
                B("group", "Customer", new(10, 10, 300, 100), kids: [Edit1, Edit2, Save1]),
                B("group", "Orders", new(10, 150, 300, 100), kids: [Save2, Del]),
            ]));

    [Fact]
    public void PathAt_picks_smallest_containing_element()
    {
        var chain = SelectorBuilder.PathAt(Root, 30, 55);
        Assert.Equal(["pane", "group", "edit"], chain.Select(c => c.Info.Role));
        Assert.Same(Edit2, chain[^1]);
    }

    [Fact]
    public void PathAt_outside_all_children_is_empty()
    {
        Assert.Empty(SelectorBuilder.PathAt(Root, 490, 290 + 50));
    }

    [Fact]
    public void Unique_automation_id_gives_one_descendant_step()
    {
        var path = SelectorBuilder.Build("uia", Root, SelectorBuilder.PathAt(Root, 100, 225));
        var step = Assert.Single(path.Steps);
        Assert.Equal(SearchScope.Descendants, step.Scope);
        Assert.Equal("btnDel", step.Match["id"]);
        Assert.True(SelectorBuilder.Verify(Root, path, Del));
    }

    [Fact]
    public void Class_and_control_id_identify_unnamed_edits()
    {
        var path = SelectorBuilder.Build("win32", Root, SelectorBuilder.PathAt(Root, 30, 55));
        var step = Assert.Single(path.Steps);
        Assert.Equal("Edit", step.Match["class"]);
        Assert.Equal("102", step.Match["ctrlId"]);
        Assert.True(SelectorBuilder.Verify(Root, path, Edit2));
    }

    [Fact]
    public void Duplicate_names_fall_back_to_a_chain_through_distinct_parents()
    {
        var path = SelectorBuilder.Build("uia", Root, SelectorBuilder.PathAt(Root, 30, 225));
        Assert.Equal(3, path.Steps.Count);
        Assert.Equal("Orders", path.Steps[1].Match["name"]);
        Assert.Equal("Save", path.Steps[2].Match["name"]);
        Assert.True(SelectorBuilder.Verify(Root, path, Save2));
        Assert.False(SelectorBuilder.Verify(Root, path, Save1));
    }

    [Fact]
    public void Identical_siblings_use_an_index()
    {
        var a = B("text", "x", new(0, 0, 10, 10));
        var b = B("text", "x", new(20, 0, 10, 10));
        var root = B("window", "w", new(0, 0, 100, 100), kids: [a, b]);
        var path = SelectorBuilder.Build("gdihook", root, SelectorBuilder.PathAt(root, 25, 5));
        Assert.Equal(1, Assert.Single(path.Steps).Index);
        Assert.True(SelectorBuilder.Verify(root, path, b));
    }

    [Fact]
    public void Pattern_characters_in_values_are_escaped()
    {
        var star = B("text", "Total*", new(0, 0, 10, 10));
        var other = B("text", "Total: 5", new(20, 0, 10, 10));
        var root = B("window", "w", new(0, 0, 100, 100), kids: [star, other]);
        var path = SelectorBuilder.Build("gdihook", root, SelectorBuilder.PathAt(root, 5, 5));
        Assert.StartsWith("re:", path.Steps[0].Match["name"]);
        Assert.True(SelectorBuilder.Verify(root, path, star));
    }
}
