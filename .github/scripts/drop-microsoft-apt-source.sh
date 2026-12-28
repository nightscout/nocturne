#!/usr/bin/env bash
# Removes the runner image's Microsoft package source, for a job that installs only Ubuntu's packages.
# An `apt-get update`, and so a `playwright install --with-deps`, fails when any configured repository
# does, and Microsoft's answers 403 now and then.
set -euo pipefail

sources=${1:-/etc/apt/sources.list.d}
mapfile -t microsoft < <(grep -rl 'packages\.microsoft\.com' "$sources" || true)
for file in "${microsoft[@]}"; do
  echo "Removing the package source $file"
  sudo rm -f -- "$file"
done
