using Rpa.Core.Drivers;
using Rpa.Core.Selectors;

namespace Rpa.Core.Runtime;

/// <summary>Finds elements for a <see cref="Selector"/>: matching windows times paths, with polling until a timeout.</summary>
public sealed class SelectorEngine(DriverRegistry drivers, IDesktop desktop)
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    public IEnumerable<WindowRef> MatchWindows(WindowMatch m) =>
        desktop.Windows().Where(w =>
            (m.Title is null || ValueMatcher.IsMatch(m.Title, w.Title)) &&
            (m.Class is null || ValueMatcher.IsMatch(m.Class, w.ClassName)) &&
            (m.Process is null || ValueMatcher.IsMatch(m.Process, w.ProcessName)));

    /// <summary>One attempt. Returns the element and the window it lives in, or null.</summary>
    public Found? TryFind(Selector selector)
    {
        foreach (var window in MatchWindows(selector.Window))
        {
            foreach (var path in selector.Paths)
            {
                IUiElement? root;
                try { root = drivers.Get(path.Driver).GetRoot(window.Handle); }
                catch (KeyNotFoundException) { throw; }
                catch { continue; }   // driver cannot attach to this window; try the next path
                if (root is null) continue;

                var el = path.Steps.Count == 0 ? root : SelectorResolver.Resolve(root, path.Steps);
                if (el is not null) return new Found(el, window, path);
            }
        }
        return null;
    }

    public async Task<Found> FindAsync(Selector selector, TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var found = TryFind(selector);
            if (found is not null) return found;
            if (DateTime.UtcNow >= deadline) throw new ElementNotFoundException(selector, timeout);
            await Task.Delay(PollInterval, ct);
        }
    }

    public sealed record Found(IUiElement Element, WindowRef Window, SelectorPath Path);
}

public sealed class ElementNotFoundException(Selector selector, TimeSpan timeout)
    : Exception($"Element not found within {timeout.TotalSeconds:0.#}s. Window: {Describe(selector.Window)}; tried drivers: {string.Join(", ", selector.Paths.Select(p => p.Driver))}")
{
    public Selector Selector { get; } = selector;

    private static string Describe(WindowMatch w) =>
        string.Join(" ", new[] { ("title", w.Title), ("class", w.Class), ("process", w.Process) }
            .Where(x => x.Item2 is not null).Select(x => $"{x.Item1}={x.Item2}")) is { Length: > 0 } s ? s : "(any)";
}
