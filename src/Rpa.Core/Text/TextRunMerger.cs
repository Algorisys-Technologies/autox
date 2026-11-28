using Rpa.Core.Drivers;

namespace Rpa.Core.Text;

/// <summary>A piece of text drawn at a known place: one ExtTextOut call, one OCR word, etc.</summary>
public sealed record TextRun(nint Window, Rect Bounds, string Text);

/// <summary>
/// Joins fragments into lines. Legacy apps often paint a label word by word or even character by character.
/// Selectors should match "Total: 505.75", not five separate fragments.
/// Two runs merge when they are in the same window, on the same line (vertical overlap), and close
/// horizontally (gap below <see cref="MaxGapFactor"/> x line height). Grid cells stay separate because
/// cell padding makes their gap much larger than a space.
/// </summary>
public static class TextRunMerger
{
    /// <summary>Largest horizontal gap, as a fraction of line height, that still counts as the same phrase.</summary>
    public const double MaxGapFactor = 0.6;

    /// <summary>Gaps wider than this fraction of line height become a space when joined.</summary>
    public const double SpaceGapFactor = 0.15;

    /// <summary>Required vertical overlap, as a fraction of the smaller height.</summary>
    public const double MinVerticalOverlap = 0.6;

    public static IReadOnlyList<TextRun> MergeLines(IEnumerable<TextRun> runs)
    {
        var result = new List<TextRun>();
        foreach (var group in runs.Where(r => r.Text.Length > 0).GroupBy(r => r.Window))
        {
            // Reading order: top to bottom, then left to right.
            var pending = group.OrderBy(r => r.Bounds.Y).ThenBy(r => r.Bounds.X).ToList();
            var lines = new List<List<TextRun>>();
            foreach (var run in pending)
            {
                var line = lines.FirstOrDefault(l => SameLine(l[^1], run));
                if (line is null) lines.Add([run]);
                else line.Add(run);
            }

            foreach (var line in lines)
            {
                var sorted = line.OrderBy(r => r.Bounds.X).ToList();
                var current = sorted[0];
                foreach (var next in sorted.Skip(1))
                {
                    var gap = next.Bounds.X - (current.Bounds.X + current.Bounds.Width);
                    var h = Math.Max(1, Math.Min(current.Bounds.Height, next.Bounds.Height));
                    if (gap <= h * MaxGapFactor && gap >= -h * 0.5)
                    {
                        current = Join(current, next, gap > h * SpaceGapFactor);
                    }
                    else
                    {
                        result.Add(current);
                        current = next;
                    }
                }
                result.Add(current);
            }
        }
        return result;
    }

    private static bool SameLine(TextRun a, TextRun b)
    {
        var top = Math.Max(a.Bounds.Y, b.Bounds.Y);
        var bottom = Math.Min(a.Bounds.Y + a.Bounds.Height, b.Bounds.Y + b.Bounds.Height);
        var overlap = bottom - top;
        return overlap >= MinVerticalOverlap * Math.Min(a.Bounds.Height, b.Bounds.Height);
    }

    private static TextRun Join(TextRun a, TextRun b, bool space)
    {
        var x = Math.Min(a.Bounds.X, b.Bounds.X);
        var y = Math.Min(a.Bounds.Y, b.Bounds.Y);
        var right = Math.Max(a.Bounds.X + a.Bounds.Width, b.Bounds.X + b.Bounds.Width);
        var bottom = Math.Max(a.Bounds.Y + a.Bounds.Height, b.Bounds.Y + b.Bounds.Height);
        var text = space && !a.Text.EndsWith(' ') && !b.Text.StartsWith(' ') ? a.Text + " " + b.Text : a.Text + b.Text;
        return new TextRun(a.Window, new Rect(x, y, right - x, bottom - y), text);
    }
}
