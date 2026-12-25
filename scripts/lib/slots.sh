# shellcheck shell=bash
# slots.sh v3
#
# Machine-wide slots: directories that the runs on one machine take in turn, so heavy work does not
# all run at once. Two scripts source this file: nocturne's scripts/test-gate.sh (as
# scripts/lib/slots.sh) and the issue-sweep skill's heavy-gate.sh. The two copies are
# byte-identical, and the version line above tells them apart: change one, bump it, copy it over the
# other. Needs bash 4.2 or later.
#
# A slot is a directory, taken with mkdir. Its holder then creates `owner` in it, exclusively, with
# one line of tab-separated key=value fields, the command last:
#
#   pid=<holder pid>	rt=<runtime>	started=<unix seconds>	cwd=<working directory>	cmd=<command>
#
# rt names the process table the pid belongs to: the Git for Windows, MSYS2 or Cygwin install the
# shell runs from, or the Linux pid namespace. Several of those on one machine share TEMP, but each
# sees only its own pids.
#
# The holder touches its slot every SLOT_HEARTBEAT_SEC seconds and checks that the owner line is still
# its own. A slot is dead once it has gone SLOT_DEAD_SEC without a touch, whatever its pid. A pid can
# only shorten that wait, to SLOT_DEAD_PID_SEC, and only when the holder ran in this runtime and its
# pid no longer runs: kill -0 cannot see a pid of another runtime, and a pid may be reused. A waiter
# breaks a dead slot only after it has itself watched the slot keep one mtime for SLOT_WATCH_SEC,
# polling with no gap over SLOT_WATCH_GAP_SEC: after a machine sleeps, or stalls, every slot looks
# old until its holder's next heartbeat, which comes within SLOT_HEARTBEAT_SEC.
#
# Breaking is a compare-and-swap on the owner file. The directory stays, so no one can take its name
# while a break is under way. The breaker renames `owner` aside (only one of two breakers can), and
# removes the slot only if the line it moved is the one it judged dead; otherwise it links the line
# back, which fails rather than overwrite an owner made meanwhile. A slot with no owner line (its
# holder died between mkdir and the write) is the breaker's once it creates a placeholder owner line
# there, which fails if any owner exists; it then removes the slot.
#
# A holder that finds its owner line changed says so and keeps running. slot_release_all then fails
# and lists the slots lost in SLOT_LOST_DIRS, with the time each was lost (HH:MM) in SLOT_LOST_AT.
#
# The first slot_take adds slot_release_all to the shell's EXIT trap, before any EXIT trap already
# set, and sets INT and TERM traps that exit, unless the shell has its own. An EXIT trap set after
# that replaces it, and should call slot_release_all itself.
#
# A run that holds a slot exports SLOT_HELD_BY as "<pid> <slot dir>", so a command it starts sees
# that it already runs inside a slot. slot_take in such a child does not wait, since the holder would
# never release for it: it says so and returns SLOT_NESTED_STATUS (75). The variable counts only
# while the named slot's owner line still has that pid; a stale one is ignored, and release clears it.
#
# Use:
#   slot_take <what> <command> <dir>...   waits until it holds one of the dirs (SLOT_TAKEN names it);
#                                         returns SLOT_NESTED_STATUS inside another run's slot
#   slot_release_all                      releases every slot this shell holds (also run on exit)
#   slot_show <dir>...                    prints the holder of each taken dir
#   slot_any_live <dir>...                succeeds when a live run holds one of the dirs

if [ -z "${BASHPID:-}" ] || ! printf -v SLOT_NOW '%(%s)T' -1 2>/dev/null; then
  echo "slots.sh needs bash 4.2 or later" >&2
  return 1
fi

SLOT_HEARTBEAT_SEC=60
SLOT_DEAD_SEC=180
SLOT_DEAD_PID_SEC=120
SLOT_WATCH_SEC=$((SLOT_HEARTBEAT_SEC + 15))
SLOT_WATCH_GAP_SEC=30
SLOT_POLL_SEC=5
SLOT_REPORT_SEC=60
SLOT_NESTED_STATUS=75

SLOT_TAKEN=""
SLOT_LINE=""
SLOT_OWNER=""
SLOT_M=""
SLOT_AGE=""
SLOT_HELD=()
SLOT_LINES=()
SLOT_BEATS=()
SLOT_MARKS=()
SLOT_LOST_DIRS=()
SLOT_LOST_AT=()
SLOT_TRAPPED=""
declare -gA SLOT_F=()

slot_say() { echo "${0##*/}: $*" >&2; }

slot_runtime() {
  if command -v cygpath >/dev/null 2>&1; then
    cygpath -m /
  elif [ -r /proc/self/ns/pid ]; then
    readlink /proc/self/ns/pid
  else
    uname -n
  fi
}
SLOT_RT=$(slot_runtime)
SLOT_RT=${SLOT_RT//[$'\t\n']/ }

if stat -c %Y / >/dev/null 2>&1; then SLOT_STAT=(-c %Y); else SLOT_STAT=(-f %m); fi

# Sets SLOT_OWNER to slot $1's owner line, "" for none.
slot_read_owner() {
  SLOT_OWNER=""
  { IFS= read -r SLOT_OWNER <"$1/owner"; } 2>/dev/null
  return 0
}

# Sets SLOT_F to the fields of owner line $1, by key.
slot_parse() {
  local f kv
  SLOT_F=()
  IFS=$'\t' read -r -a f <<<"$1"
  for kv in "${f[@]}"; do
    [[ $kv == *=* ]] && SLOT_F[${kv%%=*}]=${kv#*=}
  done
  return 0
}

# Creates file $1 holding line $2; fails if it exists.
slot_create() {
  local noclobber=0 status
  [[ $- == *C* ]] && noclobber=1
  set -C
  { printf '%s\n' "$2" >"$1"; } 2>/dev/null
  status=$?
  [ "$noclobber" -eq 1 ] || set +C
  return "$status"
}

# Sets SLOT_LINE to an owner line for this shell running command $1. Not for $(...), whose BASHPID
# is a subshell's.
slot_new_line() {
  local command=${1//[$'\t\n']/ } cwd=${PWD//[$'\t\n']/ }
  printf -v SLOT_LINE 'pid=%s\trt=%s\tstarted=%(%s)T\tcwd=%s\tcmd=%s' "$BASHPID" "$SLOT_RT" -1 "$cwd" "$command"
}

# Sets SLOT_M to slot $1's mtime and SLOT_AGE to the seconds since; fails if it is gone.
slot_age() {
  SLOT_M=$(stat "${SLOT_STAT[@]}" "$1" 2>/dev/null) && [ -n "$SLOT_M" ] || { SLOT_M=""; return 1; }
  printf -v SLOT_NOW '%(%s)T' -1
  SLOT_AGE=$((SLOT_NOW - SLOT_M))
}

slot_describe() {
  local d=$1 since=""
  slot_read_owner "$d"
  slot_age "$d" || { echo "(free)"; return; }
  if [ -z "$SLOT_OWNER" ]; then
    echo "(no owner line; touched ${SLOT_AGE}s ago)"
    return
  fi
  slot_parse "$SLOT_OWNER"
  [[ ${SLOT_F[started]:-} =~ ^[0-9]+$ ]] && printf -v since '%(%H:%M:%S)T' "${SLOT_F[started]}"
  echo "pid ${SLOT_F[pid]:-?}, since ${since:-?}, touched ${SLOT_AGE}s ago, in ${SLOT_F[cwd]:-?}: ${SLOT_F[cmd]:-$SLOT_OWNER}"
}

# Succeeds when slot $1, whose owner line was $2 when read, is dead by its age (see the header). Sets
# SLOT_M and SLOT_AGE while the slot exists.
slot_is_dead() {
  local d=$1 line=$2
  slot_age "$d" || return 1
  [ "$SLOT_AGE" -ge "$SLOT_DEAD_SEC" ] && return 0
  [ "$SLOT_AGE" -ge "$SLOT_DEAD_PID_SEC" ] || return 1
  slot_parse "$line"
  [ -n "${SLOT_F[pid]:-}" ] && [ "${SLOT_F[rt]:-}" = "$SLOT_RT" ] && ! kill -0 "${SLOT_F[pid]}" 2>/dev/null
}

# Removes slot $1 if its owner line is still $2 ("" for none); fails, leaving it as found, if not.
slot_break() {
  local d=$1 judged=$2 aside="$1/owner.aside.$BASHPID.$RANDOM" moved
  if [ -z "$judged" ]; then
    # Once the placeholder is written the slot is this breaker's: a run that made the directory
    # meanwhile fails its own write. Moving the placeholder aside would let that write succeed.
    slot_new_line "(breaking a slot with no owner line)"
    slot_create "$d/owner" "$SLOT_LINE" || return 1
    rm -rf "$d"
    return 0
  fi
  mv "$d/owner" "$aside" 2>/dev/null || return 1
  moved=""
  { IFS= read -r moved <"$aside"; } 2>/dev/null
  if [ "$moved" = "$judged" ]; then
    rm -rf "$d"
    return 0
  fi
  if ln "$aside" "$d/owner" 2>/dev/null; then
    rm -f "$aside"
  else
    slot_say "could not give $d its owner line back; it is in $aside"
  fi
  return 1
}

# Succeeds while slot $1 has owner line $2. Allows a few seconds for a breaker that renamed it aside
# to give it back.
slot_still_owns() {
  local i
  for i in 1 2 3; do
    slot_read_owner "$1"
    [ "$SLOT_OWNER" = "$2" ] && return 0
    sleep 1
  done
  return 1
}

# Touches slot $1 while pid $3 runs and the owner line is $2. On a change it writes the time to $4
# and stops.
slot_heartbeat() {
  local d=$1 line=$2 holder=$3 mark=$4 at
  while kill -0 "$holder" 2>/dev/null; do
    if ! slot_still_owns "$d" "$line"; then
      printf -v at '%(%H:%M)T' -1
      { printf '%s\n' "$at" >"$mark"; } 2>/dev/null
      slot_say "LOST $d at $at while holding it: its owner is now $(slot_describe "$d"). Another run shares it; report this as a bug in the slots."
      return 1
    fi
    touch -c "$d" 2>/dev/null
    sleep "$SLOT_HEARTBEAT_SEC" </dev/null >/dev/null 2>&1
  done
}

slot_hold() {
  local d=$1 line=$2 holder=$BASHPID mark previous
  mark="$1.lost.$BASHPID"
  [ -e "$mark" ] && rm -f "$mark"
  # The heartbeat keeps only stderr, for a lost slot; its sleep keeps none, or it would hold the
  # caller's pipe open after release. The holder's pid is read here: an asynchronous command
  # expands its words after the fork.
  slot_heartbeat "$d" "$line" "$holder" "$mark" </dev/null >/dev/null &
  SLOT_HELD+=("$d")
  SLOT_LINES+=("$line")
  SLOT_BEATS+=("$!")
  SLOT_MARKS+=("$mark")
  SLOT_TAKEN=$d
  [ "${SLOT_HELD_BY:-}" ] && [ "${SLOT_HELD_BY%% *}" = "$BASHPID" ] || export SLOT_HELD_BY="$BASHPID $d"
  [ -n "$SLOT_TRAPPED" ] && return 0
  SLOT_TRAPPED=1
  previous=$(trap -p EXIT)
  if [ -n "$previous" ]; then
    eval "previous=($previous)"
    # shellcheck disable=SC2064 # the caller's trap goes in as it is now
    trap 'slot_status=$?; slot_release_all; (exit $slot_status); '"${previous[2]}" EXIT
  else
    trap slot_release_all EXIT
  fi
  [ -n "$(trap -p INT)" ] || trap 'exit 130' INT
  [ -n "$(trap -p TERM)" ] || trap 'exit 143' TERM
}

# Succeeds when the SLOT_HELD_BY this shell inherited names a slot whose owner line has that pid, held
# by another process than this one.
slot_inside_holder() {
  [ -n "${SLOT_HELD_BY:-}" ] || return 1
  local pid=${SLOT_HELD_BY%% *} dir=${SLOT_HELD_BY#* }
  [ "$pid" != "$BASHPID" ] || return 1
  slot_read_owner "$dir"
  slot_parse "$SLOT_OWNER"
  [ "${SLOT_F[pid]:-}" = "$pid" ]
}

# Waits until it holds one of dirs $3.., for command $2; $1 says what it waits for.
slot_take() {
  local what=$1 command=$2 d i held dead broke started=$SECONDS reported=-1 waited now last seen_m=() seen_at=()
  shift 2
  local dirs=("$@")
  if slot_inside_holder; then
    slot_say "already inside a heavy slot (${SLOT_HELD_BY#* }, held by pid ${SLOT_HELD_BY%% *}); run the command directly, not wrapped in another heavy command"
    return "$SLOT_NESTED_STATUS"
  fi
  for d in "${dirs[@]}"; do [ -d "${d%/*}" ] || mkdir -p "${d%/*}"; done
  printf -v last '%(%s)T' -1
  while :; do
    broke=0
    printf -v now '%(%s)T' -1
    if [ $((now - last)) -gt "$SLOT_WATCH_GAP_SEC" ]; then
      seen_m=()
      seen_at=()
    fi
    last=$now
    for i in "${!dirs[@]}"; do
      d=${dirs[i]}
      if [ ! -d "$d" ] && mkdir "$d" 2>/dev/null; then
        slot_new_line "$command"
        # Fails only when a breaker of a dead slot of this name claimed it first; it removes it.
        if slot_create "$d/owner" "$SLOT_LINE"; then
          slot_hold "$d" "$SLOT_LINE"
          waited=$((SECONDS - started))
          [ "$reported" -ge 0 ] && slot_say "got ${d##*/} after ${waited}s"
          return 0
        fi
        continue
      fi
      slot_read_owner "$d"
      held=$SLOT_OWNER
      slot_is_dead "$d" "$held"
      dead=$?
      if [ -n "$SLOT_M" ] && [ "${seen_m[i]:-}" != "$SLOT_M" ]; then
        seen_m[i]=$SLOT_M
        seen_at[i]=$now
      elif [ "$dead" -eq 0 ] && [ $((now - seen_at[i])) -ge "$SLOT_WATCH_SEC" ] && slot_break "$d" "$held"; then
        slot_say "broke ${d##*/} of a dead run: ${held:-(no owner line)}"
        broke=1
      fi
    done
    [ "$broke" -eq 1 ] && continue
    waited=$((SECONDS - started))
    if [ "$reported" -lt 0 ] || [ $((waited - reported)) -ge "$SLOT_REPORT_SEC" ]; then
      slot_say "waiting for $what (${waited}s so far):"
      slot_show "$@"
      reported=$waited
    fi
    sleep "$SLOT_POLL_SEC"
  done
}

# Releases every slot this shell holds. Fails if one of them was lost (see the header).
slot_release_all() {
  local i at status=0
  SLOT_LOST_DIRS=()
  SLOT_LOST_AT=()
  for i in "${!SLOT_HELD[@]}"; do
    kill "${SLOT_BEATS[i]}" 2>/dev/null
    wait "${SLOT_BEATS[i]}" 2>/dev/null
    at=""
    if [ -e "${SLOT_MARKS[i]}" ]; then
      { IFS= read -r at <"${SLOT_MARKS[i]}"; } 2>/dev/null
      rm -f "${SLOT_MARKS[i]}"
    fi
    if ! slot_break "${SLOT_HELD[i]}" "${SLOT_LINES[i]}"; then
      slot_say "LOST ${SLOT_HELD[i]} before release: its owner is now $(slot_describe "${SLOT_HELD[i]}"); left as is"
      [ -n "$at" ] || printf -v at '%(%H:%M)T' -1
    fi
    if [ -n "$at" ]; then
      SLOT_LOST_DIRS+=("${SLOT_HELD[i]}")
      SLOT_LOST_AT+=("$at")
      status=1
    fi
  done
  SLOT_HELD=()
  SLOT_LINES=()
  SLOT_BEATS=()
  SLOT_MARKS=()
  SLOT_TAKEN=""
  [ "${SLOT_HELD_BY:-}" ] && [ "${SLOT_HELD_BY%% *}" = "$BASHPID" ] && unset SLOT_HELD_BY
  return "$status"
}

slot_show() {
  local d
  for d in "$@"; do
    [ -d "$d" ] && echo "  ${d##*/}: $(slot_describe "$d")" >&2
  done
  return 0
}

slot_any_live() {
  local d
  for d in "$@"; do
    [ -d "$d" ] || continue
    slot_read_owner "$d"
    slot_is_dead "$d" "$SLOT_OWNER" || return 0
  done
  return 1
}
