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
    public Found? TryFind(Selector selector) => TryFind(selector, null);

    private Found? TryFind(Selector selector, Dictionary<string, string>? errors)
    {
        foreach (var window in MatchWindows(selector.Window))
        {
            foreach (var path in selector.Paths)
            {
                IUiElement? root;
                try { root = drivers.Get(path.Driver).GetRoot(window.Handle); }
                catch (KeyNotFoundException) { throw; }
                catch (Exception ex)
                {
                    // The driver cannot attach to this window; try the next path, but keep the reason.
                    if (errors is not null) errors[path.Driver] = ex.Message;
                    continue;
                }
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
        var errors = new Dictionary<string, string>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var found = TryFind(selector, errors);
            if (found is not null) return found;
            if (DateTime.UtcNow >= deadline)
                throw new ElementNotFoundException(selector, timeout, errors, MatchWindows(selector.Window).Count());
            await Task.Delay(PollInterval, ct);
        }
    }

    public sealed record Found(IUiElement Element, WindowRef Window, SelectorPath Path);
}

public sealed class ElementNotFoundException(Selector selector, TimeSpan timeout,
    IReadOnlyDictionary<string, string>? driverErrors = null, int matchingWindows = -1)
    : Exception(BuildMessage(selector, timeout, driverErrors, matchingWindows))
{
    public IReadOnlyDictionary<string, string> DriverErrors { get; } = driverErrors ?? new Dictionary<string, string>();

    private static string BuildMessage(Selector s, TimeSpan timeout, IReadOnlyDictionary<string, string>? errors, int windows)
    {
        var msg = $"Element not found within {timeout.TotalSeconds:0.#}s. Window: {Describe(s.Window)}";
        msg += windows switch { 0 => " (no matching window)", > 0 => $" ({windows} matching window{(windows == 1 ? "" : "s")})", _ => "" };
        msg += $"; tried drivers: {string.Join(", ", s.Paths.Select(p => p.Driver))}";
        if (errors is { Count: > 0 }) msg += ". Driver errors: " + string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value}"));
        return msg;
    }

    public Selector Selector { get; } = selector;

    private static string Describe(WindowMatch w) =>
        string.Join(" ", new[] { ("title", w.Title), ("class", w.Class), ("process", w.Process) }
            .Where(x => x.Item2 is not null).Select(x => $"{x.Item1}={x.Item2}")) is { Length: > 0 } s ? s : "(any)";
}
