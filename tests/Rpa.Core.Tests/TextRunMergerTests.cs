using Rpa.Core.Drivers;
using Rpa.Core.Text;

namespace Rpa.Core.Tests;

public class TextRunMergerTests
{
    private static TextRun R(int x, int y, int w, string text, nint hwnd = 1, int h = 16) => new(hwnd, new Rect(x, y, w, h), text);

    [Fact]
    public void Character_by_character_painting_becomes_one_word()
    {
        var runs = "Total".Select((c, i) => R(10 + i * 8, 20, 8, c.ToString()));
        var merged = TextRunMerger.MergeLines(runs);
        var only = Assert.Single(merged);
        Assert.Equal("Total", only.Text);
        Assert.Equal(new Rect(10, 20, 40, 16), only.Bounds);
    }

    [Fact]
    public void Word_by_word_painting_gets_spaces()
    {
        var merged = TextRunMerger.MergeLines([R(10, 20, 40, "Total:"), R(54, 20, 50, "505.75")]);
        Assert.Equal("Total: 505.75", Assert.Single(merged).Text);
    }

    [Fact]
    public void Grid_cells_stay_separate()
    {
        // Two cells 100 px apart: text ends at x=70, next cell's text starts at x=120.
        var merged = TextRunMerger.MergeLines([R(20, 130, 50, "INV1001"), R(120, 130, 45, "120.00")]);
        Assert.Equal(["INV1001", "120.00"], merged.Select(m => m.Text));
    }

    [Fact]
    public void Different_lines_and_windows_stay_separate()
    {
        var merged = TextRunMerger.MergeLines(
        [
            R(10, 20, 40, "First"),
            R(10, 52, 40, "Last"),          // next line
            R(52, 20, 40, "Other", hwnd: 2), // touching, but another window
        ]);
        Assert.Equal(3, merged.Count);
    }

    [Fact]
    public void Slight_baseline_jitter_still_merges()
    {
        var merged = TextRunMerger.MergeLines([R(10, 20, 30, "Sta"), R(40, 22, 30, "tus")]);
        Assert.Equal("Status", Assert.Single(merged).Text);
    }

    [Fact]
    public void Output_is_in_reading_order()
    {
        var merged = TextRunMerger.MergeLines([R(10, 60, 30, "c"), R(200, 10, 30, "b"), R(10, 10, 30, "a")]);
        Assert.Equal(["a", "b", "c"], merged.Select(m => m.Text));
    }
}
