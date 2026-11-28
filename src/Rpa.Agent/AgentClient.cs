using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Rpa.Agent;

public sealed record AgentJob(string Id, string Flow, int FlowVersion, string FlowJson, Dictionary<string, string> Vars, Dictionary<string, string> Secrets);

/// <summary>HTTP client for the orchestrator's robot API (/api/agent/*), authenticated with the robot token.</summary>
public sealed class AgentClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;

    /// <param name="http">BaseAddress must point at the orchestrator.</param>
    public AgentClient(HttpClient http, string robotToken)
    {
        _http = http;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", robotToken);
        _http.Timeout = TimeSpan.FromSeconds(90);   // longer than the server's long poll
    }

    public async Task<string> HeartbeatAsync(string machine, string version, CancellationToken ct)
    {
        using var r = await _http.PostAsJsonAsync("api/agent/heartbeat", new { machine, version }, Json, ct);
        await EnsureAsync(r);
        return (await r.Content.ReadFromJsonAsync<JsonElement>(Json, ct)).GetProperty("name").GetString() ?? "";
    }

    /// <summary>Waits (server-side long poll) for a job. Null when none arrived in time.</summary>
    public async Task<AgentJob?> NextAsync(CancellationToken ct)
    {
        using var r = await _http.PostAsync("api/agent/next", null, ct);
        if (r.StatusCode == HttpStatusCode.NoContent) return null;
        await EnsureAsync(r);
        return await r.Content.ReadFromJsonAsync<AgentJob>(Json, ct);
    }

    /// <summary>Appends log lines. Returns true when the job's cancellation was requested.</summary>
    public async Task<bool> LogAsync(string jobId, IReadOnlyList<string> lines, CancellationToken ct)
    {
        using var r = await _http.PostAsJsonAsync($"api/agent/jobs/{Uri.EscapeDataString(jobId)}/log", new { lines }, Json, ct);
        await EnsureAsync(r);
        return (await r.Content.ReadFromJsonAsync<JsonElement>(Json, ct)).GetProperty("cancel").GetBoolean();
    }

    public async Task UploadAsync(string jobId, string name, byte[] content, CancellationToken ct)
    {
        using var body = new ByteArrayContent(content);
        using var r = await _http.PostAsync($"api/agent/jobs/{Uri.EscapeDataString(jobId)}/artifacts/{Uri.EscapeDataString(name)}", body, ct);
        await EnsureAsync(r);
    }

    public async Task<string> FinishAsync(string jobId, bool success, string? error, JsonElement? result, CancellationToken ct)
    {
        using var r = await _http.PostAsJsonAsync($"api/agent/jobs/{Uri.EscapeDataString(jobId)}/finish", new { success, error, result }, Json, ct);
        await EnsureAsync(r);
        return (await r.Content.ReadFromJsonAsync<JsonElement>(Json, ct)).GetProperty("status").GetString() ?? "";
    }

    private static async Task EnsureAsync(HttpResponseMessage r)
    {
        if (r.IsSuccessStatusCode) return;
        var body = await r.Content.ReadAsStringAsync();
        throw new HttpRequestException(r.StatusCode == HttpStatusCode.Unauthorized
            ? "The orchestrator rejected the robot token."
            : $"Orchestrator returned {(int)r.StatusCode}: {body}", null, r.StatusCode);
    }
}
