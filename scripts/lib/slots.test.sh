#!/usr/bin/env bash
# Tests for slots.sh, on a private slot root: bash scripts/lib/slots.test.sh
set -uo pipefail

LIB="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/slots.sh"
ROOT=$(mktemp -d)
trap 'rm -rf "$ROOT"' EXIT
# shellcheck source=slots.sh
. "$LIB"
unset SLOT_HELD_BY
SLOT_POLL_SEC=0.1

failures=0
check() {
  local name=$1
  shift
  if "$@"; then
    echo "ok   $name"
  else
    echo "FAIL $name"
    failures=$((failures + 1))
  fi
}

# Runs a script in a fresh bash that has sourced the library, with fast polling and a short watch.
in_bash() {
  bash -c ". \"\$1\"; SLOT_POLL_SEC=0.1; SLOT_REPORT_SEC=3600; SLOT_WATCH_SEC=1; $1" _ "$LIB"
}

owner_of() {
  slot_read_owner "$1"
  printf '%s' "$SLOT_OWNER"
}

# Makes slot $1 with owner line $2 ("" for none), last touched $3 seconds ago.
make_slot() {
  mkdir -p "$1"
  [ -n "$2" ] && printf '%s\n' "$2" > "$1/owner"
  touch -d "@$(($(date +%s) - $3))" "$1"
}

# A line in the owner format for pid $1 in runtime $2.
line_for() {
  printf 'pid=%s\trt=%s\tstarted=%s\tcwd=/x\tcmd=%s' "$1" "$2" "$(date +%s)" "${3:-test}"
}

dead_pid() {
  bash -c 'exit 0' &
  local pid=$!
  wait "$pid"
  echo "$pid"
}

only_owner_in() {
  [ "$(ls -A "$1")" = "owner" ]
}

# (a) A breaker that judged A dead finds C holding the slot again: it gives C's line back, nothing
# nests, and C is the one owner.
d="$ROOT/a/slot-1"
mkdir -p "$ROOT/a"
line_a=$(line_for "$(dead_pid)" "$SLOT_RT" a)
line_c=$(line_for $$ "$SLOT_RT" c)
make_slot "$d" "$line_c" 0
! slot_break "$d" "$line_a"
check "(a) a break of a slot taken again fails" test $? -eq 0
check "(a) the new holder keeps its owner line" test "$(owner_of "$d")" = "$line_c"
check "(a) nothing nests in the slot" only_owner_in "$d"

# (a) A breaker of a slot with no owner line holds it once its placeholder is written. A run that
# made the directory meanwhile (after another breaker removed the slot) tries to write its owner line
# at each step of the break: it never gets the slot.
d="$ROOT/a2/slot-1"
mkdir -p "$d"
line_t=$(line_for $$ "$SLOT_RT" t)
t_tries() {
  [ -d "$d" ] && slot_create "$d/owner" "$line_t" && touch "$ROOT/a2-t-held"
  return 0
}
mv() {
  command mv "$@"
  local status=$?
  t_tries
  return "$status"
}
rm() {
  t_tries
  command rm "$@"
}
slot_break "$d" ""
check "(a) a break of a slot with no owner line succeeds" test $? -eq 0
unset -f mv rm
check "(a) a run that made the dir during the break never holds it" test ! -e "$ROOT/a2-t-held"
check "(a) the slot is gone" test ! -e "$d"

# (a) Many runs race for one slot whose holder is dead, each holding it a moment: never two at once.
race="$ROOT/race/slot-1"
make_slot "$race" "$(line_for "$(dead_pid)" "$SLOT_RT" dead)" 400
for i in 1 2 3 4 5 6; do
  in_bash "
    slot_take race run-$i '$race' 2>>'$ROOT/race/log'
    mkdir '$ROOT/race/inside' || echo run-$i >> '$ROOT/race/overlaps'
    sleep 0.3
    rmdir '$ROOT/race/inside'
    slot_release_all
    echo run-$i >> '$ROOT/race/done'
  " &
done
wait
check "(a) racing runs never hold the slot together" test ! -e "$ROOT/race/overlaps"
check "(a) every racing run got the slot" test "$(wc -l < "$ROOT/race/done" 2>/dev/null)" -eq 6
check "(a) the slot is free after the race" test ! -e "$race"

# (b) A pid kill -0 cannot see, with a fresh heartbeat: alive.
other=$(line_for "$(dead_pid)" "C:/msys64/" other-runtime)
make_slot "$ROOT/b1" "$other" 0
! slot_is_dead "$ROOT/b1" "$other"
check "(b) another runtime's holder with a fresh heartbeat is alive" test $? -eq 0
make_slot "$ROOT/b2" "$other" 150
! slot_is_dead "$ROOT/b2" "$other"
check "(b) another runtime's pid does not shorten the wait" test $? -eq 0
mine_dead=$(line_for "$(dead_pid)" "$SLOT_RT" mine)
make_slot "$ROOT/b3" "$mine_dead" 60
! slot_is_dead "$ROOT/b3" "$mine_dead"
check "(b) a dead pid of this runtime with a fresh heartbeat is alive" test $? -eq 0
make_slot "$ROOT/b4" "$mine_dead" 150
check "(b) a dead pid of this runtime shortens the wait" slot_is_dead "$ROOT/b4" "$mine_dead"
make_slot "$ROOT/b5" "" 0
! slot_is_dead "$ROOT/b5" ""
check "(b) a fresh slot with no owner line is alive" test $? -eq 0

# (c) A stale heartbeat with a live pid: dead, and taken.
live=$(line_for $$ "$SLOT_RT" stale)
make_slot "$ROOT/c/slot-1" "$live" 200
check "(c) a stale heartbeat is dead whatever its pid" slot_is_dead "$ROOT/c/slot-1" "$live"
in_bash "slot_take c taker '$ROOT/c/slot-1' 2>'$ROOT/c/log'; slot_read_owner '$ROOT/c/slot-1'; echo \"\$SLOT_OWNER\" > '$ROOT/c/owner'"
check "(c) the stale slot is broken and taken" grep -q "cmd=taker" "$ROOT/c/owner"
check "(c) the break is reported" grep -q "broke slot-1 of a dead run" "$ROOT/c/log"
make_slot "$ROOT/c/slot-2" "" 200
in_bash "slot_take c taker '$ROOT/c/slot-2' 2>/dev/null; slot_read_owner '$ROOT/c/slot-2'; echo \"\$SLOT_OWNER\" > '$ROOT/c/owner2'"
check "(c) a stale slot with no owner line is broken and taken" grep -q "cmd=taker" "$ROOT/c/owner2"

# (e) A waiter breaks a dead slot only once it has watched it keep one mtime for SLOT_WATCH_SEC.
make_slot "$ROOT/e2/slot-1" "$(line_for "$(dead_pid)" "$SLOT_RT" dead)" 400
t0=$(date +%s.%N)
in_bash "SLOT_WATCH_SEC=3; slot_take e taker '$ROOT/e2/slot-1' 2>/dev/null; date +%s.%N > '$ROOT/e2/got'"
check "(e) a dead slot is broken only after the watch" awk -v a="$t0" -v b="$(cat "$ROOT/e2/got")" 'BEGIN { exit !(b - a >= 2) }'

# (e) A gap between polls longer than SLOT_WATCH_GAP_SEC (the machine slept or stalled) restarts the
# watch, so the holder's next heartbeat can come first.
dead_line=$(line_for "$(dead_pid)" "$SLOT_RT" dead)
make_slot "$ROOT/e3/slot-1" "$dead_line" 400
in_bash "SLOT_WATCH_GAP_SEC=-1; echo \$BASHPID > '$ROOT/e3-pid'; slot_take e taker '$ROOT/e3/slot-1'" 2>/dev/null &
waiter=$!
sleep 3
kill "$(cat "$ROOT/e3-pid")"
wait "$waiter" 2>/dev/null
check "(e) a poll gap restarts the watch" test "$(owner_of "$ROOT/e3/slot-1")" = "$dead_line"

# (d) The worktree lock: one slot, taken in turn; a dead holder's lock in the old format is broken.
lock="$ROOT/d/gitdir/test-gate.lock"
in_bash "slot_take wt first '$lock'; date +%s.%N > '$ROOT/d/first-got'; sleep 1; date +%s.%N > '$ROOT/d/first-done'; slot_release_all" &
while [ ! -e "$ROOT/d/first-got" ]; do sleep 0.05; done
in_bash "slot_take wt second '$lock' 2>'$ROOT/d/log'; date +%s.%N > '$ROOT/d/second-got'; slot_release_all"
wait
check "(d) the second run waits for the first" awk -v a="$(cat "$ROOT/d/first-done")" -v b="$(cat "$ROOT/d/second-got")" 'BEGIN { exit !(b >= a) }'
check "(d) the waiting run says what it waits for" grep -q "waiting for wt" "$ROOT/d/log"
make_slot "$lock" "12345 dotnet test" 200
in_bash "slot_take wt third '$lock' 2>/dev/null; slot_read_owner '$lock'; echo \"\$SLOT_OWNER\" > '$ROOT/d/owner'; slot_release_all"
check "(d) an old-format lock of a dead run is broken" grep -q "cmd=third" "$ROOT/d/owner"
check "(d) release frees the lock" test ! -e "$lock"

# A holder releases on exit, and its heartbeat keeps neither the slot nor the caller's pipe.
started=$SECONDS
out=$(in_bash "SLOT_HEARTBEAT_SEC=60; slot_take e exit '$ROOT/e/slot-1'; test -e '$ROOT/e/slot-1/owner' && echo held" 2>&1)
check "a holder holds its slot" test "$out" = "held"
check "exit releases the slot" test ! -e "$ROOT/e/slot-1"
# Well under the heartbeat's 60 s sleep; an uncontended take and exit take up to 12 s on Git Bash.
check "the heartbeat does not hold the caller's pipe" test $((SECONDS - started)) -lt 40

# The owner line names the holder's pid, and the heartbeat stops when the holder is killed.
in_bash "SLOT_HEARTBEAT_SEC=1; echo \$BASHPID > '$ROOT/g-pid'; slot_take g killed '$ROOT/g/slot-1'; touch '$ROOT/g-got'; while :; do sleep 0.2; done" 2>/dev/null &
while [ ! -e "$ROOT/g-got" ]; do sleep 0.05; done
holder=$(cat "$ROOT/g-pid")
slot_parse "$(owner_of "$ROOT/g/slot-1")"
check "the owner line names the holder's pid" test "${SLOT_F[pid]:-}" = "$holder"
kill -9 "$holder"
wait 2>/dev/null
sleep 3
before=$(stat -c %Y "$ROOT/g/slot-1")
sleep 3
check "a killed holder's heartbeat stops" test "$(stat -c %Y "$ROOT/g/slot-1")" = "$before"

# A holder whose owner line changes under it says so, and its release leaves the slot alone.
in_bash "SLOT_HEARTBEAT_SEC=1; slot_take f lost '$ROOT/f/slot-1'; touch '$ROOT/f/got'; while [ ! -e '$ROOT/f/release' ]; do sleep 0.1; done; slot_release_all; echo \$? > '$ROOT/f/status'; echo \"\${SLOT_LOST_AT[0]:-}\" > '$ROOT/f/at'; [ -e '$ROOT/f/slot-1.lost.'* ] || echo gone > '$ROOT/f/mark'" 2>"$ROOT/f.log" &
while [ ! -e "$ROOT/f/got" ]; do sleep 0.05; done
intruder=$(line_for $$ "$SLOT_RT" intruder)
printf '%s\n' "$intruder" > "$ROOT/f/slot-1/owner"
for _ in $(seq 1 200); do
  grep -q "while holding it" "$ROOT/f.log" && break
  sleep 0.1
done
touch "$ROOT/f/release"
wait
check "a changed owner line is reported while held" grep -q "LOST .*while holding it" "$ROOT/f.log"
check "release reports the lost slot" grep -q "LOST .*before release" "$ROOT/f.log"
check "release fails for a lost slot" test "$(cat "$ROOT/f/status")" = 1
check "release says when the slot was lost" grep -Eq '^[0-9]{2}:[0-9]{2}$' "$ROOT/f/at"
check "release clears the heartbeat's marker" test -e "$ROOT/f/mark"
check "release leaves another's slot alone" test "$(owner_of "$ROOT/f/slot-1")" = "$intruder"

# A command run inside a held slot is nested: its take refuses at once, with a message and its own
# status, instead of waiting for the slot its parent holds.
in_bash "set -u; slot_take n outer '$ROOT/n/slot-1'; touch '$ROOT/n-got'; bash -c '. \"\$1\"; slot_take n inner \"\$2\" 2>\"\$3\"; echo \$? > \"\$4\"' _ '$LIB' '$ROOT/n/slot-2' '$ROOT/n.log' '$ROOT/n.status'; slot_release_all"
check "a take inside a held slot refuses with its own status" test "$(cat "$ROOT/n.status")" = "${SLOT_NESTED_STATUS-unset}"
check "the refusal names the slot and its holder" grep -Eq "already inside a heavy slot \(.*/n/slot-1, held by pid [0-9]+\)" "$ROOT/n.log"
check "the refused take makes no slot" test ! -e "$ROOT/n/slot-2"
check "the holder released its slot" test ! -e "$ROOT/n/slot-1"

# An inherited holder that is gone, or whose slot now has another owner, does not refuse.
out=$(SLOT_HELD_BY="$(dead_pid) $ROOT/s/slot-1" in_bash "set -u; slot_take s gone '$ROOT/s/slot-2'; echo \$?; slot_release_all" 2>&1)
check "an inherited slot that is gone does not refuse" test "$out" = 0
make_slot "$ROOT/s/slot-3" "$(line_for 1 "$SLOT_RT" other)" 0
out=$(SLOT_HELD_BY="$(dead_pid) $ROOT/s/slot-3" in_bash "set -u; slot_take s reused '$ROOT/s/slot-4'; echo \$?; slot_release_all" 2>&1)
check "an inherited slot with another owner does not refuse" test "$out" = 0

# Release clears the variable, so the same shell can take again, and a holder's second take
# (the worktree lock, then a machine slot) is not nested.
out=$(in_bash "set -u; slot_take r one '$ROOT/r/slot-1'; slot_take r two '$ROOT/r/slot-2'; echo \$?; slot_release_all; echo \"[\${SLOT_HELD_BY:-}]\"; slot_take r three '$ROOT/r/slot-3'; echo \$?; slot_release_all" 2>&1)
check "a holder takes a second slot, and a third after release" test "$out" = "$(printf '0\n[]\n0')"

if [ "$failures" -gt 0 ]; then
  echo "$failures failed"
  exit 1
fi
echo "all passed"
