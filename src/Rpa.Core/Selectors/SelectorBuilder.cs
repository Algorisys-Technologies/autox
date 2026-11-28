using Rpa.Core.Drivers;

namespace Rpa.Core.Selectors;

/// <summary>Finds the element at a screen point and builds a selector path that resolves back to it.</summary>
public static class SelectorBuilder
{
    /// <summary>
    /// Property sets tried for each step, most stable first. Automation ids and names survive layout
    /// changes; class + control id is stable for Win32/VB6 dialogs; text is the only handle on painted text.
    /// </summary>
    private static readonly string[][] Candidates =
    [
        [SelectorProps.AutomationId],
        [SelectorProps.Role, SelectorProps.Name],
        [SelectorProps.ClassName, "ctrlId"],
        [SelectorProps.Role, SelectorProps.Text],
        [SelectorProps.Name],
        [SelectorProps.Role, SelectorProps.ClassName],
        [SelectorProps.ClassName],
        [SelectorProps.Role],
    ];

    /// <summary>
    /// Chain of elements from the root's child down to the deepest element whose bounds contain (x, y).
    /// At each level the smallest containing child wins, so overlapping containers resolve to the control.
    /// Empty when no child contains the point.
    /// </summary>
    public static IReadOnlyList<IUiElement> PathAt(IUiElement root, int x, int y, int maxDepth = SelectorResolver.MaxDescendantDepth)
    {
        var chain = new List<IUiElement>();
        var current = root;
        for (var depth = 0; depth < maxDepth; depth++)
        {
            IUiElement? best = null;
            long bestArea = long.MaxValue;
            foreach (var child in SafeChildren(current))
            {
                var b = child.Info.Bounds;
                if (b.IsEmpty || !b.Contains(x, y)) continue;
                var area = (long)b.Width * b.Height;
                if (area < bestArea) { best = child; bestArea = area; }
            }
            if (best is null) break;
            chain.Add(best);
            current = best;
        }
        return chain;
    }

    /// <summary>
    /// Builds steps for <paramref name="chain"/> (as returned by <see cref="PathAt"/>). Prefers one
    /// descendant-scope step that is unique in the whole tree; otherwise one step per level, each using the
    /// most stable property set that identifies the element among its siblings.
    /// </summary>
    public static SelectorPath Build(string driver, IUiElement root, IReadOnlyList<IUiElement> chain)
    {
        if (chain.Count == 0) return new SelectorPath { Driver = driver };
        var target = chain[^1];

        // 1. A single unique descendant step: shortest and survives changes to the container hierarchy.
        var all = SelectorResolver.Descendants(root, SelectorResolver.MaxDescendantDepth).ToList();
        foreach (var props in Candidates)
        {
            var match = MatchFor(target.Info, props);
            if (match is null) continue;
            var step = new SelectorStep { Scope = SearchScope.Descendants, Match = match };
            var hits = all.Where(e => SelectorResolver.Matches(e.Info, step)).Take(2).ToList();
            if (hits.Count == 1 && Same(hits[0], target)) return new SelectorPath { Driver = driver, Steps = [step] };
        }

        // 2. One step per level.
        var steps = new List<SelectorStep>();
        var parent = root;
        foreach (var el in chain)
        {
            steps.Add(StepAmongSiblings(SafeChildren(parent).ToList(), el));
            parent = el;
        }
        return new SelectorPath { Driver = driver, Steps = steps };
    }

    /// <summary>True when the path resolves from the root to an element with the target's role and bounds.</summary>
    public static bool Verify(IUiElement root, SelectorPath path, IUiElement target)
    {
        var found = SelectorResolver.Resolve(root, path.Steps);
        return found is not null && Same(found, target);
    }

    private static SelectorStep StepAmongSiblings(List<IUiElement> siblings, IUiElement target)
    {
        SelectorStep? best = null;
        var bestCount = int.MaxValue;
        foreach (var props in Candidates)
        {
            var match = MatchFor(target.Info, props);
            if (match is null) continue;
            var step = new SelectorStep { Match = match };
            var hits = siblings.Where(s => SelectorResolver.Matches(s.Info, step)).ToList();
            var index = hits.FindIndex(h => Same(h, target));
            if (index < 0) continue;
            if (hits.Count == 1) return step;
            if (hits.Count < bestCount) { best = step with { Index = index }; bestCount = hits.Count; }
        }
        // Fallback: position among all siblings with no properties at all.
        return best ?? new SelectorStep { Index = Math.Max(0, siblings.FindIndex(s => Same(s, target))) };
    }

    /// <summary>Exact-match dictionary for these properties, or null if the element lacks any of them.</summary>
    private static Dictionary<string, string>? MatchFor(ElementInfo info, string[] props)
    {
        var all = info.Properties;
        var match = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in props)
        {
            if (!all.TryGetValue(p, out var v) || string.IsNullOrWhiteSpace(v)) return null;
            if (p == "ctrlId" && v == "0") return null;   // 0 = no control id
            match[p] = Escape(v);
        }
        return match;
    }

    /// <summary>Values are patterns: keep literal text literal (wraps it in an anchored regex when it contains * ? or re:).</summary>
    public static string Literal(string v) => Escape(v);

    private static string Escape(string v) =>
        v.StartsWith("re:", StringComparison.Ordinal) || v.Contains('*') || v.Contains('?')
            ? "re:^" + System.Text.RegularExpressions.Regex.Escape(v) + "$"
            : v;

    private static bool Same(IUiElement a, IUiElement b) =>
        ReferenceEquals(a, b) || (a.Info.Bounds == b.Info.Bounds && a.Info.Role == b.Info.Role && a.Info.Name == b.Info.Name);

    private static IEnumerable<IUiElement> SafeChildren(IUiElement e)
    {
        try { return e.Children().ToList(); }
        catch { return []; }
    }
}
