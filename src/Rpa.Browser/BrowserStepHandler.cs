using System.Text.Json.Nodes;
using Rpa.Core.Flows;
using Rpa.Core.Runtime;

namespace Rpa.Browser;

/// <summary>Runs the browser* steps. One browser session at a time; browserOpen replaces an open one.</summary>
public sealed class BrowserStepHandler : IStepHandler, IAsyncDisposable
{
    private BrowserSession? _session;

    /// <summary>Default profile folder (one per browser), so flows never touch the user's everyday profile.</summary>
    public string ProfileRoot { get; init; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rpa", "browser-profiles");

    public bool CanHandle(FlowStep step) => step is BrowserOpenStep or BrowserGotoStep or BrowserTargetStep or BrowserEvalStep or BrowserCloseStep;

    public async Task ExecuteAsync(FlowStep step, StepContext ctx, CancellationToken ct)
    {
        switch (step)
        {
            case BrowserOpenStep s:
                await CloseAsync();
                var profile = s.Profile is null ? Path.Combine(ProfileRoot, s.Browser.ToLowerInvariant()) : ctx.Path(s.Profile);
                _session = await BrowserSession.LaunchAsync(ctx.Text(s.Browser), profile, s.Headless, ct);
                if (s.Url is not null) await _session.GotoAsync(ResolveUrl(ctx, s.Url), ctx.Timeout, ct);
                break;
            case BrowserGotoStep s:
                await Session().GotoAsync(ResolveUrl(ctx, s.Url), ctx.Timeout, ct);
                break;
            case BrowserClickStep s:
                await Session().ClickAsync(ctx.Text(s.Css), ctx.Timeout, ct);
                break;
            case BrowserTypeStep s:
                await Session().TypeAsync(ctx.Text(s.Css), ctx.Text(s.Text), s.ClearFirst, ctx.Timeout, ct);
                break;
            case BrowserGetTextStep s:
                ctx.Variables[s.Into] = await Session().GetTextAsync(ctx.Text(s.Css), s.Attribute is null ? null : ctx.Text(s.Attribute), ctx.Timeout, ct);
                break;
            case BrowserWaitStep s:
                await Session().WaitAsync(ctx.Text(s.Css), s.State, ctx.Timeout, ct);
                break;
            case BrowserEvalStep s:
                var value = await Session().EvalAsync(ctx.Text(s.Script), ct);
                if (s.Into is not null) ctx.Variables[s.Into] = ToVariable(value);
                break;
            case BrowserCloseStep:
                await CloseAsync();
                break;
        }
    }

    /// <summary>Absolute URLs pass through; anything else is a file relative to the flow's folder.</summary>
    private static string ResolveUrl(StepContext ctx, string template)
    {
        var url = ctx.Text(template);
        if (Uri.TryCreate(url, UriKind.Absolute, out var u)) return u.IsFile ? u.AbsoluteUri : url;   // http(s), about:, data:, file:, C:\...
        return new Uri(ctx.Path(url)).AbsoluteUri;
    }

    private BrowserSession Session() => _session ?? throw new InvalidOperationException("No browser is open: add a browserOpen step first.");

    /// <summary>JSON from the page to flow variable types (string, double, bool, list, object).</summary>
    private static object? ToVariable(JsonNode? n) => n switch
    {
        null => null,
        JsonArray a => a.Select(ToVariable).ToList(),
        JsonObject o => o.ToDictionary(kv => kv.Key, kv => ToVariable(kv.Value), StringComparer.OrdinalIgnoreCase),
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        _ => n.ToString(),
    };

    private async Task CloseAsync()
    {
        if (_session is null) return;
        await _session.DisposeAsync();
        _session = null;
    }

    public ValueTask DisposeAsync() => new(CloseAsync());
}
