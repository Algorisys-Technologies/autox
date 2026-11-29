# Orchestrator

The orchestrator runs flows on robots from one place. It keeps a flow library, a job queue, schedules,
a credential vault and run history. It is platform-neutral .NET (Linux or Windows) and stores
everything in one SQLite file, so it needs no database server.

```
rpa-orchestrator  <-- HTTPS -->  rpa agent (robot 1, Windows desktop)
  SQLite file                   rpa agent (robot 2, ...)
  web console at /
```

## Run the server

```bash
./rpa-orchestrator --urls http://0.0.0.0:5180 --Orchestrator:DataDir=/var/lib/rpa       # release package
dotnet out/orchestrator/rpa-orchestrator.dll --urls http://0.0.0.0:5180                # from a source build
```

The web console is served from the `wwwroot` folder next to the binary, wherever you start it from.
For local use, `scripts/services.sh` (Linux) and `services.ps1` (Windows) start and stop it in the background.

- On first start it prints an **admin token** once. Only its hash is stored. Alternatively, set
  `Orchestrator:AdminToken` yourself (configuration or the `Orchestrator__AdminToken` environment variable).
- **Vault key:** `RPA_ORCH_KEY` (base64, 32 bytes), or `<DataDir>/master.key`, which is created on first start
  with owner-only permissions. Back up the key with the database. Without it, the secrets cannot be read.
- **Use HTTPS when robots connect over a network.** Configure a Kestrel certificate
  (`--Kestrel:Certificates:Default:Path=...`) or put a reverse proxy in front. Tokens travel in the
  `Authorization` header.
- Open `http://server:5180/` and sign in with the admin token.

## Add a robot

1. In the console, open **Robots**, enter a name and click **Add**. Copy the token, which is shown once.
2. On the robot machine, run this in a logged-in, unlocked desktop session (auto-logon for unattended robots):
   ```
   rpa agent --server https://server:5180 --token bot_... --base C:\rpa\samples
   ```
   `--base` is the folder that relative paths in flows resolve against (apps, data files, images).
   Job files and artifacts go to `%LOCALAPPDATA%\rpa\jobs` (`--work` changes this).

The robot sends heartbeats and asks for work with a long poll, so it needs no inbound ports. It runs one
job at a time, streams the log, stops when you cancel the job, and uploads `result.json` and failure
screenshots.

## Flows, jobs and schedules

- **Flows:** upload `*.flow.json` files. Saving the same name again creates a new version.
- **Jobs:** queue a flow with variables (JSON), optionally for a named robot (names are case-insensitive).
  Jobs run in priority order, then oldest first.
- **Running jobs report activity:** the robot posts its log every 2 seconds. A running job with no activity for
  2 minutes is failed, and so is a running job whose robot is removed. The robot learns at its next log call and stops.
- **Schedules:** cron (5 fields, or 6 with seconds) in a time zone, with variables and an optional robot.
  After downtime a schedule runs once, not once for every missed time.

## Secrets

Set secrets in **Secrets**. Flows use `${secrets.name}`:

```json
{ "type": "browserType", "css": "#password", "text": "${secrets.erpPassword}" }
```

- Values are encrypted with AES-256-GCM, and the secret's name is bound into the encryption.
- The admin API never returns a value.
- A robot receives only the secrets its flow references, and only when it claims the job.
- If a referenced secret is missing, the job fails before it runs.
- The robot replaces secret values (3 characters or longer) with `***` in log lines, errors, the result and text
  artifacts before sending them. Screenshots cannot be redacted, so avoid steps that show a secret on screen.
- Secret names are case-insensitive.

## API

Every `/api` call needs `Authorization: Bearer <token>`. Admin endpoints take the admin token; `/api/agent/*`
takes a robot token. A token of one kind does not work for the other.

| Admin | |
|---|---|
| `GET/PUT/DELETE /api/flows/{name}` | flow library (`PUT` body is the flow JSON) |
| `GET/POST /api/robots`, `DELETE /api/robots/{id}` | robots; `POST {name}` returns the token once |
| `POST /api/jobs {flow, vars, robot, priority}` | queue a job |
| `GET /api/jobs?status=&limit=`, `GET /api/jobs/{id}` | history, log, artifact names |
| `POST /api/jobs/{id}/cancel` | cancel a queued or running job |
| `GET /api/jobs/{id}/artifacts/{name}` | download `result.json` or a screenshot |
| `GET /api/schedules`, `PUT/DELETE /api/schedules/{id}` | `PUT {flow, cron, timeZone, vars, robot, enabled}` |
| `GET /api/secrets`, `PUT/DELETE /api/secrets/{name}` | `PUT {value}`; listing shows names only |
