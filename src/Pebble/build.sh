#!/bin/sh
# Builds the .pbw for every platform, inside the SDK image (Dockerfile).
set -eu
cd "$(dirname "$0")"
pebble build

# The firmware cannot relocate a MOVW/MOVT pair: an app that holds one crashes on the watch.
found=0
for elf in build/*/pebble-app.elf; do
  if arm-none-eabi-readelf -r "$elf" | grep -E 'MOVW_ABS|MOVT_ABS'; then
    echo "$elf holds absolute addresses" >&2
    found=1
  fi
done
exit "$found"
