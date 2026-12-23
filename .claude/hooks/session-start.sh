#!/usr/bin/env bash
# Starts scripts/setup.sh in the background of a Claude Code cloud session. It always exits 0 and does
# not wait: a failed or slow setup must not hold up the session. Anywhere else it does nothing.
[ "${CLAUDE_CODE_REMOTE:-}" = true ] || exit 0

root=${CLAUDE_PROJECT_DIR:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)}
tools=${NOCTURNE_TOOLS:-/opt/nocturne-dev}
log=${TMPDIR:-/tmp}/nocturne-setup.log

if [ -n "${CLAUDE_ENV_FILE:-}" ]; then
  cat >>"$CLAUDE_ENV_FILE" <<ENV
case ":\$PATH:" in *":$tools/bin:"*) ;; *) export PATH="$tools/bin:\$PATH" ;; esac
export DOTNET_ROOT="$tools/dotnet" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
ENV
fi

# A cleared or compacted session is on the machine it started on.
grep -qE '"source": *"(clear|compact)"' && exit 0

setsid nohup "$root/scripts/setup.sh" >>"$log" 2>&1 </dev/null &

cat <<TEXT
scripts/setup.sh now runs in the background and makes this machine ready to build and test: Docker, .NET, Node, pnpm, Aspire, Vale, the web packages, Chromium, the alerts library and the API build with the generated web client. On a new machine that takes several minutes. Reading and editing files is safe meanwhile. Before the first build, test or branch switch run scripts/setup.sh yourself: it waits for the run in progress, then takes seconds and names each step that failed. The test modes of scripts/test-gate.sh wait for it by themselves. Log: $log
TEXT
exit 0
