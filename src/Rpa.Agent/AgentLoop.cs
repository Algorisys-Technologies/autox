using System.Text.Json;

namespace Rpa.Agent;

/// <summary>What running one job produced. Files in <see cref="Artifacts"/> are uploaded by name.</summary>
public sealed record AgentRunResult(bool Success, string? Error, JsonElement? Result, IReadOnlyList<string> Artifacts);

/// <summary>Runs a job's flow. Must honor <paramref name="ct"/> (cancellation from the orchestrator).</summary>
public delegate Task<AgentRunResult> RunJob(AgentJob job, string workDirectory, Action<string> log, CancellationToken ct);

/// <summary>
/// The robot loop: heartbeat, wait for a job, run it while streaming the log (which also reports
/// cancellation), upload artifacts, report the result. One job at a time: the desktop is shared.
/// </summary>
public sealed class AgentLoop(AgentClient client, RunJob run, string workRoot, Action<string>? log = null)
{
    public static TimeSpan LogFlushInterval { get; set; } = TimeSpan.FromSeconds(2);
    public static TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>How long the result of a finished job is retried while the orchestrator is unreachable.</summary>
    public static TimeSpan FinishRetryFor { get; set; } = TimeSpan.FromMinutes(10);

    private readonly Action<string> _log = log ?? (_ => { });

    public string Machine { get; init; } = Environment.MachineName;
    public string Version { get; init; } = typeof(AgentLoop).Assembly.GetName().Version?.ToString() ?? "0";

    public async Task RunAsync(CancellationToken ct)
    {
        var name = await client.HeartbeatAsync(Machine, Version, ct);
        _log($"Connected as robot '{name}'. Waiting for jobs.");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                _log($"Orchestrator unreachable ({ex.Message}); retrying in {RetryDelay.TotalSeconds:0}s.");
                await Task.Delay(RetryDelay, ct);
            }
        }
    }

    /// <summary>Waits for one job and runs it. Returns false when no job arrived.</summary>
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        var job = await client.NextAsync(ct);
        if (job is null) return false;
        _log($"Job {job.Id}: {job.Flow} v{job.FlowVersion}");

        var dir = Path.Combine(workRoot, job.Id);
        Directory.CreateDirectory(dir);
        var pending = new List<string>();
        var gate = new Lock();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);

        async Task FlushAsync()
        {
            string[] lines;
            lock (gate) { lines = [.. pending]; pending.Clear(); }
            if (await client.LogAsync(job.Id, lines, ct) && !cancel.IsCancellationRequested)
            {
                _log($"Job {job.Id}: cancellation requested.");
                cancel.Cancel();
            }
        }

        // Pump the log (and learn about cancellation) while the flow runs.
        using var pumpStop = new CancellationTokenSource();
        var pump = Task.Run(async () =>
        {
            while (!pumpStop.IsCancellationRequested)
            {
                try { await Task.Delay(LogFlushInterval, pumpStop.Token); } catch (OperationCanceledException) { break; }
                // Any failure (network, timeout, bad reply) just waits for the next round: the pump must never die,
                // or cancellation would go unnoticed and the job would look idle to the orchestrator.
                try { await FlushAsync(); } catch (Exception) when (!pumpStop.IsCancellationRequested) { }
            }
        });

        var redact = Redactor(job.Secrets);
        AgentRunResult result;
        try
        {
            result = await run(job, dir, line => { lock (gate) pending.Add(redact(line)); }, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            result = new AgentRunResult(false, "Cancelled.", null, []);
        }
        catch (Exception ex)
        {
            result = new AgentRunResult(false, ex.Message, null, []);
        }
        finally
        {
            pumpStop.Cancel();
            try { await pump; } catch (Exception) { }
        }

        // Secret values never leave the robot: not in the error, the result or the log.
        result = result with
        {
            Error = result.Error is null ? null : redact(result.Error),
            Result = result.Result is { } r ? JsonDocument.Parse(redact(r.GetRawText())).RootElement : null,
        };
        try { await FlushAsync(); } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
        foreach (var file in result.Artifacts.Where(File.Exists))
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(file, ct);
                // Text artifacts (result.json, logs) are redacted too; images cannot be, so avoid typing secrets into visible fields.
                if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                    bytes = System.Text.Encoding.UTF8.GetBytes(redact(System.Text.Encoding.UTF8.GetString(bytes)));
                await client.UploadAsync(job.Id, Path.GetFileName(file), bytes, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException) { _log($"  upload of {Path.GetFileName(file)} failed: {ex.Message}"); }
        }
        var status = await FinishWithRetryAsync(job.Id, result, ct);
        _log($"Job {job.Id}: {status}{(result.Error is null ? "" : $" ({result.Error})")}");
        return true;
    }

    /// <summary>
    /// The result is retried until the orchestrator answers definitively: losing it would leave the job
    /// "running" until the idle sweep fails it. A 4xx answer (the job is no longer ours) is final.
    /// </summary>
    private async Task<string> FinishWithRetryAsync(string jobId, AgentRunResult result, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + FinishRetryFor;
        for (var delay = TimeSpan.FromSeconds(1); ; delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, RetryDelay.Ticks)))
        {
            try { return await client.FinishAsync(jobId, result.Success, result.Error, result.Result, ct); }
            catch (HttpRequestException ex) when (ex.StatusCode is { } code && (int)code is >= 400 and < 500)
            {
                return $"not recorded ({ex.Message})";
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                _log($"  could not report the result yet ({ex.Message}); retrying");
                await Task.Delay(delay, ct);
            }
        }
    }

    /// <summary>Replaces each secret value with ***, longest first (so one secret containing another is fully hidden).</summary>
    public static Func<string, string> Redactor(IReadOnlyDictionary<string, string> secrets)
    {
        var values = secrets.Values.Where(v => v.Length >= 3).Distinct().OrderByDescending(v => v.Length).ToArray();
        if (values.Length == 0) return s => s;
        return s =>
        {
            foreach (var v in values)
            {
                s = s.Replace(v, "***", StringComparison.Ordinal);
                // JSON-escaped form, for values with quotes or backslashes inside result JSON.
                var escaped = JsonSerializer.Serialize(v)[1..^1];
                if (escaped != v) s = s.Replace(escaped, "***", StringComparison.Ordinal);
            }
            return s;
        };
    }
}
