#!/usr/bin/env bash
# Says whether this run of a pull request workflow must do its work. Outputs, each 'true' or 'false':
#   draft  the pull request is a draft now
#   skip   nothing to do: it is a draft, or another run speaks for the pull request
# Used by the `changes` job of tests.yml, video.yml and codeql.yml.
#
# GitHub counts a required check only from the newest run of a workflow on the head commit. The
# concurrency group cancels all runs of a pull request but one, and for two events within seconds
# that one can be wrong in two ways:
#   - It is the run of the older state: after `git push && gh pr ready` the last run is often that of
#     the push, whose event says draft. So the state is read here, not from the event.
#   - It is not the newest run. The newest was cancelled, and a green check of this run would not
#     count. So this run starts the newest one again, which cancels this one, and does nothing.
# A fork's token cannot start a run again. There the pull request waits until a push, or until it goes
# back to draft and is made ready.
#
# Environment: GH_TOKEN (actions: write, pull-requests: read), NUMBER, HEAD_SHA and EVENT_DRAFT from
# the event.
set -euo pipefail

api() {
  local try
  for try in 1 2 3; do
    gh api "$@" && return
    sleep "${RETRY_SECONDS:-5}"
  done
  return 1
}

finish() {
  echo "draft=$1 skip=$2"
  { echo "draft=$1"; echo "skip=$2"; } >> "$GITHUB_OUTPUT"
  exit 0
}

pull=$(api "repos/$GITHUB_REPOSITORY/pulls/$NUMBER" --jq '"\(.draft) \(.head.sha)"')
read -r draft head <<< "$pull"
# An event that says ready is believed: the answer can lag behind it, and no other run would follow.
[ "$EVENT_DRAFT" = true ] || draft=false

workflow=${GITHUB_WORKFLOW_REF%%@*}
workflow=${workflow##*/}
newest() {
  api "repos/$GITHUB_REPOSITORY/actions/workflows/$workflow/runs?event=pull_request&head_sha=$head&per_page=100" \
    --jq "[.workflow_runs[] | select(any(.pull_requests[]; .number == $NUMBER))] | max_by(.id) | select(. != null) | \"\(.id) \(.conclusion)\""
}
run=$(newest)
read -r id conclusion <<< "$run"

if [ -n "${id:-}" ] && [ "$id" != "$GITHUB_RUN_ID" ] && { [ "$head" != "$HEAD_SHA" ] || [ "$id" -gt "$GITHUB_RUN_ID" ]; }; then
  echo "Run $id is the newest for $head."
  # Without a conclusion it is still being cancelled, or it is alive and cancels this run.
  for _ in {1..12}; do
    [ "$conclusion" = null ] || break
    sleep "${RETRY_SECONDS:-10}"
    run=$(newest)
    read -r id conclusion <<< "$run"
  done
  if [ "$conclusion" = cancelled ]; then
    if gh api -X POST "repos/$GITHUB_REPOSITORY/actions/runs/$id/rerun" > /dev/null; then
      echo "It was cancelled, and starts again."
    else
      echo "::warning::Run $id was cancelled and could not be started again. Go back to draft and make the pull request ready."
    fi
  fi
  finish "$draft" true
fi
finish "$draft" "$draft"
