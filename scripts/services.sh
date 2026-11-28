#!/usr/bin/env bash
# Start, stop and check the rpa servers on Linux.
#
# Usage: scripts/services.sh start|stop|restart|status [orchestrator|studio|all]   (default: all)
#
#   orchestrator  The real orchestrator server and web console (out/orchestrator). Needs the .NET 10 ASP.NET Core runtime.
#   studio        A Studio UI *preview* with fake data (scripts/studio-preview.mjs). Needs Node.js.
#                 The real Studio backend (`rpa studio`) only runs on Windows: use scripts/services.ps1 there.
#
# Run scripts/build.sh first: the servers run from out/.
#
# Environment:
#   RPA_STATE_DIR    pid files, logs and orchestrator data   (default: ~/.local/share/rpa)
#   RPA_ORCH_URLS    orchestrator listen address             (default: http://127.0.0.1:5180)
#   RPA_ADMIN_TOKEN  orchestrator admin token. If unset, the orchestrator creates one on first start
#                    and this script prints it from the log.
#   RPA_STUDIO_PORT  Studio preview port                     (default: 5199)
set -euo pipefail
umask 077   # logs can hold the admin token printed on first start

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$ROOT/out"
STATE="${RPA_STATE_DIR:-${XDG_DATA_HOME:-$HOME/.local/share}/rpa}"
ORCH_URLS="${RPA_ORCH_URLS:-http://127.0.0.1:5180}"
STUDIO_PORT="${RPA_STUDIO_PORT:-5199}"
mkdir -p "$STATE"

pidfile() { echo "$STATE/$1.pid"; }
logfile() { echo "$STATE/$1.log"; }

running() {   # running <name>: true when the pid file names a live process
  local f; f="$(pidfile "$1")"
  [[ -f $f ]] && kill -0 "$(cat "$f")" 2>/dev/null
}

wait_http() {   # wait_http <url> <seconds>
  for _ in $(seq 1 $(( $2 * 4 ))); do
    curl -s -o /dev/null "$1" && return 0
    sleep 0.25
  done
  return 1
}

port_free() {   # port_free <url>: fail when something already answers there (an old copy started some other way)
  if curl -s -o /dev/null --max-time 2 "$1/"; then
    echo "Something is already listening at $1. Stop it first (ss -ltnp shows its pid)." >&2
    return 1
  fi
}

start_orchestrator() {
  if running orchestrator; then echo "orchestrator: already running (pid $(cat "$(pidfile orchestrator)"))"; return; fi
  [[ -f $OUT/orchestrator/rpa-orchestrator.dll ]] || { echo "orchestrator: $OUT/orchestrator not found. Run scripts/build.sh first." >&2; return 1; }
  command -v dotnet >/dev/null || { echo "orchestrator: dotnet not found." >&2; return 1; }
  local log; log="$(logfile orchestrator)"
  # --contentRoot lets it find wwwroot (the web console) whatever the current folder is.
  local args=("$OUT/orchestrator/rpa-orchestrator.dll" --contentRoot "$OUT/orchestrator"
              --urls "$ORCH_URLS" --Orchestrator:DataDir="$STATE/orchestrator-data")
  [[ -n ${RPA_ADMIN_TOKEN:-} ]] && export Orchestrator__AdminToken="$RPA_ADMIN_TOKEN"
  local url="${ORCH_URLS%%;*}"; url="${url/0.0.0.0/127.0.0.1}"; url="${url/\*/127.0.0.1}"; url="${url/+/127.0.0.1}"
  port_free "$url" || return 1
  # nohup execs dotnet, so $! is the server's own pid.
  nohup dotnet "${args[@]}" >"$log" 2>&1 </dev/null &
  echo $! >"$(pidfile orchestrator)"
  if wait_http "$url/" 20; then
    echo "orchestrator: running at $url/ (pid $(cat "$(pidfile orchestrator)"), log $log)"
    local token; token="$(grep -A1 -i 'admin token' "$log" | grep -o 'adm_[A-Za-z0-9_-]*' | head -1 || true)"
    if [[ -n $token ]]; then echo "orchestrator: first start. Admin token (shown once, save it): $token"
    elif [[ -n ${RPA_ADMIN_TOKEN:-} ]]; then echo "orchestrator: sign in with \$RPA_ADMIN_TOKEN"
    else echo "orchestrator: sign in with the admin token printed on its first start"; fi
  else
    echo "orchestrator: did not start. Last lines of $log:" >&2; tail -20 "$log" >&2
    stop_one orchestrator >/dev/null; return 1
  fi
}

start_studio() {
  if running studio; then echo "studio: already running (pid $(cat "$(pidfile studio)"))"; return; fi
  [[ -f $OUT/studio/index.html ]] || { echo "studio: $OUT/studio not found. Run scripts/build.sh first." >&2; return 1; }
  command -v node >/dev/null || { echo "studio: node not found." >&2; return 1; }
  local log; log="$(logfile studio)"
  port_free "http://127.0.0.1:$STUDIO_PORT" || return 1
  nohup node "$ROOT/scripts/studio-preview.mjs" "$OUT/studio" "$ROOT/samples" "$STUDIO_PORT" >"$log" 2>&1 </dev/null &
  echo $! >"$(pidfile studio)"
  if wait_http "http://127.0.0.1:$STUDIO_PORT/" 10; then
    echo "studio: preview with fake data at http://127.0.0.1:$STUDIO_PORT/?token=test (pid $(cat "$(pidfile studio)"))"
  else
    echo "studio: did not start. Last lines of $log:" >&2; tail -20 "$log" >&2
    stop_one studio >/dev/null; return 1
  fi
}

stop_one() {
  local name=$1 f; f="$(pidfile "$name")"
  if ! running "$name"; then rm -f "$f"; echo "$name: not running"; return; fi
  local pid; pid="$(cat "$f")"
  kill "$pid"
  for _ in $(seq 1 40); do kill -0 "$pid" 2>/dev/null || break; sleep 0.25; done
  kill -0 "$pid" 2>/dev/null && kill -9 "$pid"
  rm -f "$f"
  echo "$name: stopped"
}

status_one() {
  if running "$1"; then echo "$1: running (pid $(cat "$(pidfile "$1")"), log $(logfile "$1"))"; else echo "$1: stopped"; fi
}

action="${1:-}"; target="${2:-all}"
case "$target" in
  orchestrator|studio) names=("$target") ;;
  all) names=(orchestrator studio) ;;
  *) echo "Unknown server '$target'. Use orchestrator, studio or all." >&2; exit 2 ;;
esac

rc=0
case "$action" in
  start)   for n in "${names[@]}"; do "start_$n" || rc=1; done ;;
  stop)    for n in "${names[@]}"; do stop_one "$n"; done ;;
  restart) for n in "${names[@]}"; do stop_one "$n"; "start_$n" || rc=1; done ;;
  status)  for n in "${names[@]}"; do status_one "$n"; done ;;
  *) sed -n '2,17p' "$0" | sed 's/^# \{0,1\}//'; exit 2 ;;
esac
exit $rc
