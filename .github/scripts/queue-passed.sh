#!/usr/bin/env bash
# For a push to main: writes `passed`, a JSON array of the jobs of the named workflow that the merge
# queue already ran and passed on this very commit, to GITHUB_OUTPUT. The queue moves main to the
# commit it tested, so those jobs would test the same tree again. A skipped job is not in the list.
# The list is empty, and main runs everything, for a direct push, when the queue's run is not found,
# and when the lookup fails.
#
#   queue-passed.sh <workflow file> [<job that has to have passed>]
set -euo pipefail

workflow="$1"
gate="${2:-}"
runs="repos/$GITHUB_REPOSITORY/actions/workflows/$workflow/runs?event=merge_group&head_sha=$GITHUB_SHA&per_page=1"
passed="[]"
if run_id=$(gh api "$runs" --jq '.workflow_runs[0].id // empty') && [ -n "$run_id" ]; then
  names=$(gh api --paginate "repos/$GITHUB_REPOSITORY/actions/runs/$run_id/jobs?per_page=100" \
    --jq '.jobs[] | select(.conclusion == "success") | .name') || names=""
  if [ -z "$gate" ] || grep -qxF -- "$gate" <<< "$names"; then
    passed=$(jq -Rnc '[inputs | select(. != "")]' <<< "$names")
  fi
fi
echo "Passed in the merge queue on $GITHUB_SHA: $passed"
echo "passed=$passed" >> "$GITHUB_OUTPUT"
