namespace Rpa.Core.Drivers;

public sealed class DriverRegistry
{
    private readonly List<IAutomationDriver> _drivers = [];

    public IReadOnlyList<IAutomationDriver> All => _drivers;

    public DriverRegistry Add(IAutomationDriver driver)
    {
        if (_drivers.Any(d => string.Equals(d.Name, driver.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Driver '{driver.Name}' is already registered.");
        _drivers.Add(driver);
        return this;
    }

    public IAutomationDriver Get(string name) =>
        _drivers.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new KeyNotFoundException($"Unknown driver '{name}'. Known: {string.Join(", ", _drivers.Select(d => d.Name))}");

    /// <summary>Drivers that can see into the window, best fit first, then by priority.</summary>
    public IReadOnlyList<(IAutomationDriver Driver, DriverFit Fit)> Rank(nint windowHandle) =>
        _drivers
            .Select(d => (Driver: d, Fit: SafeProbe(d, windowHandle)))
            .Where(x => x.Fit != DriverFit.None)
            .OrderByDescending(x => x.Fit)
            .ThenBy(x => x.Driver.Priority)
            .ToList();

    private static DriverFit SafeProbe(IAutomationDriver d, nint hwnd)
    {
        try { return d.Probe(hwnd); }
        catch { return DriverFit.None; }
    }
}
