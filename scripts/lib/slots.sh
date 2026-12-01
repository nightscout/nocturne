# shellcheck shell=bash
# Machine-wide slots: directories that the runs on one machine take in turn, so heavy work does not
# all run at once. Two scripts source this file: nocturne's scripts/test-gate.sh (as
# scripts/lib/slots.sh) and the issue-sweep skill's heavy-gate.sh. The two copies are
# byte-identical: change one, copy it over the other.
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
# pid no longer runs: kill -0 cannot see a pid of another runtime, and a pid may be reused.
#
# Breaking is a compare-and-swap on the owner file. The directory stays, so no one can take its name
# while a break is under way. The breaker renames `owner` aside (only one of two breakers can), and
# removes the slot only if the line it moved is the one it judged dead; otherwise it links the line
# back, which fails rather than overwrite an owner made meanwhile. A slot with no owner line (its
# holder died between mkdir and the write) gets a placeholder line first, created only while there
# is still no owner, and is then broken as any other.
#
# Use:
#   slot_take <what> <command> <dir>...   waits until it holds one of the dirs (SLOT_TAKEN names it)
#   slot_release_all                      releases every slot this shell holds (also run on exit)
#   slot_show <dir>...                    prints the holder of each taken dir
#   slot_any_live <dir>...                succeeds when a live run holds one of the dirs

SLOT_HEARTBEAT_SEC=60
SLOT_DEAD_SEC=180
SLOT_DEAD_PID_SEC=120
SLOT_POLL_SEC=5
SLOT_REPORT_SEC=60

SLOT_TAKEN=""
SLOT_LINE=""
SLOT_HELD=()
SLOT_LINES=()
SLOT_BEATS=()

slot_say() { echo "$(basename "$0"): $*" >&2; }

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

slot_owner_line() {
  head -n 1 "$1/owner" 2>/dev/null
}

# The value of field $2 in owner line $1.
slot_owner_field() {
  printf '%s\n' "$1" | tr '\t' '\n' | sed -n "s/^$2=//p" | head -n 1
}

# Sets SLOT_LINE to an owner line for this shell running command $1. Not for $(...), whose BASHPID
# is a subshell's.
slot_new_line() {
  local command=${1//[$'\t\n']/ } cwd=${PWD//[$'\t\n']/ }
  printf -v SLOT_LINE 'pid=%s\trt=%s\tstarted=%s\tcwd=%s\tcmd=%s' "$BASHPID" "$SLOT_RT" "$(date +%s)" "$cwd" "$command"
}

# Seconds since slot $1 was last touched; fails if it is gone.
slot_age() {
  local m
  m=$(stat -c %Y "$1" 2>/dev/null || stat -f %m "$1" 2>/dev/null) || return 1
  [ -n "$m" ] || return 1
  echo $(($(date +%s) - m))
}

slot_describe() {
  local d=$1 line age
  line=$(slot_owner_line "$d")
  age=$(slot_age "$d") || { echo "(free)"; return; }
  if [ -z "$line" ]; then
    echo "(no owner line; touched ${age}s ago)"
    return
  fi
  echo "pid $(slot_owner_field "$line" pid), since $(date -d "@$(slot_owner_field "$line" started)" '+%H:%M:%S' 2>/dev/null), touched ${age}s ago, in $(slot_owner_field "$line" cwd): $(slot_owner_field "$line" cmd)"
}

# Succeeds when slot $1, whose owner line was $2 when read, is dead (see the header).
slot_is_dead() {
  local d=$1 line=$2 age pid
  age=$(slot_age "$d") || return 1
  [ "$age" -ge "$SLOT_DEAD_SEC" ] && return 0
  [ "$age" -ge "$SLOT_DEAD_PID_SEC" ] || return 1
  pid=$(slot_owner_field "$line" pid)
  [ -n "$pid" ] && [ "$(slot_owner_field "$line" rt)" = "$SLOT_RT" ] && ! kill -0 "$pid" 2>/dev/null
}

# Removes slot $1 if its owner line is still $2 ("" for none); fails, leaving it as found, if not.
slot_break() {
  local d=$1 judged=$2 aside="$1/owner.aside.$BASHPID.$RANDOM"
  if [ -z "$judged" ]; then
    slot_new_line "(breaking a slot with no owner line)"
    judged=$SLOT_LINE
    (set -C && printf '%s\n' "$judged" > "$d/owner") 2>/dev/null || return 1
  fi
  mv "$d/owner" "$aside" 2>/dev/null || return 1
  if [ "$(head -n 1 "$aside" 2>/dev/null)" = "$judged" ]; then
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
    [ "$(slot_owner_line "$1")" = "$2" ] && return 0
    sleep 1
  done
  return 1
}

slot_heartbeat() {
  local d=$1 line=$2 holder=$3
  while kill -0 "$holder" 2>/dev/null; do
    if ! slot_still_owns "$d" "$line"; then
      slot_say "LOST $d while holding it: its owner is now $(slot_describe "$d"). Two runs may share it; report this as a bug in the slots."
      return 1
    fi
    touch -c "$d" 2>/dev/null
    sleep "$SLOT_HEARTBEAT_SEC" </dev/null >/dev/null 2>&1
  done
}

slot_hold() {
  local d=$1 line=$2 holder=$BASHPID
  # The heartbeat keeps only stderr, for a lost slot; its sleep keeps none, or it would hold the
  # caller's pipe open after release. The holder's pid is read here: an asynchronous command
  # expands its words after the fork.
  slot_heartbeat "$d" "$line" "$holder" </dev/null >/dev/null &
  SLOT_HELD+=("$d")
  SLOT_LINES+=("$line")
  SLOT_BEATS+=("$!")
  SLOT_TAKEN=$d
  trap slot_release_all EXIT
  trap 'exit 130' INT
  trap 'exit 143' TERM
}

# Waits until it holds one of dirs $3.., for command $2; $1 says what it waits for.
slot_take() {
  local what=$1 command=$2 d line held broke started=$SECONDS reported=-1 waited
  shift 2
  for d in "$@"; do mkdir -p "$(dirname "$d")"; done
  while :; do
    broke=0
    for d in "$@"; do
      if mkdir "$d" 2>/dev/null; then
        slot_new_line "$command"
        line=$SLOT_LINE
        # Fails only when a breaker of a dead slot of this name claimed it first; it removes it.
        if (set -C && printf '%s\n' "$line" > "$d/owner") 2>/dev/null; then
          slot_hold "$d" "$line"
          waited=$((SECONDS - started))
          [ "$reported" -ge 0 ] && slot_say "got $(basename "$d") after ${waited}s"
          return 0
        fi
        continue
      fi
      held=$(slot_owner_line "$d")
      if slot_is_dead "$d" "$held" && slot_break "$d" "$held"; then
        slot_say "broke $(basename "$d") of a dead run: ${held:-(no owner line)}"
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

# Releases every slot this shell holds. Fails if one of them was no longer its own.
slot_release_all() {
  local i status=0
  for i in "${!SLOT_HELD[@]}"; do
    kill "${SLOT_BEATS[i]}" 2>/dev/null
    wait "${SLOT_BEATS[i]}" 2>/dev/null
    if ! slot_break "${SLOT_HELD[i]}" "${SLOT_LINES[i]}"; then
      slot_say "LOST ${SLOT_HELD[i]} before release: its owner is now $(slot_describe "${SLOT_HELD[i]}"); left as is"
      status=1
    fi
  done
  SLOT_HELD=()
  SLOT_LINES=()
  SLOT_BEATS=()
  SLOT_TAKEN=""
  return "$status"
}

slot_show() {
  local d
  for d in "$@"; do
    [ -d "$d" ] && echo "  $(basename "$d"): $(slot_describe "$d")" >&2
  done
  return 0
}

slot_any_live() {
  local d
  for d in "$@"; do
    slot_age "$d" >/dev/null || continue
    slot_is_dead "$d" "$(slot_owner_line "$d")" || return 0
  done
  return 1
}
