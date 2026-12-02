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
  NOCTURNE_TEST_PG     if already set, used as is and no container is started
  TEST_GATE_LOG_DIR    where logs go (default ${TEMP:-/tmp}/nocturne-test-gate)
EOF
}

HEAVY_SLOTS=${HEAVY_SLOTS:-2}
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
# HEAVY_SLOTS machine-wide slots, ${TEMP:-/tmp}/heavy-test-slots/slot-1 .. slot-$HEAVY_SLOTS, shared
# with every script that sources lib/slots.sh (whose header describes them). Two builds of one
# worktree write the same outputs and fail on each other's locked files, so the runs in one worktree
# also take turns, on a slot of their own in its git directory.

# shellcheck source=lib/slots.sh
. "$(dirname "${BASH_SOURCE[0]}")/lib/slots.sh" || exit 2

mapfile -t SLOT_DIRS < <(for i in $(seq 1 "$HEAVY_SLOTS"); do echo "$SLOT_ROOT/slot-$i"; done)

show_slots() {
  local d
  for d in "${SLOT_DIRS[@]}"; do
    [ -d "$d" ] && { slot_show "${SLOT_DIRS[@]}"; return; }
  done
  echo "  all $HEAVY_SLOTS slots free" >&2
}

WORKTREE_LOCK="$(git -C "$REPO_ROOT" rev-parse --absolute-git-dir)/test-gate.lock"

# Takes this worktree's slot, then a machine-wide one, for command $1.
take_slots() {
  slot_take "the other run in this worktree, which builds the same outputs" "$1" "$WORKTREE_LOCK"
  slot_take "one of the $HEAVY_SLOTS machine-wide slots" "$1" "${SLOT_DIRS[@]}"
}

# Says which slots the last slot_release_all found lost.
report_lost() {
  local i
  for i in "${!SLOT_LOST_DIRS[@]}"; do
    if [ "${SLOT_LOST_DIRS[i]}" = "$WORKTREE_LOCK" ]; then
      say "this run lost its slot at ${SLOT_LOST_AT[i]}; another run shared it, so the build outputs may be mixed"
    else
      say "this run lost its slot at ${SLOT_LOST_AT[i]}; another run shared it"
    fi
  done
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
    # A count psql could not give is taken as "in use".
    case "$sessions" in
      '' | *[!0-9]*) sessions="an unknown number of" ;;
    esac
    if slot_any_live "${SLOT_DIRS[@]}" || [ "$sessions" != 0 ]; then
      say "refusing to remove $PG_CONTAINER while it may be in use ($sessions client sessions on it); slots:"
      show_slots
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
  take_slots "$description"
  say "$description"
  say "log: $(display_path "$LOG")"
  local started=$SECONDS status lost=0
  NO_COLOR=1 FORCE_COLOR=0 "$@" >>"$LOG" 2>&1
  status=$?
  slot_release_all || lost=1
  case "$kind" in
    dotnet | full-dotnet) summarize_dotnet "$LOG" ;;
    *) summarize_vitest "$LOG" "$JSON" ;;
  esac
  if [ "$status" -ne 0 ]; then
    say "FAILED (exit $status) in $((SECONDS - started))s; full output: $(display_path "$LOG")"
  elif [ "$lost" -eq 0 ]; then
    say "passed in $((SECONDS - started))s; log: $(display_path "$LOG")"
  else
    say "exit 0 in $((SECONDS - started))s; log: $(display_path "$LOG")"
  fi
  report_lost
  return "$status"
}

# A port the OS reports free, bound as vite binds the browser API; see vitest.browser.config.ts.
free_browser_port() {
  node -e 'const s = require("net").createServer(); s.listen(0, "localhost", () => { console.log(s.address().port); s.close(); })'
}
export -f free_browser_port

vitest_run() {
  local kind=$1 config=$2 browser=
  shift 2
  [ "$config" = vitest.browser.config.ts ] && browser=1
  JSON="$LOG_DIR/$(date +%Y%m%d-%H%M%S)-$(basename "$REPO_ROOT")-$kind-$$.json"
  mkdir -p "$LOG_DIR"
  rm -f "$JSON"
  # As CI: the workspace packages the app imports built, and .svelte-kit (its tsconfig) generated.
  run_logged "$kind" "vitest $config $*" \
    bash -c 'cd "$1" && browser=$2 && shift 2 && node tools/ensure-check-deps.mjs && pnpm exec svelte-kit sync \
      && if [ -n "$browser" ] && [ -z "${VITEST_BROWSER_API_PORT:-}" ]; then
        VITEST_BROWSER_API_PORT=$(free_browser_port) && export VITEST_BROWSER_API_PORT \
          || echo "test-gate: no free port for the browser API; vitest uses its default" >&2
      fi && exec pnpm exec vitest run "$@"' _ "$APP_DIR" "$browser" \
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
    slot_take "one of the $HEAVY_SLOTS machine-wide slots" "$*" "${SLOT_DIRS[@]}"
    "$@"
    status=$?
    slot_release_all || report_lost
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
    show_slots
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
