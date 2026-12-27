#!/usr/bin/env bash
# Fetches the whole history of the checked-out commit into a shallow checkout, without the old file
# contents: with them it is 490 MB, too much for a slow runner within a job's limit. git fetches a content
# when a command reads it. A command given here runs after the fetch and is tried again with it, so that
# the few contents it reads are there for the steps that follow.
#
#   fetch-history.sh [command...]
set -uo pipefail

for try in 1 2 3; do
  if git fetch --quiet --no-tags --depth=2147483647 --filter=blob:none origin "$GITHUB_SHA" \
    && { [ $# -eq 0 ] || "$@" > /dev/null; }; then
    exit 0
  fi
  echo "Try $try failed."
  [ "$try" = 3 ] || sleep 10
done
echo "::error::The history could not be fetched."
exit 1
