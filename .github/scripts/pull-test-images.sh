#!/usr/bin/env bash
# Pulls the container images of a test run beside the steps that come before it, so that the pull costs
# no time of its own and ContainerStart limits the start of a container alone. `start` returns at once.
# `wait` ends when every image is there, however slow the downloads are: the limit of the job bounds it.
#
#   pull-test-images.sh start <image>...
#   pull-test-images.sh wait
set -uo pipefail

state="${RUNNER_TEMP:?}/test-images"

pull() {
  local try
  for try in 1 2 3; do
    if docker pull --quiet "$1"; then return 0; fi
    echo "Try $try of $1 failed."
    [ "$try" = 3 ] || sleep "${PULL_RETRY_SECONDS:-10}"
  done
  return 1
}

pull_all() {
  local image pid failed="" pulls=()
  for image in "$@"; do
    pull "$image" &
    pulls+=("$!")
  done
  for image in "$@"; do
    pid=${pulls[0]}
    pulls=("${pulls[@]:1}")
    wait "$pid" || failed+=" $image"
  done
  echo "$failed" > "$state/failed.new"
  mv "$state/failed.new" "$state/failed"
}

case "${1:-}" in
  start)
    shift
    [ $# -gt 0 ] || { echo "pull-test-images.sh: name an image" >&2; exit 2; }
    rm -rf "$state"
    mkdir -p "$state"
    pull_all "$@" > "$state/log" 2>&1 < /dev/null &
    echo $! > "$state/pid"
    ;;
  wait)
    pid=$(cat "$state/pid") || { echo "::error::No pull was started."; exit 1; }
    until [ -f "$state/failed" ] || ! kill -0 "$pid" 2>/dev/null; do sleep 1; done
    cat "$state/log"
    [ -f "$state/failed" ] || { echo "::error::The pull of the test images ended early."; exit 1; }
    failed=$(cat "$state/failed")
    [ -z "$failed" ] || { echo "::error::These images could not be pulled:$failed"; exit 1; }
    ;;
  *)
    echo "usage: pull-test-images.sh start <image>... | wait" >&2
    exit 2
    ;;
esac
