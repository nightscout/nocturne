#!/usr/bin/env bash
# Removes the runner image's Microsoft package source. `playwright install --with-deps` takes the
# browser's system libraries from Ubuntu's archive, but its `apt-get update` fails when any configured
# repository does, and Microsoft's answers 403 now and then.
set -euo pipefail

sources=${1:-/etc/apt/sources.list.d}
mapfile -t microsoft < <(grep -rl 'packages\.microsoft\.com' "$sources" || true)
for file in "${microsoft[@]}"; do
  echo "Removing the package source $file"
  sudo rm -f -- "$file"
done
