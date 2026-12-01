#!/usr/bin/env bash
# The one entry point for running tests locally. Many agents share one machine, so every run here
#   - holds one of HEAVY_SLOTS machine-wide slots while it builds and tests,
#   - uses one machine-wide Postgres container (nocturne-test-pg) instead of one per test process,
#   - writes the full output to a log file and prints only the summary and the failing tests.
# Run only the tests near your change. The full suites and e2e run in CI, beside the hostile review.
#
# The slots are a convention other scripts (issue-sweep's heavy-gate.sh) share; see "slots" below.
set -uo pipefail

usage() {
  cat <<'EOF'
usage: scripts/test-gate.sh <mode> [args]

Run only the tests near your change. The full suites and e2e run in CI.

  dotnet <project> <filter> [dotnet test args...]
        One test project, filtered (dotnet test --filter <filter>). <project> is a .csproj or its
        directory. Example:
          scripts/test-gate.sh dotnet tests/Integration/Nocturne.API.Tests "FullyQualifiedName~TempBasalCancelIntegrationTests"
  web <file>...
        The app's browser component tests (*.svelte.test.ts) in the given files. Paths may be
        relative to the current directory, the repository, or src/Web/packages/app.
  web-changed [<base>]
        The browser component tests related to what this branch changed since its merge base with
        <base> (default origin/main), uncommitted changes included.
  web-unit <file>...
        The app's node unit tests (*.test.ts, vitest.config.ts) in the given files.
  full-dotnet
        Every project under tests/Unit and tests/Integration. Usually leave this to CI.
  full-web
        The whole browser component suite. Usually leave this to CI.
  run <command> [args...]
        Any other heavy command, under a slot and with NOCTURNE_TEST_PG set; output is not captured.
  pg    Start or reuse the shared Postgres and print the NOCTURNE_TEST_PG line to export.
  stop [--force]
        Remove the shared Postgres container. Refused while a slot is held or a test process is
        connected to it, unless --force (every run's databases go with it).
  slots Show who holds the slots.

Environment:
  HEAVY_SLOTS=2        machine-wide slots
  STALE_MIN=45         minutes without a heartbeat after which a slot is broken even if its pid lives
  NOCTURNE_TEST_PG     if already set, used as is and no container is started
  TEST_GATE_LOG_DIR    where logs go (default ${TEMP:-/tmp}/nocturne-test-gate)
EOF
}

HEAVY_SLOTS=${HEAVY_SLOTS:-2}
STALE_MIN=${STALE_MIN:-45}
SLOT_ROOT="${TEMP:-/tmp}/heavy-test-slots"
LOG_DIR="${TEST_GATE_LOG_DIR:-${TEMP:-/tmp}/nocturne-test-gate}"

PG_CONTAINER=nocturne-test-pg
PG_IMAGE=postgres:17.6
PG_PORT=${NOCTURNE_TEST_PG_PORT:-55432}
PG_PASSWORD=shared-postgres-test-only

REPO_ROOT=$(cd "$(git -C "$(dirname "$0")" rev-parse --show-toplevel 2>/dev/null)" && pwd) || {
  echo "test-gate: not inside the repository" >&2
  exit 2
}
APP_DIR="$REPO_ROOT/src/Web/packages/app"
CALLER_DIR=$(pwd)

say() { echo "test-gate: $*" >&2; }

# A path the reader can open from Git Bash, PowerShell or an editor.
display_path() {
  if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else echo "$1"; fi
}

# --- slots -----------------------------------------------------------------------------------------
#
# HEAVY_SLOTS machine-wide slots, shared with every script that follows this convention:
#
#   ${TEMP:-/tmp}/heavy-test-slots/slot-1 .. slot-$HEAVY_SLOTS
#
# A slot is a directory, taken with mkdir (atomic). Inside it, `owner` holds one line of tab-separated
# key=value fields in this order, the command last (tabs in it are replaced by spaces):
#
#   pid=<holder pid>	started=<unix seconds>	cwd=<working directory>	cmd=<command>
#
# The pid is that of the script holding the slot, as `kill -0` from any Git Bash on the machine sees
# it. A slot is dead, and may be broken, when its holder's pid no longer runs; when it has no owner
# line a minute after it was made (its holder died between mkdir and the write); or, as a backstop
# against a reused pid, when nothing has touched it for STALE_MIN minutes. A holder touches its slot
# every minute while it runs. Breaking renames the slot away before removing it, so two waiters
# cannot both break it, and puts it back if the owner changed in between.

SLOT=""
SLOT_OWNER=""
HEARTBEAT_PID=""

slot_owner_line() {
  head -n 1 "$1/owner" 2>/dev/null
}

# The value of field $2 in owner line $1.
slot_owner_field() {
  printf '%s\n' "$1" | tr '\t' '\n' | sed -n "s/^$2=//p" | head -n 1
}

slot_describe() {
  local line=$1
  [ -n "$line" ] || { echo "(no owner line yet)"; return; }
  echo "pid $(slot_owner_field "$line" pid), since $(date -d "@$(slot_owner_field "$line" started)" '+%H:%M:%S' 2>/dev/null), in $(slot_owner_field "$line" cwd): $(slot_owner_field "$line" cmd)"
}

# Succeeds when slot $1, whose owner line was $2 when read, is dead.
slot_is_dead() {
  local d=$1 line=$2 pid
  if [ -z "$line" ]; then
    [ -n "$(find "$d" -maxdepth 0 -mmin +1 2>/dev/null)" ]
    return
  fi
  pid=$(slot_owner_field "$line" pid)
  if [ -n "$pid" ] && ! kill -0 "$pid" 2>/dev/null; then
    return 0
  fi
  [ -n "$(find "$d" -maxdepth 0 -mmin +"$STALE_MIN" 2>/dev/null)" ]
}

# Breaks slot $1 only if its owner line is still $2. Fails if another waiter broke it first.
slot_break() {
  local d=$1 judged=$2 grave="$1.broken.$$"
  rm -rf "$grave"
  mv "$d" "$grave" 2>/dev/null || return 1
  if [ "$(slot_owner_line "$grave")" != "$judged" ]; then
    # Taken again between the read and the rename: give it back. Should a new holder have made the
    # name meanwhile, two runs share a slot until one ends; removing it keeps no stray directory.
    mv "$grave" "$d" 2>/dev/null || rm -rf "$grave"
    return 1
  fi
  rm -rf "$grave"
}

slot_show() {
  local i d any=0
  for i in $(seq 1 "$HEAVY_SLOTS"); do
    d="$SLOT_ROOT/slot-$i"
    if [ -d "$d" ]; then
      any=1
      echo "  slot-$i: $(slot_describe "$(slot_owner_line "$d")")" >&2
    fi
  done
  [ "$any" -eq 1 ] || echo "  all $HEAVY_SLOTS slots free" >&2
}

# Succeeds when any slot is held by a live run.
slot_any_held() {
  local i d line
  for i in $(seq 1 "$HEAVY_SLOTS"); do
    d="$SLOT_ROOT/slot-$i"
    [ -d "$d" ] || continue
    line=$(slot_owner_line "$d")
    slot_is_dead "$d" "$line" || return 0
  done
  return 1
}

# Takes a slot for command $1, waiting as long as it takes.
slot_acquire() {
  local command=${1//$'\t'/ } i d line broke waited=0 last_report=-1
  mkdir -p "$SLOT_ROOT"
  SLOT_OWNER=$(printf 'pid=%s\tstarted=%s\tcwd=%s\tcmd=%s' "$$" "$(date +%s)" "$CALLER_DIR" "$command")
  while :; do
    broke=0
    for i in $(seq 1 "$HEAVY_SLOTS"); do
      d="$SLOT_ROOT/slot-$i"
      if mkdir "$d" 2>/dev/null; then
        printf '%s\n' "$SLOT_OWNER" > "$d/owner"
        SLOT=$d
        trap release_all EXIT
        trap 'exit 130' INT
        trap 'exit 143' TERM
        # touch -c: a slot broken under a live run must not come back as a file, which no mkdir
        # could take. Its own output goes nowhere, or its sleep would hold the caller's pipe open.
        ( while kill -0 $$ 2>/dev/null; do touch -c "$d" 2>/dev/null; sleep 60; done ) </dev/null >/dev/null 2>&1 &
        HEARTBEAT_PID=$!
        [ "$waited" -gt 0 ] && say "got slot-$i after ${waited}s"
        return 0
      fi
      line=$(slot_owner_line "$d")
      if slot_is_dead "$d" "$line" && slot_break "$d" "$line"; then
        say "broke slot-$i of a dead run: $(slot_describe "$line")"
        broke=1
      fi
    done
    [ "$broke" -eq 1 ] && continue
    if [ "$last_report" -lt 0 ] || [ $((waited - last_report)) -ge 60 ]; then
      say "all $HEAVY_SLOTS slots busy, waiting (${waited}s so far):"
      slot_show
      last_report=$waited
    fi
    sleep 5
    waited=$((waited + 5))
  done
}

slot_release() {
  [ -n "$HEARTBEAT_PID" ] && kill "$HEARTBEAT_PID" 2>/dev/null
  HEARTBEAT_PID=""
  # Only our own: a slot broken under us may have been taken again since.
  if [ -n "$SLOT" ] && [ "$(slot_owner_line "$SLOT")" = "$SLOT_OWNER" ]; then
    rm -rf "$SLOT"
  fi
  SLOT=""
}

# Two builds of one worktree write the same outputs and fail on each other's locked files, so runs
# in one worktree also take turns. Its holder's pid tells a live run from a dead one.
WORKTREE_LOCK=""

acquire_worktree_lock() {
  local lock holder pid reported=0
  lock="$(git -C "$REPO_ROOT" rev-parse --absolute-git-dir)/test-gate.lock"
  while ! mkdir "$lock" 2>/dev/null; do
    holder=$(cat "$lock/owner" 2>/dev/null)
    pid=${holder%% *}
    if [ -n "$pid" ] && ! kill -0 "$pid" 2>/dev/null; then
      say "breaking the lock of a dead run in this worktree: ${holder#* }"
      rm -rf "$lock"
      continue
    fi
    if [ "$reported" -eq 0 ]; then
      say "another run in this worktree builds the same outputs; waiting for it: ${holder#* }"
      reported=1
    fi
    sleep 3
  done
  echo "$$ $1" > "$lock/owner"
  WORKTREE_LOCK=$lock
  trap release_all EXIT
  trap 'exit 130' INT
  trap 'exit 143' TERM
}

release_all() {
  slot_release
  [ -n "$WORKTREE_LOCK" ] && rm -rf "$WORKTREE_LOCK"
  WORKTREE_LOCK=""
}

# --- shared Postgres -------------------------------------------------------------------------------

pg_connection_string() {
  echo "Host=127.0.0.1;Port=$PG_PORT;Username=postgres;Password=$PG_PASSWORD"
}

# Says that the shared server is unavailable ($1) and what the tests do instead.
pg_unavailable() {
  if docker info >/dev/null 2>&1; then
    say "$1: NOCTURNE_TEST_PG stays unset, so each test process that needs Postgres starts its own container"
  else
    say "$1: NOCTURNE_TEST_PG stays unset, and with Docker down the tests that need Postgres fail"
  fi
}

# MSYS_NO_PATHCONV: Git Bash would otherwise rewrite container paths as Windows ones.
pg_docker() {
  MSYS_NO_PATHCONV=1 docker "$@"
}

# The host port the existing container publishes, whatever NOCTURNE_TEST_PG_PORT says now.
pg_published_port() {
  pg_docker port "$PG_CONTAINER" 5432/tcp 2>/dev/null | sed -n 's/.*:\([0-9][0-9]*\)$/\1/p' | head -n 1
}

ensure_pg() {
  # VSTest kills a test host 100 ms after asking it to close by default, before SharedPostgres has
  # dropped the process's databases (the next process would drop them, but only then).
  export VSTEST_TESTHOST_SHUTDOWN_TIMEOUT=${VSTEST_TESTHOST_SHUTDOWN_TIMEOUT:-15000}
  if [ -n "${NOCTURNE_TEST_PG:-}" ]; then
    return 0
  fi
  if ! docker info >/dev/null 2>&1; then
    pg_unavailable "Docker is not running"
    return 1
  fi

  local state port
  state=$(pg_docker inspect -f '{{.State.Running}} {{.Config.Image}}' "$PG_CONTAINER" 2>/dev/null)
  if [ -z "$state" ]; then
    say "starting $PG_CONTAINER ($PG_IMAGE on 127.0.0.1:$PG_PORT)"
    # Durability off on a tmpfs data directory, as SharedPostgres's own container; a large connection
    # ceiling, since every test process on the machine keeps pools here.
    if ! pg_docker run -d --name "$PG_CONTAINER" \
        --label nocturne.test-pg=1 \
        --restart unless-stopped \
        -p "127.0.0.1:$PG_PORT:5432" \
        -e POSTGRES_PASSWORD="$PG_PASSWORD" \
        --tmpfs /var/lib/postgresql/data \
        --shm-size 1g \
        "$PG_IMAGE" \
        -c fsync=off -c synchronous_commit=off -c full_page_writes=off \
        -c shared_buffers=256MB -c max_connections=1000 -c jit=off >/dev/null 2>&1; then
      # Another run may have created it a moment ago.
      pg_docker inspect "$PG_CONTAINER" >/dev/null 2>&1 || { pg_unavailable "could not start $PG_CONTAINER"; return 1; }
    fi
  elif [ "${state%% *}" != "true" ]; then
    say "starting the stopped $PG_CONTAINER"
    pg_docker start "$PG_CONTAINER" >/dev/null || { pg_unavailable "could not start the stopped $PG_CONTAINER"; return 1; }
  elif [ "${state#* }" != "$PG_IMAGE" ]; then
    say "$PG_CONTAINER runs ${state#* }, not $PG_IMAGE; run 'scripts/test-gate.sh stop' when no tests are running to replace it"
  fi

  port=$(pg_published_port)
  if [ -z "$port" ]; then
    pg_unavailable "$PG_CONTAINER publishes no port for 5432"
    return 1
  fi
  if [ "$port" != "$PG_PORT" ]; then
    say "$PG_CONTAINER listens on 127.0.0.1:$port, not $PG_PORT; using $port"
  fi
  PG_PORT=$port

  local tries=0
  until pg_docker exec "$PG_CONTAINER" pg_isready -q -h 127.0.0.1 -U postgres >/dev/null 2>&1; do
    tries=$((tries + 1))
    if [ "$tries" -ge 60 ]; then
      pg_unavailable "$PG_CONTAINER did not become ready in 60s"
      return 1
    fi
    sleep 1
  done
  NOCTURNE_TEST_PG=$(pg_connection_string)
  export NOCTURNE_TEST_PG
}

# Client sessions on the shared server other than this query's own: every test process using it holds
# at least its lease connection open.
pg_client_sessions() {
  pg_docker exec "$PG_CONTAINER" psql -U postgres -Atc \
    "SELECT count(*) FROM pg_stat_activity WHERE backend_type = 'client backend' AND pid <> pg_backend_pid()" 2>/dev/null
}

pg_stop() {
  local force=$1 sessions
  if ! pg_docker inspect "$PG_CONTAINER" >/dev/null 2>&1; then
    say "$PG_CONTAINER is not running"
    return 0
  fi
  if [ "$force" != "--force" ]; then
    sessions=$(pg_client_sessions)
    if slot_any_held || [ "${sessions:-0}" -gt 0 ]; then
      say "refusing to remove $PG_CONTAINER while it may be in use (${sessions:-0} client sessions on it); slots:"
      slot_show
      say "scripts/test-gate.sh stop --force removes it anyway, with every run's databases"
      return 1
    fi
  fi
  pg_docker rm -f "$PG_CONTAINER" >/dev/null && say "removed $PG_CONTAINER"
}

# --- runs ------------------------------------------------------------------------------------------

new_log() {
  mkdir -p "$LOG_DIR"
  LOG="$LOG_DIR/$(date +%Y%m%d-%H%M%S)-$(basename "$REPO_ROOT")-$1-$$.log"
  : > "$LOG"
}

# Resolves a path given relative to the caller, the repository or the app package.
resolve_path() {
  local p=$1 base
  for base in "$CALLER_DIR" "$REPO_ROOT" "$APP_DIR"; do
    case "$p" in
      /* | [A-Za-z]:*) [ -e "$p" ] && { realpath "$p"; return 0; } ;;
      *) [ -e "$base/$p" ] && { realpath "$base/$p"; return 0; } ;;
    esac
  done
  return 1
}

summarize_dotnet() {
  local log=$1
  # Build errors, deduplicated (MSBuild repeats each one in its summary).
  grep -E ': error [A-Z]*[0-9]* ?:' "$log" | sed -E 's/ \[[^]]*\.csproj\]$//' | sort -u | head -n 30
  # Each failing test, with the first line of its message.
  awk '
    /^[[:space:]]+Failed [^!]/ { name = $0; sub(/^[[:space:]]+Failed /, "", name); sub(/ \[[^]]*\]$/, "", name); want = 1; next }
    want && /Error Message:/ { getline msg; gsub(/^[[:space:]]+/, "", msg); print "FAIL " name " :: " msg; want = 0; next }
    want && /^[[:space:]]+(Passed|Failed|Skipped) / { print "FAIL " name; want = 0 }
    END { if (want) print "FAIL " name }
  ' "$log" | head -n 50
  grep -E '^(Passed|Failed|Skipped)! +-|No test matches the given testcase filter|Test Run Aborted|The active test run was aborted|Build FAILED' "$log" | sort -u
}

summarize_vitest() {
  local log=$1 json=$2
  if [ ! -s "$json" ]; then
    say "vitest wrote no results; the end of the log:"
    tail -n 25 "$log" | sed -E 's/\x1b\[[0-9;]*m//g'
    return
  fi
  (cd "$APP_DIR" && node -e '
    const fs = require("fs"), path = require("path");
    const r = JSON.parse(fs.readFileSync(process.argv[1], "utf8"));
    const first = (s) => String(s ?? "").split("\n").find((l) => l.trim()) ?? "";
    let failingFiles = 0;
    for (const f of r.testResults) {
      const file = path.relative(process.cwd(), f.name).split(path.sep).join("/");
      const failed = f.assertionResults.filter((a) => a.status === "failed");
      if (f.status === "failed") failingFiles++;
      for (const a of failed) console.log(`FAIL ${file} > ${a.fullName} :: ${first(a.failureMessages[0])}`);
      if (f.status === "failed" && failed.length === 0) console.log(`FAIL ${file} (the file failed: ${first(f.message)})`);
    }
    const skipped = r.numPendingTests + (r.numTodoTests ?? 0);
    console.log(`Tests: ${r.numPassedTests} passed, ${r.numFailedTests} failed, ${skipped} skipped, ${r.numTotalTests} total; files: ${r.testResults.length - failingFiles} passed, ${failingFiles} failed`);
  ' "$(display_path "$json")")
  grep -E 'Unhandled (Errors|Rejection)|No test files found' "$log" | sort -u
}

# Runs "$@" under a slot with its output in the log, then prints the summary.
run_logged() {
  local kind=$1 description=$2
  shift 2
  new_log "$kind"
  acquire_worktree_lock "$description"
  slot_acquire "$description"
  say "$description"
  say "log: $(display_path "$LOG")"
  local started=$SECONDS status
  NO_COLOR=1 FORCE_COLOR=0 "$@" >>"$LOG" 2>&1
  status=$?
  release_all
  case "$kind" in
    dotnet | full-dotnet) summarize_dotnet "$LOG" ;;
    *) summarize_vitest "$LOG" "$JSON" ;;
  esac
  if [ "$status" -eq 0 ]; then
    say "passed in $((SECONDS - started))s; log: $(display_path "$LOG")"
  else
    say "FAILED (exit $status) in $((SECONDS - started))s; full output: $(display_path "$LOG")"
  fi
  return "$status"
}

vitest_run() {
  local kind=$1 config=$2
  shift 2
  JSON="$LOG_DIR/$(date +%Y%m%d-%H%M%S)-$(basename "$REPO_ROOT")-$kind-$$.json"
  mkdir -p "$LOG_DIR"
  rm -f "$JSON"
  # As CI: the workspace packages the app imports built, and .svelte-kit (its tsconfig) generated.
  run_logged "$kind" "vitest $config $*" \
    bash -c 'cd "$1" && shift && node tools/ensure-check-deps.mjs && pnpm exec svelte-kit sync && exec pnpm exec vitest run "$@"' _ "$APP_DIR" \
      --config "$config" --reporter=default --reporter=json --outputFile.json="$(display_path "$JSON")" "$@"
}

# Test file arguments, made relative to the app package so vitest's filters match them.
app_relative_files() {
  local f resolved
  for f in "$@"; do
    if resolved=$(resolve_path "$f"); then
      realpath --relative-to="$APP_DIR" "$resolved"
    else
      echo "$f"
    fi
  done
}

mode=${1:-}
[ $# -gt 0 ] && shift

# One brace group, parsed whole before it runs and ending in exit: bash reads a script as it goes,
# so a run would otherwise trip over an edit made to this file while it waits for a slot.
{
case "$mode" in
  dotnet)
    if [ $# -lt 2 ]; then
      say "dotnet needs a project and a filter; to run all of a project, leave it to CI"
      usage >&2
      exit 2
    fi
    project=$(resolve_path "$1") || { say "no such project: $1"; exit 2; }
    filter=$2
    shift 2
    ensure_pg
    run_logged dotnet "dotnet test $(realpath --relative-to="$REPO_ROOT" "$project") --filter \"$filter\"" \
      dotnet test "$(display_path "$project")" --filter "$filter" -p:GenerateNSwagClient=false "$@"
    ;;
  full-dotnet)
    say "full backend suite: usually leave this to CI"
    ensure_pg
    # The unit and integration projects, as CI runs them: nocturne.sln also carries the benchmarks
    # and the Windows-only Desktop and Widget projects.
    sln_dir="$LOG_DIR/full-dotnet-$$"
    rm -rf "$sln_dir"
    (cd "$REPO_ROOT" && dotnet new sln -n full -o "$(display_path "$sln_dir")" --format slnx >/dev/null \
      && dotnet sln "$(display_path "$sln_dir/full.slnx")" add --include-references false \
        tests/Unit/*/*.csproj tests/Integration/*/*.csproj >/dev/null) || { say "could not assemble the test solution"; exit 1; }
    run_logged full-dotnet "dotnet test tests/Unit + tests/Integration (full backend suite)" \
      dotnet test "$(display_path "$sln_dir/full.slnx")" -p:GenerateNSwagClient=false "$@"
    status=$?
    rm -rf "$sln_dir"
    exit "$status"
    ;;
  web)
    [ $# -ge 1 ] || { say "web needs at least one test file"; exit 2; }
    mapfile -t files < <(app_relative_files "$@")
    vitest_run web vitest.browser.config.ts "${files[@]}"
    ;;
  web-changed)
    base=${1:-origin/main}
    since=$(git -C "$REPO_ROOT" merge-base HEAD "$base") || { say "no merge base with $base"; exit 2; }
    vitest_run web-changed vitest.browser.config.ts --changed "$since" --passWithNoTests
    ;;
  web-unit)
    [ $# -ge 1 ] || { say "web-unit needs at least one test file"; exit 2; }
    mapfile -t files < <(app_relative_files "$@")
    vitest_run web-unit vitest.config.ts "${files[@]}"
    ;;
  full-web)
    say "full browser suite: usually leave this to CI"
    vitest_run full-web vitest.browser.config.ts
    ;;
  run)
    [ $# -ge 1 ] || { usage >&2; exit 2; }
    ensure_pg
    slot_acquire "$*"
    "$@"
    status=$?
    release_all
    exit "$status"
    ;;
  pg)
    ensure_pg || exit 1
    echo "export NOCTURNE_TEST_PG='$NOCTURNE_TEST_PG'"
    ;;
  stop)
    pg_stop "${1:-}"
    ;;
  slots)
    slot_show
    ;;
  -h | --help | help | "")
    usage
    ;;
  *)
    say "unknown mode: $mode"
    usage >&2
    exit 2
    ;;
esac
exit
}
