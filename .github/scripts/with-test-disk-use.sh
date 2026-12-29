#!/usr/bin/env bash
# Runs a command that starts test Postgres containers, and prints how full the disk of each one was at
# its fullest. That disk is memory (SharedPostgres), and the container is gone when the command ends, so
# it is read while the command runs. The exit status is the command's own.
#
#   with-test-disk-use.sh <command> [args...]
set -uo pipefail

data=/var/lib/postgresql/data
warn_percent=60
samples=$(mktemp)

watch_disks() {
  local id image
  while true; do
    while read -r id image; do
      case "$image" in
        postgres:*)
          docker exec "$id" df -Pm "$data" 2>/dev/null </dev/null \
            | awk -v id="$id" 'NR == 2 { print id, $3, $2 }' >> "$samples"
          ;;
      esac
    done < <(docker ps --format '{{.ID}} {{.Image}}' 2>/dev/null)
    sleep 2
  done
}

watch_disks &
watcher=$!
trap 'kill "$watcher" 2>/dev/null; rm -f "$samples"' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
"$@"
status=$?
kill "$watcher" 2>/dev/null
wait "$watcher" 2>/dev/null

if [ -s "$samples" ]; then
  sort -k1,1 -k2,2nr "$samples" | awk -v warn="$warn_percent" '
    $1 != last {
      last = $1
      line = sprintf("Test Postgres %s: %d of %d MB of its disk used at its fullest (%d%%)", $1, $2, $3, $2 * 100 / $3)
      print ($2 * 100 >= warn * $3 ? "::warning title=Test disk::" : "") line
    }'
else
  echo "No test Postgres container was seen, so its disk use is not known."
fi
exit "$status"
