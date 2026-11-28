using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Rpa.Agent;
using Rpa.Orchestrator;

namespace Rpa.Orchestrator.Tests;

/// <summary>Clock the tests move by hand (schedules, lost robots).</summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class OrchestratorTests : IAsyncLifetime
{
    private const string Admin = "adm_test-token";
    private readonly string _data = Path.Combine(Path.GetTempPath(), "rpa-orch-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero));
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _admin = null!;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public ValueTask InitializeAsync()
    {
        OrchestratorApp.LongPoll = TimeSpan.FromMilliseconds(300);
        AgentLoop.LogFlushInterval = TimeSpan.FromMilliseconds(100);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Orchestrator:DataDir", _data);
            b.UseSetting("Orchestrator:AdminToken", Admin);
            b.ConfigureServices(s => s.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock)));
        });
        _admin = _factory.CreateClient();
        _admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Admin);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_data, recursive: true); } catch (IOException) { }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task PutFlow(string name, string json)
    {
        using var r = await _admin.PutAsync($"/api/flows/{name}", new StringContent(json, Encoding.UTF8, "application/json"), Ct);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync(Ct));
    }

    private async Task<(string Id, string Token)> NewRobot(string name)
    {
        var r = await _admin.PostAsJsonAsync("/api/robots", new { name }, Ct);
        r.EnsureSuccessStatusCode();
        var j = await r.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return (j.GetProperty("id").GetString()!, j.GetProperty("token").GetString()!);
    }

    private async Task<string> Enqueue(string flow, object? vars = null, string? robot = null)
    {
        var r = await _admin.PostAsJsonAsync("/api/jobs", new { flow, vars, robot }, Ct);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync(Ct));
        return (await r.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;
    }

    private async Task<JsonElement> Job(string id) => await _admin.GetFromJsonAsync<JsonElement>($"/api/jobs/{id}", Ct);

    private AgentClient Agent(string token)
    {
        var http = _factory.CreateClient();
        return new AgentClient(http, token);
    }

    private const string FlowWithSecret = """
        { "name": "pay", "variables": { "amount": "1" }, "steps": [ { "type": "log", "message": "pay ${amount} as ${secrets.erpUser}" } ] }
        """;

    [Fact]
    public async Task Admin_and_robot_tokens_are_separate()
    {
        using var anon = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/flows", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _admin.GetAsync("/api/flows", Ct)).StatusCode);

        var (_, token) = await NewRobot("bot1");
        using var robotAsAdmin = _factory.CreateClient();
        robotAsAdmin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await robotAsAdmin.GetAsync("/api/flows", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _admin.PostAsync("/api/agent/next", null, Ct)).StatusCode);

        // The UI page is public; it asks for the token itself.
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/", Ct)).StatusCode);
    }

    [Fact]
    public async Task Job_runs_on_a_robot_with_variables_secrets_log_and_artifacts()
    {
        await PutFlow("pay", FlowWithSecret);
        (await _admin.PutAsJsonAsync("/api/secrets/erpUser", new { value = "svc-rpa" }, Ct)).EnsureSuccessStatusCode();
        var (_, token) = await NewRobot("bot1");
        var id = await Enqueue("pay", new Dictionary<string, string> { ["amount"] = "42" });
        Assert.Equal("queued", (await Job(id)).GetProperty("status").GetString());

        Rpa.Agent.AgentJob? seen = null;
        var loop = new AgentLoop(Agent(token), async (job, dir, log, ct) =>
        {
            seen = job;
            log("step 1 ok");
            var shot = Path.Combine(dir, "step-1-failed.png");
            await File.WriteAllBytesAsync(shot, [1, 2, 3], ct);
            return new AgentRunResult(true, null, JsonSerializer.SerializeToElement(new { total = 42 }), [shot]);
        }, Path.Combine(_data, "work"));
        Assert.True(await loop.RunOnceAsync(Ct));

        Assert.Equal("42", seen!.Vars["amount"]);
        Assert.Equal("svc-rpa", seen.Secrets["erpUser"]);   // only referenced secrets are sent
        var job = await Job(id);
        Assert.Equal("succeeded", job.GetProperty("status").GetString());
        Assert.Equal("bot1", job.GetProperty("robot").GetString());
        Assert.Contains("step 1 ok", job.GetProperty("log").GetString());
        Assert.Equal(42, job.GetProperty("result").GetProperty("total").GetInt32());
        Assert.Equal([1, 2, 3], await _admin.GetByteArrayAsync($"/api/jobs/{id}/artifacts/step-1-failed.png", Ct));

        // Secret values never come back through the admin API.
        var secrets = await _admin.GetStringAsync("/api/secrets", Ct);
        Assert.DoesNotContain("svc-rpa", secrets);
    }

    [Fact]
    public async Task Missing_secret_fails_the_job_without_running_it()
    {
        await PutFlow("pay", FlowWithSecret);
        var (_, token) = await NewRobot("bot1");
        var id = await Enqueue("pay");
        var ran = false;
        var loop = new AgentLoop(Agent(token), (_, _, _, _) => { ran = true; return Task.FromResult(new AgentRunResult(true, null, null, [])); }, _data);
        Assert.False(await loop.RunOnceAsync(Ct));   // nothing runnable
        Assert.False(ran);
        var job = await Job(id);
        Assert.Equal("failed", job.GetProperty("status").GetString());
        Assert.Contains("erpUser", job.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Jobs_for_a_named_robot_go_only_to_it()
    {
        await PutFlow("f", """{ "name": "f", "steps": [ { "type": "log", "message": "x" } ] }""");
        var (_, t1) = await NewRobot("bot1");
        var (_, t2) = await NewRobot("bot2");
        var id = await Enqueue("f", robot: "bot2");
        var ok = new RunJob((_, _, _, _) => Task.FromResult(new AgentRunResult(true, null, null, [])));
        Assert.False(await new AgentLoop(Agent(t1), ok, _data).RunOnceAsync(Ct));
        Assert.True(await new AgentLoop(Agent(t2), ok, _data).RunOnceAsync(Ct));
        Assert.Equal("succeeded", (await Job(id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Cancel_queued_and_running_jobs()
    {
        await PutFlow("f", """{ "name": "f", "steps": [ { "type": "log", "message": "x" } ] }""");
        var (_, token) = await NewRobot("bot1");

        var queued = await Enqueue("f");
        (await _admin.PostAsync($"/api/jobs/{queued}/cancel", null, Ct)).EnsureSuccessStatusCode();
        Assert.Equal("cancelled", (await Job(queued)).GetProperty("status").GetString());

        var running = await Enqueue("f");
        var started = new TaskCompletionSource();
        var loop = new AgentLoop(Agent(token), async (_, _, _, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);   // a long flow, until cancelled
            return new AgentRunResult(true, null, null, []);
        }, _data);
        var runTask = loop.RunOnceAsync(Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        (await _admin.PostAsync($"/api/jobs/{running}/cancel", null, Ct)).EnsureSuccessStatusCode();
        Assert.True(await runTask.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal("cancelled", (await Job(running)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Schedules_enqueue_once_per_due_time()
    {
        await PutFlow("f", """{ "name": "f", "steps": [ { "type": "log", "message": "x" } ] }""");
        var r = await _admin.PutAsJsonAsync("/api/schedules/every-15", new { flow = "f", cron = "*/15 * * * *", vars = new { mode = "batch" } }, Ct);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync(Ct));
        var schedule = await r.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 9, 15, 0, TimeSpan.Zero), schedule.GetProperty("nextRun").GetDateTimeOffset());

        var scheduler = _factory.Services.GetRequiredService<Scheduler>();
        Assert.Equal(0, scheduler.RunDue());
        _clock.Now = _clock.Now.AddMinutes(50);   // downtime spanning several due times
        Assert.Equal(1, scheduler.RunDue());       // one run, not a burst
        Assert.Equal(0, scheduler.RunDue());

        var jobs = await _admin.GetFromJsonAsync<JsonElement[]>("/api/jobs", Ct);
        var job = Assert.Single(jobs!);
        Assert.Equal("every-15", job.GetProperty("scheduleId").GetString());
        Assert.Equal("batch", job.GetProperty("vars").GetProperty("mode").GetString());

        var bad = await _admin.PutAsJsonAsync("/api/schedules/bad", new { flow = "f", cron = "not cron" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Jobs_of_a_silent_robot_fail()
    {
        await PutFlow("f", """{ "name": "f", "steps": [ { "type": "log", "message": "x" } ] }""");
        var (_, token) = await NewRobot("bot1");
        var id = await Enqueue("f");
        var job = await Agent(token).NextAsync(Ct);   // claimed, then the robot "dies"
        Assert.Equal(id, job!.Id);

        var store = _factory.Services.GetRequiredService<Store>();
        _clock.Now = _clock.Now.AddMinutes(1);
        Assert.Equal(0, store.FailLostJobs(_clock.Now - BackgroundLoop.RobotTimeout, _clock.Now));
        _clock.Now = _clock.Now.AddMinutes(5);
        Assert.Equal(1, store.FailLostJobs(_clock.Now - BackgroundLoop.RobotTimeout, _clock.Now));
        Assert.Equal("failed", (await Job(id)).GetProperty("status").GetString());
    }

    private async Task<JsonElement> PostLog(string token, string id, object body)
    {
        using var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var r = await c.PostAsJsonAsync($"/api/agent/jobs/{id}/log", body, Ct);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync(Ct));
        return await r.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    [Fact]
    public async Task Long_job_that_keeps_logging_is_not_failed_and_learns_when_it_was()
    {
        await PutFlow("f", """{ "name": "f", "steps": [ { "type": "log", "message": "x" } ] }""");
        var (_, token) = await NewRobot("bot1");
        var id = await Enqueue("f");
        Assert.Equal(id, (await Agent(token).NextAsync(Ct))!.Id);
        var store = _factory.Services.GetRequiredService<Store>();

        for (var i = 0; i < 10; i++)   // 10 minutes of work, logging every minute
        {
            _clock.Now = _clock.Now.AddMinutes(1);
            Assert.False((await PostLog(token, id, new { lines = new[] { $"minute {i}" } })).GetProperty("cancel").GetBoolean());
            Assert.Equal(0, store.FailLostJobs(_clock.Now - BackgroundLoop.RobotTimeout, _clock.Now));
        }
        Assert.Equal("running", (await Job(id)).GetProperty("status").GetString());

        _clock.Now = _clock.Now.AddMinutes(5);   // now it goes silent
        Assert.Equal(1, store.FailLostJobs(_clock.Now - BackgroundLoop.RobotTimeout, _clock.Now));
        // The robot is told to stop at its next log call; a body without lines is accepted.
        Assert.True((await PostLog(token, id, new { })).GetProperty("cancel").GetBoolean());
    }

    [Fact]
    public async Task Removing_a_robot_fails_its_running_jobs()
    {
        await PutFlow("f", """{ "name": "f", "steps": [ { "type": "log", "message": "x" } ] }""");
        var (robotId, token) = await NewRobot("bot1");
        var id = await Enqueue("f");
        await Agent(token).NextAsync(Ct);
        (await _admin.DeleteAsync($"/api/robots/{robotId}", Ct)).EnsureSuccessStatusCode();
        var job = await Job(id);
        Assert.Equal("failed", job.GetProperty("status").GetString());
        Assert.Contains("removed", job.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Secret_and_robot_names_are_case_insensitive()
    {
        await PutFlow("pay", """{ "name": "pay", "steps": [ { "type": "log", "message": "${secrets.ERPUSER}" } ] }""");
        (await _admin.PutAsJsonAsync("/api/secrets/erpUser", new { value = "v1" }, Ct)).EnsureSuccessStatusCode();
        (await _admin.PutAsJsonAsync("/api/secrets/ERPuser", new { value = "v2" }, Ct)).EnsureSuccessStatusCode();   // replaces, no duplicate
        Assert.Single(await _admin.GetFromJsonAsync<JsonElement[]>("/api/secrets", Ct) ?? []);

        var (_, token) = await NewRobot("bot1");
        await Enqueue("pay", robot: "BOT1");
        var job = await Agent(token).NextAsync(Ct);
        Assert.NotNull(job);
        Assert.Equal("v2", job.Secrets["ERPUSER"]);   // keyed as the flow spells it; rpa agent makes the variable case-insensitive
    }

    [Fact]
    public async Task Secrets_are_redacted_from_log_result_and_text_artifacts()
    {
        await PutFlow("pay", FlowWithSecret);
        (await _admin.PutAsJsonAsync("/api/secrets/erpUser", new { value = "Sup3r\"secret" }, Ct)).EnsureSuccessStatusCode();
        var (_, token) = await NewRobot("bot1");
        var id = await Enqueue("pay");
        var loop = new AgentLoop(Agent(token), async (job, dir, log, ct) =>
        {
            var pw = job.Secrets["erpUser"];
            log($"typing {pw} into the field");
            var file = Path.Combine(dir, "result.json");
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { variables = new { copy = pw } }), ct);
            return new AgentRunResult(false, $"login failed for {pw}", JsonSerializer.SerializeToElement(new { copy = pw }), [file]);
        }, _data);
        Assert.True(await loop.RunOnceAsync(Ct));

        var raw = (await _admin.GetStringAsync($"/api/jobs/{id}", Ct)) + await _admin.GetStringAsync($"/api/jobs/{id}/artifacts/result.json", Ct);
        Assert.DoesNotContain("Sup3r", raw);
        Assert.Contains("***", raw);
    }

    [Fact]
    public async Task Artifacts_are_refused_after_the_job_finished()
    {
        await PutFlow("f", """{ "name": "f", "steps": [ { "type": "log", "message": "x" } ] }""");
        var (_, token) = await NewRobot("bot1");
        var id = await Enqueue("f");
        await new AgentLoop(Agent(token), (_, _, _, _) => Task.FromResult(new AgentRunResult(true, null, null, [])), _data).RunOnceAsync(Ct);
        using var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var r = await c.PostAsync($"/api/agent/jobs/{id}/artifacts/late.png", new ByteArrayContent([1]), Ct);
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
    }

    [Fact]
    public async Task Invalid_flows_and_names_are_rejected()
    {
        using var bad = await _admin.PutAsync("/api/flows/x", new StringContent("{ \"steps\": 5 }", Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        using var badName = await _admin.PutAsync("/api/flows/..%2Fescape", new StringContent("{}", Encoding.UTF8), Ct);
        Assert.NotEqual(HttpStatusCode.OK, badName.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PostAsJsonAsync("/api/jobs", new { flow = "nope" }, Ct)).StatusCode);
    }

    [Fact]
    public void Vault_round_trips_and_binds_the_name()
    {
        var v = new Vault(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var blob = v.Encrypt("p@ss", "erp");
        Assert.Equal("p@ss", v.Decrypt(blob, "erp"));
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => v.Decrypt(blob, "other"));
        blob[^1] ^= 1;
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => v.Decrypt(blob, "erp"));
    }
}
