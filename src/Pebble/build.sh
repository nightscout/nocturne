#!/bin/sh
# Builds the .pbw for every platform, inside the SDK image (Dockerfile).
set -eu
cd "$(dirname "$0")"
node src/plugin/bundle.js
pebble build

# The firmware cannot relocate a MOVW/MOVT pair: an app that holds one crashes on the watch.
# Without -W, readelf cuts the names of the types short.
for platform in $(node -p 'require("./package.json").pebble.targetPlatforms.join(" ")'); do
  relocations=$(arm-none-eabi-readelf -rW "build/$platform/pebble-app.elf")
  case $relocations in
    *MOVW_ABS* | *MOVT_ABS*)
      echo "$platform: the app holds absolute addresses" >&2
      exit 1 ;;
  esac
done
