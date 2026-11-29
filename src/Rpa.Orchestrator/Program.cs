using System.Text.Json;
using System.Text.RegularExpressions;
using Cronos;
using Rpa.Core.Flows;
using Rpa.Orchestrator;

var app = OrchestratorApp.Build(args);
app.Run();

/// <summary>Entry point type for WebApplicationFactory in tests.</summary>
public partial class Program;

namespace Rpa.Orchestrator
{
    public static partial class OrchestratorApp
    {
        public const string RobotItem = "robot";

        /// <summary>
        /// Configuration: Orchestrator:DataDir (default ./orchestrator-data), Orchestrator:AdminToken (optional; otherwise one
        /// is generated on first start and printed once), ASPNETCORE_URLS / --urls (default http://localhost:5180).
        /// Put it behind HTTPS (Kestrel certificate or a reverse proxy) when robots connect over a network.
        /// </summary>
        public static WebApplication Build(string[] args)
        {
            var builder = WebApplication.CreateSlimBuilder(args);
            if (string.IsNullOrEmpty(builder.Configuration["urls"]) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
                builder.WebHost.UseUrls("http://localhost:5180");
            builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);

            var dataDir = Path.GetFullPath(builder.Configuration["Orchestrator:DataDir"] ?? "orchestrator-data");
            Directory.CreateDirectory(dataDir);
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton(new Store(Path.Combine(dataDir, "orchestrator.db")));
            builder.Services.AddSingleton(Vault.Open(dataDir));
            builder.Services.AddSingleton<Scheduler>();
            builder.Services.AddHostedService<BackgroundLoop>();

            var app = builder.Build();
            var store = app.Services.GetRequiredService<Store>();
            EnsureAdminToken(store, builder.Configuration["Orchestrator:AdminToken"], app.Logger);

            app.Use(async (ctx, next) =>
            {
                ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
                ctx.Response.Headers["X-Frame-Options"] = "DENY";
                if (ctx.Request.Path.StartsWithSegments("/api"))
                {
                    var token = ctx.Request.Headers.Authorization.ToString() is var h && h.StartsWith("Bearer ", StringComparison.Ordinal) ? h[7..].Trim() : "";
                    var hash = Tokens.Hash(token);
                    if (ctx.Request.Path.StartsWithSegments("/api/agent"))
                    {
                        if (token.Length == 0 || store.RobotByTokenHash(hash) is not { } robot) { ctx.Response.StatusCode = 401; return; }
                        ctx.Items[RobotItem] = robot;
                    }
                    else if (token.Length == 0 || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                                 System.Text.Encoding.ASCII.GetBytes(hash), System.Text.Encoding.ASCII.GetBytes(store.GetSetting("admin_token_hash") ?? "")))
                    {
                        ctx.Response.StatusCode = 401;
                        return;
                    }
                }
                await next();
            });

            // The console ships in wwwroot next to the binary. Serve it from there rather than from the content root
            // (the current folder), so the server works wherever it is started from.
            var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            if (Directory.Exists(webRoot) && !Directory.Exists(Path.Combine(app.Environment.ContentRootPath, "wwwroot")))
            {
                var files = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(webRoot);
                app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
                app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
            }
            else
            {
                app.UseDefaultFiles();
                app.UseStaticFiles();
            }
            MapAdmin(app.MapGroup("/api"));
            MapAgent(app.MapGroup("/api/agent"));
            return app;
        }

        private static void EnsureAdminToken(Store store, string? configured, ILogger log)
        {
            if (!string.IsNullOrEmpty(configured)) { store.SetSetting("admin_token_hash", Tokens.Hash(configured)); return; }
            if (store.GetSetting("admin_token_hash") is not null) return;
            var token = Tokens.New("adm");
            store.SetSetting("admin_token_hash", Tokens.Hash(token));
            // Shown once; only its hash is stored.
            Console.WriteLine($"Admin token (shown once, store it safely): {token}");
            log.LogWarning("Generated a new admin token; it was printed to the console once.");
        }

        [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.\-]{0,99}$")]
        private static partial Regex NameRule();

        private static bool ValidName(string n) => NameRule().IsMatch(n);

        // ---------------------------------------------------------------- admin API

        private static void MapAdmin(RouteGroupBuilder api)
        {
            api.MapGet("/info", (Store s) => new { version = typeof(OrchestratorApp).Assembly.GetName().Version?.ToString(), robots = s.Robots().Count, flows = s.Flows().Count });

            // flows
            api.MapGet("/flows", (Store s) => s.Flows().Select(f => new { f.Name, f.Version, f.Updated }));
            api.MapGet("/flows/{name}", (string name, Store s) => s.Flow(name) is { } f ? Results.Text(f.Content, "application/json") : Results.NotFound());
            api.MapPut("/flows/{name}", async (string name, HttpRequest req, Store s, TimeProvider clock) =>
            {
                if (!ValidName(name)) return Results.BadRequest(new { error = "Flow names use letters, digits, '.', '_' and '-'." });
                var text = await new StreamReader(req.Body).ReadToEndAsync();
                try { Flow.FromJson(text); }
                catch (Exception ex) { return Results.UnprocessableEntity(new { error = ex.Message }); }
                var f = s.SaveFlow(name, text, clock.GetUtcNow());
                return Results.Ok(new { f.Name, f.Version, f.Updated });
            });
            api.MapDelete("/flows/{name}", (string name, Store s) => s.DeleteFlow(name) ? Results.NoContent() : Results.NotFound());

            // robots
            api.MapGet("/robots", (Store s, TimeProvider clock) => s.Robots().Select(r => new
            {
                r.Id, r.Name, r.Created, r.LastSeen, r.Machine, r.Version,
                online = r.LastSeen is { } seen && clock.GetUtcNow() - seen < BackgroundLoop.RobotTimeout,
            }));
            api.MapPost("/robots", (NewRobot body, Store s, TimeProvider clock) =>
            {
                if (!ValidName(body.Name)) return Results.BadRequest(new { error = "Robot names use letters, digits, '.', '_' and '-'." });
                if (s.Robots().Any(r => string.Equals(r.Name, body.Name, StringComparison.OrdinalIgnoreCase)))
                    return Results.Conflict(new { error = $"A robot named '{body.Name}' exists." });
                var token = Tokens.New("bot");
                var robot = s.AddRobot(body.Name, Tokens.Hash(token), clock.GetUtcNow());
                return Results.Ok(new { robot.Id, robot.Name, token });   // the only time the token is returned
            });
            api.MapDelete("/robots/{id}", (string id, Store s, TimeProvider clock) => s.DeleteRobot(id, clock.GetUtcNow()) ? Results.NoContent() : Results.NotFound());

            // jobs
            api.MapPost("/jobs", (NewJob body, Store s, TimeProvider clock) =>
            {
                if (s.Flow(body.Flow) is not { } f) return Results.NotFound(new { error = $"No flow '{body.Flow}'." });
                var job = s.Enqueue(f.Name, f.Version, body.Vars ?? [], body.Robot, body.Priority ?? 0, null, clock.GetUtcNow());
                return Results.Ok(JobView(job, s));
            });
            api.MapGet("/jobs", (string? status, int? limit, Store s) => s.Jobs(status, Math.Clamp(limit ?? 50, 1, 500)).Select(j => JobView(j, s, includeLog: false)));
            api.MapGet("/jobs/{id}", (string id, Store s) => s.Job(id) is { } j ? Results.Ok(JobView(j, s)) : Results.NotFound());
            api.MapPost("/jobs/{id}/cancel", (string id, Store s, TimeProvider clock) => s.Cancel(id, clock.GetUtcNow()) ? Results.Ok() : Results.Conflict(new { error = "The job is not queued or running." }));
            api.MapGet("/jobs/{id}/artifacts/{name}", (string id, string name, Store s) =>
                s.Artifact(id, name) is { } bytes ? Results.File(bytes, name.EndsWith(".png") ? "image/png" : name.EndsWith(".json") ? "application/json" : "application/octet-stream", name) : Results.NotFound());

            // schedules
            api.MapGet("/schedules", (Store s) => s.Schedules());
            api.MapPut("/schedules/{id}", (string id, NewSchedule body, Store s, TimeProvider clock) =>
            {
                if (!ValidName(id)) return Results.BadRequest(new { error = "Schedule ids use letters, digits, '.', '_' and '-'." });
                if (s.Flow(body.Flow) is null) return Results.NotFound(new { error = $"No flow '{body.Flow}'." });
                CronExpression cron;
                TimeZoneInfo tz;
                try
                {
                    cron = CronExpression.Parse(body.Cron, body.Cron.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard);
                    tz = TimeZoneInfo.FindSystemTimeZoneById(body.TimeZone ?? "UTC");
                }
                catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
                var enabled = body.Enabled ?? true;
                var next = enabled ? cron.GetNextOccurrence(clock.GetUtcNow(), tz) : null;
                var existing = s.Schedule(id);
                return Results.Ok(s.SaveSchedule(new ScheduleRow(id, body.Flow, body.Cron, tz.Id, JsonSerializer.Serialize(body.Vars ?? []), body.Robot, enabled, next, existing?.LastRun)));
            });
            api.MapDelete("/schedules/{id}", (string id, Store s) => s.DeleteSchedule(id) ? Results.NoContent() : Results.NotFound());

            // secrets (write-only: values are never returned by the admin API)
            api.MapGet("/secrets", (Store s) => s.SecretNames().Select(x => new { x.Name, x.Updated }));
            api.MapPut("/secrets/{name}", (string name, SecretValue body, Store s, Vault v, TimeProvider clock) =>
            {
                if (!ValidName(name)) return Results.BadRequest(new { error = "Secret names use letters, digits, '.', '_' and '-'." });
                s.SaveSecret(name, v.Encrypt(body.Value ?? "", name), clock.GetUtcNow());
                return Results.NoContent();
            });
            api.MapDelete("/secrets/{name}", (string name, Store s) => s.DeleteSecret(name) ? Results.NoContent() : Results.NotFound());
        }

        private static object JobView(JobRow j, Store s, bool includeLog = true) => new
        {
            j.Id, j.Flow, j.FlowVersion, vars = JsonSerializer.Deserialize<Dictionary<string, string>>(j.Vars), j.Status, j.Robot, j.Priority,
            j.Created, j.Started, j.Finished, j.Error, result = j.Result is null ? (JsonElement?)null : JsonDocument.Parse(j.Result).RootElement,
            j.ScheduleId, j.CancelRequested, log = includeLog ? j.Log : null, artifacts = includeLog ? s.Artifacts(j.Id) : null,
        };

        // ---------------------------------------------------------------- robot API

        /// <summary>Longest a robot's request for work is held open when the queue is empty.</summary>
        public static TimeSpan LongPoll { get; set; } = TimeSpan.FromSeconds(25);

        [GeneratedRegex(@"\$\{secrets\.([A-Za-z0-9][A-Za-z0-9_.\-]*)\}")]
        private static partial Regex SecretRef();

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> ActivePolls = new();

        /// <summary>The claimed job as the robot receives it, or null when it was failed instead (missing flow or secrets).</summary>
        private static AgentJob? Prepare(JobRow job, RobotRow robot, Store s, Vault v, TimeProvider clock)
        {
            var flow = s.Flow(job.Flow);
            if (flow is null)
            {
                s.Finish(job.Id, robot.Id, JobStatus.Failed, $"Flow '{job.Flow}' was deleted.", null, clock.GetUtcNow());
                return null;
            }
            // Send only the secrets this flow references, decrypted, as the "secrets" object variable.
            var secrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var missing = new List<string>();
            foreach (var name in SecretRef().Matches(flow.Content).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (s.Secret(name) is { } stored) secrets[name] = v.Decrypt(stored.Blob, stored.Name);
                else missing.Add(name);
            }
            if (missing.Count > 0)
            {
                s.Finish(job.Id, robot.Id, JobStatus.Failed, $"Missing secrets: {string.Join(", ", missing)}", null, clock.GetUtcNow());
                return null;
            }
            // The robot runs the latest content, so report that version.
            return new AgentJob(job.Id, job.Flow, flow.Version, flow.Content, JsonSerializer.Deserialize<Dictionary<string, string>>(job.Vars) ?? [], secrets);
        }

        private const int MaxArtifactsPerJob = 50;
        private const long MaxArtifactBytes = 20 * 1024 * 1024;

        private static void MapAgent(RouteGroupBuilder agent)
        {
            agent.MapPost("/heartbeat", (HttpContext ctx, AgentHello body, Store s, TimeProvider clock) =>
            {
                var robot = (RobotRow)ctx.Items[RobotItem]!;
                s.Heartbeat(robot.Id, clock.GetUtcNow(), body.Machine, body.Version);
                return Results.Ok(new { robot.Id, robot.Name });
            });

            // Long poll: returns a job as soon as one can be claimed, or 204 after LongPoll. One poll per robot:
            // a new poll ends the previous one, so a robot token cannot hold many connections.
            agent.MapPost("/next", async (HttpContext ctx, Store s, Vault v, TimeProvider clock) =>
            {
                var robot = (RobotRow)ctx.Items[RobotItem]!;
                using var mine = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                if (ActivePolls.TryGetValue(robot.Id, out var previous)) { try { previous.Cancel(); } catch (ObjectDisposedException) { } }
                ActivePolls[robot.Id] = mine;
                try
                {
                    s.Heartbeat(robot.Id, clock.GetUtcNow(), null, null);
                    // Real elapsed time, not the injectable clock: that one is for timestamps and schedules.
                    var waited = System.Diagnostics.Stopwatch.StartNew();
                    while (!mine.IsCancellationRequested)
                    {
                        if (s.Claim(robot, clock.GetUtcNow()) is { } job)
                        {
                            try
                            {
                                if (Prepare(job, robot, s, v, clock) is { } ready) return Results.Ok(ready);
                                continue;   // failed before running (missing flow or secret): try the next job
                            }
                            catch
                            {
                                s.Requeue(job.Id);   // e.g. the vault cannot decrypt: give the job back, do not strand it
                                throw;
                            }
                        }
                        if (waited.Elapsed >= LongPoll) break;
                        try { await Task.Delay(TimeSpan.FromMilliseconds(500), mine.Token); }
                        catch (OperationCanceledException) { break; }
                    }
                    return Results.NoContent();
                }
                finally
                {
                    ActivePolls.TryRemove(new KeyValuePair<string, CancellationTokenSource>(robot.Id, mine));
                }
            });

            // Log lines also mean "still working on it" (job activity). The reply tells the robot to stop when the job
            // was cancelled or is no longer running there (failed as lost, removed, ...).
            agent.MapPost("/jobs/{id}/log", (string id, HttpContext ctx, AgentLog body, Store s, TimeProvider clock) =>
            {
                var robot = (RobotRow)ctx.Items[RobotItem]!;
                var now = clock.GetUtcNow();
                s.Heartbeat(robot.Id, now, null, null);
                var running = s.AppendLog(id, robot.Id, string.Concat((body.Lines ?? []).Select(l => l + "\n")), now);
                return Results.Ok(new { cancel = !running || s.Job(id)?.CancelRequested == true });
            });

            agent.MapPost("/jobs/{id}/artifacts/{name}", async (string id, string name, HttpContext ctx, Store s, TimeProvider clock) =>
            {
                var robot = (RobotRow)ctx.Items[RobotItem]!;
                if (s.Job(id) is not { } job || job.RobotId != robot.Id || job.Status != JobStatus.Running) return Results.NotFound();
                if (name.Contains('/') || name.Contains('\\') || name.Length > 120) return Results.BadRequest();
                if (s.ArtifactCount(id) >= MaxArtifactsPerJob) return Results.StatusCode(429);
                if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                    limit.MaxRequestBodySize = MaxArtifactBytes;   // rejected while reading, not after buffering
                using var ms = new MemoryStream();
                try { await ctx.Request.Body.CopyToAsync(ms); }
                catch (Microsoft.AspNetCore.Http.BadHttpRequestException) { return Results.StatusCode(413); }
                if (ms.Length > MaxArtifactBytes) return Results.StatusCode(413);
                s.SaveArtifact(id, name, ms.ToArray());
                s.Heartbeat(robot.Id, clock.GetUtcNow(), null, null);
                s.Touch(id, clock.GetUtcNow());
                return Results.NoContent();
            });

            agent.MapPost("/jobs/{id}/finish", (string id, HttpContext ctx, AgentFinish body, Store s, TimeProvider clock) =>
            {
                var robot = (RobotRow)ctx.Items[RobotItem]!;
                s.Heartbeat(robot.Id, clock.GetUtcNow(), null, null);
                var cancelled = s.Job(id)?.CancelRequested == true && !body.Success;
                var status = body.Success ? JobStatus.Succeeded : cancelled ? JobStatus.Cancelled : JobStatus.Failed;
                return s.Finish(id, robot.Id, status, body.Error, body.Result?.GetRawText(), clock.GetUtcNow())
                    ? Results.Ok(new { status })
                    : Results.Conflict(new { error = "The job is not running on this robot." });
            });
        }
    }

    public sealed record NewRobot(string Name);
    public sealed record NewJob(string Flow, Dictionary<string, string>? Vars, string? Robot, int? Priority);
    public sealed record NewSchedule(string Flow, string Cron, string? TimeZone, Dictionary<string, string>? Vars, string? Robot, bool? Enabled);
    public sealed record SecretValue(string? Value);
    public sealed record AgentHello(string? Machine, string? Version);
    public sealed record AgentJob(string Id, string Flow, int FlowVersion, string FlowJson, Dictionary<string, string> Vars, Dictionary<string, string> Secrets);
    public sealed record AgentLog(List<string>? Lines);
    public sealed record AgentFinish(bool Success, string? Error, JsonElement? Result);

    /// <summary>Enqueues jobs for due schedules and computes their next run.</summary>
    public sealed class Scheduler(Store store, TimeProvider clock, ILogger<Scheduler> log)
    {
        public int RunDue()
        {
            var now = clock.GetUtcNow();
            var count = 0;
            foreach (var s in store.DueSchedules(now))
            {
                DateTimeOffset? next = null;
                try
                {
                    var cron = CronExpression.Parse(s.Cron, s.Cron.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard);
                    next = cron.GetNextOccurrence(now, TimeZoneInfo.FindSystemTimeZoneById(s.TimeZone));
                    if (store.Flow(s.Flow) is { } flow)
                    {
                        store.Enqueue(flow.Name, flow.Version, JsonSerializer.Deserialize<Dictionary<string, string>>(s.Vars) ?? [], s.Robot, 0, s.Id, now);
                        count++;
                    }
                    else log.LogWarning("Schedule {Id}: flow {Flow} no longer exists", s.Id, s.Flow);
                }
                catch (Exception ex) { log.LogError(ex, "Schedule {Id} failed", s.Id); }
                store.MarkScheduleRun(s.Id, now, next);   // one run per due time, even after downtime
            }
            return count;
        }
    }

    /// <summary>Every few seconds: start due schedules, fail jobs of robots that went silent.</summary>
    public sealed class BackgroundLoop(Scheduler scheduler, Store store, TimeProvider clock, ILogger<BackgroundLoop> log) : BackgroundService
    {
        /// <summary>A robot is shown offline after this, and a running job with no activity (log, artifact) for this long fails.</summary>
        public static readonly TimeSpan RobotTimeout = TimeSpan.FromMinutes(2);

        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), clock);
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    scheduler.RunDue();
                    var now = clock.GetUtcNow();
                    var lost = store.FailLostJobs(now - RobotTimeout, now);
                    if (lost > 0) log.LogWarning("{Count} job(s) failed: their robot stopped responding", lost);
                }
                catch (Exception ex) { log.LogError(ex, "Background loop error"); }
            }
        }
    }
}
