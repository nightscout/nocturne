#!/usr/bin/env bash
# Pulls the container images of a test run beside the steps that come before it, so that the pull costs
# no time of its own and ContainerStart limits little but the start of a container. `start` returns at
# once. `wait` ends when no pull is left, and names the images that are not there yet each minute. An
# image that could not be pulled is a warning: the test that needs it tries again, and fails by its name.
#
#   pull-test-images.sh start <image>...
#   pull-test-images.sh wait
set -uo pipefail

state="${RUNNER_TEMP:?}/test-images"
# Each image has three tries of this length, for a connection that is dead. A layer that is complete is
# not downloaded again.
try_limit=${PULL_TRY_LIMIT:-10m}

pull() {
  local try
  for try in 1 2 3; do
    if timeout -k 30 "$try_limit" docker pull --quiet "$1"; then return 0; fi
    echo "Try $try of $1 failed."
    [ "$try" = 3 ] || sleep "${PULL_RETRY_SECONDS:-10}"
  done
  echo "::warning title=Test images::$1 could not be pulled."
}

pull_all() {
  local i=0
  while [ $# -gt 0 ]; do
    i=$((i + 1))
    { pull "$1"; rm "$state/left/$i"; } &
    shift
  done
  wait
}

case "${1:-}" in
  start)
    shift
    [ $# -gt 0 ] || { echo "pull-test-images.sh: name an image" >&2; exit 2; }
    rm -rf "$state"
    mkdir -p "$state/left"
    i=0
    for image in "$@"; do
      i=$((i + 1))
      echo "$image" > "$state/left/$i"
    done
    pull_all "$@" > "$state/log" 2>&1 < /dev/null &
    echo $! > "$state/pid"
    ;;
  wait)
    pid=$(cat "$state/pid") || { echo "::error::No pull was started."; exit 1; }
    waited=0
    # One that ends between the listing and the read is not an error, so only the text counts.
    while left=$(cat "$state"/left/* 2>/dev/null); [ -n "$left" ] && kill -0 "$pid" 2>/dev/null; do
      if [ $((waited % 60)) = 0 ]; then echo "After $waited s, not here yet:" $left; fi
      sleep 1
      waited=$((waited + 1))
    done
    cat "$state/log"
    if [ -n "$left" ]; then echo "::warning title=Test images::The pull ended early without:" $left; fi
    ;;
  *)
    echo "usage: pull-test-images.sh start <image>... | wait" >&2
    exit 2
    ;;
esac
