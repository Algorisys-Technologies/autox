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
                try { await FlushAsync(); } catch (HttpRequestException) { /* next round */ }
            }
        });

        AgentRunResult result;
        try
        {
            result = await run(job, dir, line => { lock (gate) pending.Add(line); }, cancel.Token);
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
            await pump;
        }

        await FlushAsync();
        foreach (var file in result.Artifacts.Where(File.Exists))
        {
            try { await client.UploadAsync(job.Id, Path.GetFileName(file), await File.ReadAllBytesAsync(file, ct), ct); }
            catch (HttpRequestException ex) { _log($"  upload of {Path.GetFileName(file)} failed: {ex.Message}"); }
        }
        var status = await client.FinishAsync(job.Id, result.Success, result.Error, result.Result, ct);
        _log($"Job {job.Id}: {status}{(result.Error is null ? "" : $" ({result.Error})")}");
        return true;
    }
}
