using Rpa.Core.Drivers;

namespace Rpa.Core.Selectors;

/// <summary>Resolves selector steps against an element tree. Driver-agnostic; the tree comes from <see cref="IUiElement.Children"/>.</summary>
public static class SelectorResolver
{
    /// <summary>Safety limit for descendant searches over huge trees.</summary>
    public const int MaxDescendantDepth = 25;

    public static IUiElement? Resolve(IUiElement root, IReadOnlyList<SelectorStep> steps)
    {
        IUiElement current = root;
        foreach (var step in steps)
        {
            var candidates = step.Scope == SearchScope.Children
                ? current.Children()
                : Descendants(current, MaxDescendantDepth);

            var matches = candidates.Where(e => Matches(e.Info, step));
            var next = matches.Skip(step.Index ?? 0).FirstOrDefault();
            if (next is null) return null;
            current = next;
        }
        return current;
    }

    public static bool Matches(ElementInfo info, SelectorStep step)
    {
        var props = info.Properties;
        foreach (var (key, pattern) in step.Match)
        {
            props.TryGetValue(key, out var value);
            if (!ValueMatcher.IsMatch(pattern, value)) return false;
        }
        return true;
    }

    /// <summary>Breadth-first, so shallow matches win over deep ones.</summary>
    public static IEnumerable<IUiElement> Descendants(IUiElement root, int maxDepth)
    {
        var queue = new Queue<(IUiElement El, int Depth)>();
        queue.Enqueue((root, 0));
        while (queue.Count > 0)
        {
            var (el, depth) = queue.Dequeue();
            if (depth >= maxDepth) continue;
            foreach (var child in el.Children())
            {
                yield return child;
                queue.Enqueue((child, depth + 1));
            }
        }
    }
}
