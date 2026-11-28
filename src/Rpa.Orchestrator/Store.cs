using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Rpa.Orchestrator;

public sealed record RobotRow(string Id, string Name, DateTimeOffset Created, DateTimeOffset? LastSeen, string? Machine, string? Version);
public sealed record FlowRow(string Name, int Version, string Content, DateTimeOffset Updated);
public sealed record JobRow(
    string Id, string Flow, int FlowVersion, string Vars, string Status, string? Robot, string? RobotId, int Priority,
    DateTimeOffset Created, DateTimeOffset? Started, DateTimeOffset? Finished, string? Error, string? Result,
    string? ScheduleId, bool CancelRequested, string Log);
public sealed record ScheduleRow(string Id, string Flow, string Cron, string TimeZone, string Vars, string? Robot, bool Enabled, DateTimeOffset? NextRun, DateTimeOffset? LastRun);

public static class JobStatus
{
    public const string Queued = "queued", Running = "running", Succeeded = "succeeded", Failed = "failed", Cancelled = "cancelled";
    public static bool IsFinal(string s) => s is Succeeded or Failed or Cancelled;
}

/// <summary>SQLite persistence. One connection per call; SQLite serializes writers, which is plenty for this load.</summary>
public sealed class Store
{
    private readonly string _cs;

    public Store(string databasePath)
    {
        _cs = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared }.ToString();
        using var c = Open();
        Exec(c, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS robots (id TEXT PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, token_hash TEXT NOT NULL UNIQUE,
              created TEXT NOT NULL, last_seen TEXT, machine TEXT, version TEXT);
            CREATE TABLE IF NOT EXISTS flows (name TEXT PRIMARY KEY, version INTEGER NOT NULL, content TEXT NOT NULL, updated TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS jobs (id TEXT PRIMARY KEY, flow TEXT NOT NULL, flow_version INTEGER NOT NULL, vars TEXT NOT NULL,
              status TEXT NOT NULL, robot TEXT, robot_id TEXT, priority INTEGER NOT NULL DEFAULT 0, created TEXT NOT NULL, started TEXT,
              finished TEXT, error TEXT, result TEXT, schedule_id TEXT, cancel_requested INTEGER NOT NULL DEFAULT 0, log TEXT NOT NULL DEFAULT '',
              last_activity TEXT);
            CREATE INDEX IF NOT EXISTS jobs_status ON jobs (status, priority DESC, created);
            CREATE TABLE IF NOT EXISTS artifacts (job_id TEXT NOT NULL, name TEXT NOT NULL, content BLOB NOT NULL, PRIMARY KEY (job_id, name));
            CREATE TABLE IF NOT EXISTS schedules (id TEXT PRIMARY KEY, flow TEXT NOT NULL, cron TEXT NOT NULL, time_zone TEXT NOT NULL,
              vars TEXT NOT NULL, robot TEXT, enabled INTEGER NOT NULL, next_run TEXT, last_run TEXT);
            CREATE TABLE IF NOT EXISTS secrets (name TEXT PRIMARY KEY COLLATE NOCASE, blob BLOB NOT NULL, updated TEXT NOT NULL);
            """);
        // Databases created before last_activity existed.
        using (var cmd = Cmd(c, "SELECT COUNT(*) FROM pragma_table_info('jobs') WHERE name = 'last_activity'", []))
            if (Convert.ToInt64(cmd.ExecuteScalar()) == 0) Exec(c, "ALTER TABLE jobs ADD COLUMN last_activity TEXT;");
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        Exec(c, "PRAGMA busy_timeout = 5000;");
        return c;
    }

    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(c, sql, args);
        cmd.ExecuteNonQuery();
    }

    private static SqliteCommand Cmd(SqliteConnection c, string sql, (string, object?)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v switch
        {
            null => DBNull.Value,
            DateTimeOffset d => d.ToUniversalTime().ToString("O"),
            bool b => b ? 1 : 0,
            _ => v,
        });
        return cmd;
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] args)
    {
        using var c = Open();
        using var cmd = Cmd(c, sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    private int Execute(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        using var cmd = Cmd(c, sql, args);
        return cmd.ExecuteNonQuery();
    }

    private static DateTimeOffset? Date(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : DateTimeOffset.Parse(r.GetString(i));
    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    // ---------------------------------------------------------------- settings

    public string? GetSetting(string key) => Query("SELECT value FROM settings WHERE key = $k", r => r.GetString(0), ("$k", key)).FirstOrDefault();
    public void SetSetting(string key, string value) =>
        Execute("INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v", ("$k", key), ("$v", value));

    // ---------------------------------------------------------------- robots

    public RobotRow AddRobot(string name, string tokenHash, DateTimeOffset now)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        Execute("INSERT INTO robots (id, name, token_hash, created) VALUES ($id, $n, $h, $c)", ("$id", id), ("$n", name), ("$h", tokenHash), ("$c", now));
        return new RobotRow(id, name, now, null, null, null);
    }

    public List<RobotRow> Robots() =>
        Query("SELECT id, name, created, last_seen, machine, version FROM robots ORDER BY name", MapRobot);

    public RobotRow? RobotByTokenHash(string hash) =>
        Query("SELECT id, name, created, last_seen, machine, version FROM robots WHERE token_hash = $h", MapRobot, ("$h", hash)).FirstOrDefault();

    /// <summary>Removes the robot; its running jobs fail (they would otherwise stay "running" forever).</summary>
    public bool DeleteRobot(string id, DateTimeOffset now)
    {
        Execute($"UPDATE jobs SET status = '{JobStatus.Failed}', error = 'The robot was removed.', finished = $t WHERE robot_id = $id AND status = '{JobStatus.Running}'",
            ("$t", now), ("$id", id));
        return Execute("DELETE FROM robots WHERE id = $id", ("$id", id)) > 0;
    }

    public void Heartbeat(string robotId, DateTimeOffset now, string? machine, string? version) =>
        Execute("UPDATE robots SET last_seen = $t, machine = COALESCE($m, machine), version = COALESCE($v, version) WHERE id = $id",
            ("$t", now), ("$m", machine), ("$v", version), ("$id", robotId));

    private static RobotRow MapRobot(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), Date(r, 2)!.Value, Date(r, 3), Str(r, 4), Str(r, 5));

    // ---------------------------------------------------------------- flows

    public FlowRow SaveFlow(string name, string content, DateTimeOffset now)
    {
        Execute("""
            INSERT INTO flows (name, version, content, updated) VALUES ($n, 1, $c, $t)
            ON CONFLICT(name) DO UPDATE SET version = version + 1, content = $c, updated = $t
            """, ("$n", name), ("$c", content), ("$t", now));
        return Flow(name)!;
    }

    public FlowRow? Flow(string name) =>
        Query("SELECT name, version, content, updated FROM flows WHERE name = $n", r => new FlowRow(r.GetString(0), r.GetInt32(1), r.GetString(2), Date(r, 3)!.Value), ("$n", name)).FirstOrDefault();

    public List<FlowRow> Flows() =>
        Query("SELECT name, version, '' AS content, updated FROM flows ORDER BY name", r => new FlowRow(r.GetString(0), r.GetInt32(1), "", Date(r, 3)!.Value));

    public bool DeleteFlow(string name) => Execute("DELETE FROM flows WHERE name = $n", ("$n", name)) > 0;

    // ---------------------------------------------------------------- jobs

    private const string JobColumns = "id, flow, flow_version, vars, status, robot, robot_id, priority, created, started, finished, error, result, schedule_id, cancel_requested, log";

    private static JobRow MapJob(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetString(4), Str(r, 5), Str(r, 6), r.GetInt32(7),
        Date(r, 8)!.Value, Date(r, 9), Date(r, 10), Str(r, 11), Str(r, 12), Str(r, 13), r.GetInt32(14) != 0, r.GetString(15));

    public JobRow Enqueue(string flow, int flowVersion, Dictionary<string, string> vars, string? robot, int priority, string? scheduleId, DateTimeOffset now)
    {
        var id = $"{now:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        Execute($"""
            INSERT INTO jobs (id, flow, flow_version, vars, status, robot, priority, created, schedule_id)
            VALUES ($id, $f, $fv, $v, '{JobStatus.Queued}', $r, $p, $c, $s)
            """, ("$id", id), ("$f", flow), ("$fv", flowVersion), ("$v", JsonSerializer.Serialize(vars)), ("$r", robot), ("$p", priority), ("$c", now), ("$s", scheduleId));
        return Job(id)!;
    }

    public JobRow? Job(string id) => Query($"SELECT {JobColumns} FROM jobs WHERE id = $id", MapJob, ("$id", id)).FirstOrDefault();

    public List<JobRow> Jobs(string? status, int limit) =>
        Query($"SELECT {JobColumns} FROM jobs WHERE ($s IS NULL OR status = $s) ORDER BY created DESC LIMIT $l", MapJob, ("$s", status), ("$l", limit));

    /// <summary>Atomically takes the next queued job this robot may run (unassigned, or assigned to its name).</summary>
    public JobRow? Claim(RobotRow robot, DateTimeOffset now) =>
        Query($"""
            UPDATE jobs SET status = '{JobStatus.Running}', robot_id = $rid, robot = COALESCE(robot, $rn), started = $t, last_activity = $t
            WHERE id = (SELECT id FROM jobs WHERE status = '{JobStatus.Queued}' AND cancel_requested = 0 AND (robot IS NULL OR robot = $rn COLLATE NOCASE)
                        ORDER BY priority DESC, created LIMIT 1)
            RETURNING {JobColumns}
            """, MapJob, ("$rid", robot.Id), ("$rn", robot.Name), ("$t", now)).FirstOrDefault();

    /// <summary>Appends to the log of a running job owned by this robot and records activity. False when the job is not running there.</summary>
    public bool AppendLog(string jobId, string robotId, string text, DateTimeOffset now) =>
        Execute($"UPDATE jobs SET log = substr(log || $l, -200000), last_activity = $t WHERE id = $id AND robot_id = $r AND status = '{JobStatus.Running}'",
            ("$l", text), ("$t", now), ("$id", jobId), ("$r", robotId)) > 0;

    public void Touch(string jobId, DateTimeOffset now) =>
        Execute("UPDATE jobs SET last_activity = $t WHERE id = $id", ("$t", now), ("$id", jobId));

    /// <summary>A job that went back to the queue (e.g. the claim response could not be prepared).</summary>
    public void Requeue(string jobId) =>
        Execute($"UPDATE jobs SET status = '{JobStatus.Queued}', robot_id = NULL, started = NULL, last_activity = NULL WHERE id = $id AND status = '{JobStatus.Running}'",
            ("$id", jobId));

    public bool Finish(string jobId, string robotId, string status, string? error, string? result, DateTimeOffset now) =>
        Execute($"UPDATE jobs SET status = $s, error = $e, result = $res, finished = $t WHERE id = $id AND robot_id = $r AND status = '{JobStatus.Running}'",
            ("$s", status), ("$e", error), ("$res", result), ("$t", now), ("$id", jobId), ("$r", robotId)) > 0;

    /// <summary>Queued jobs are cancelled at once; running jobs get a flag the robot polls.</summary>
    public bool Cancel(string jobId, DateTimeOffset now) =>
        Execute($"""
            UPDATE jobs SET cancel_requested = 1,
              status = CASE WHEN status = '{JobStatus.Queued}' THEN '{JobStatus.Cancelled}' ELSE status END,
              finished = CASE WHEN status = '{JobStatus.Queued}' THEN $t ELSE finished END
            WHERE id = $id AND status IN ('{JobStatus.Queued}', '{JobStatus.Running}')
            """, ("$id", jobId), ("$t", now)) > 0;

    /// <summary>
    /// Running jobs with no activity (log, artifact) since <paramref name="idleBefore"/>, or whose robot no longer exists,
    /// are failed. Activity is per job: a robot that keeps polling but dropped a job does not keep the job alive.
    /// </summary>
    public int FailLostJobs(DateTimeOffset idleBefore, DateTimeOffset now) =>
        Execute($"""
            UPDATE jobs SET status = '{JobStatus.Failed}', error = 'The robot stopped reporting on this job.', finished = $t
            WHERE status = '{JobStatus.Running}'
              AND (COALESCE(last_activity, started) < $before OR robot_id IS NULL OR robot_id NOT IN (SELECT id FROM robots))
            """, ("$t", now), ("$before", idleBefore));

    public int ArtifactCount(string jobId) =>
        Query("SELECT COUNT(*) FROM artifacts WHERE job_id = $j", r => r.GetInt32(0), ("$j", jobId)).First();

    public void SaveArtifact(string jobId, string name, byte[] content) =>
        Execute("INSERT INTO artifacts (job_id, name, content) VALUES ($j, $n, $c) ON CONFLICT(job_id, name) DO UPDATE SET content = $c",
            ("$j", jobId), ("$n", name), ("$c", content));

    public byte[]? Artifact(string jobId, string name) =>
        Query("SELECT content FROM artifacts WHERE job_id = $j AND name = $n", r => (byte[])r.GetValue(0), ("$j", jobId), ("$n", name)).FirstOrDefault();

    public List<string> Artifacts(string jobId) =>
        Query("SELECT name FROM artifacts WHERE job_id = $j ORDER BY name", r => r.GetString(0), ("$j", jobId));

    // ---------------------------------------------------------------- schedules

    private const string ScheduleColumns = "id, flow, cron, time_zone, vars, robot, enabled, next_run, last_run";

    private static ScheduleRow MapSchedule(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), Str(r, 5), r.GetInt32(6) != 0, Date(r, 7), Date(r, 8));

    public ScheduleRow SaveSchedule(ScheduleRow s)
    {
        Execute($"""
            INSERT INTO schedules ({ScheduleColumns}) VALUES ($id, $f, $c, $tz, $v, $r, $e, $n, $l)
            ON CONFLICT(id) DO UPDATE SET flow = $f, cron = $c, time_zone = $tz, vars = $v, robot = $r, enabled = $e, next_run = $n
            """, ("$id", s.Id), ("$f", s.Flow), ("$c", s.Cron), ("$tz", s.TimeZone), ("$v", s.Vars), ("$r", s.Robot), ("$e", s.Enabled), ("$n", s.NextRun), ("$l", s.LastRun));
        return Schedule(s.Id)!;
    }

    public ScheduleRow? Schedule(string id) => Query($"SELECT {ScheduleColumns} FROM schedules WHERE id = $id", MapSchedule, ("$id", id)).FirstOrDefault();
    public List<ScheduleRow> Schedules() => Query($"SELECT {ScheduleColumns} FROM schedules ORDER BY flow", MapSchedule);
    public bool DeleteSchedule(string id) => Execute("DELETE FROM schedules WHERE id = $id", ("$id", id)) > 0;

    public List<ScheduleRow> DueSchedules(DateTimeOffset now) =>
        Query($"SELECT {ScheduleColumns} FROM schedules WHERE enabled = 1 AND next_run IS NOT NULL AND next_run <= $t", MapSchedule, ("$t", now));

    public void MarkScheduleRun(string id, DateTimeOffset ran, DateTimeOffset? next) =>
        Execute("UPDATE schedules SET last_run = $l, next_run = $n WHERE id = $id", ("$l", ran), ("$n", next), ("$id", id));

    // ---------------------------------------------------------------- secrets

    /// <summary>Names are case-insensitive (also in databases created before the column was NOCASE).</summary>
    public void SaveSecret(string name, byte[] blob, DateTimeOffset now)
    {
        Execute("DELETE FROM secrets WHERE name = $n COLLATE NOCASE", ("$n", name));
        Execute("INSERT INTO secrets (name, blob, updated) VALUES ($n, $b, $t)", ("$n", name), ("$b", blob), ("$t", now));
    }

    /// <summary>The stored name (its original case) and blob.</summary>
    public (string Name, byte[] Blob)? Secret(string name) =>
        Query("SELECT name, blob FROM secrets WHERE name = $n COLLATE NOCASE", r => (r.GetString(0), (byte[])r.GetValue(1)), ("$n", name))
            .Select(x => ((string, byte[])?)x).FirstOrDefault();
    public List<(string Name, DateTimeOffset Updated)> SecretNames() => Query("SELECT name, updated FROM secrets ORDER BY name", r => (r.GetString(0), Date(r, 1)!.Value));
    public bool DeleteSecret(string name) => Execute("DELETE FROM secrets WHERE name = $n COLLATE NOCASE", ("$n", name)) > 0;
}
