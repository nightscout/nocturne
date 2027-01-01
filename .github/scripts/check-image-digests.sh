#!/usr/bin/env bash
# Builds the gateway, the demo service and the push service image at two commits and fails when a digest differs:
# the digest rule in the header of docker-publish.yml, proved. Run from a checkout whose history
# it may add commits to and whose build output under src it may delete. Each round starts from clean bin and obj directories and a new empty
# commit, and publishes through publish-unstamped-image.sh as docker-publish.yml does.
set -euo pipefail

scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
out="${RUNNER_TEMP:-$(mktemp -d)}/image-digests"
mkdir -p "$out"

for round in 1 2; do
  git -c user.name=digest-check -c user.email=digest-check@localhost \
    commit --quiet --allow-empty --message "digest check commit ${round}"
  echo "Round ${round} at $(git rev-parse HEAD)"
  find src -type d -name node_modules -prune -o -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +
  for project in src/Gateway/Nocturne.Gateway src/Services/Nocturne.Services.Demo src/Services/Nocturne.Services.Push; do
    bash "$scripts/publish-unstamped-image.sh" "$project" \
      -r linux-x64 \
      "-p:ContainerArchiveOutputPath=${out}/$(basename "$project")-${round}.tar.gz"
  done
done

status=0
for project in Nocturne.Gateway Nocturne.Services.Demo Nocturne.Services.Push; do
  echo "::group::${project}"
  if ! python3 -I "$scripts/compare-image-archives.py" "${out}/${project}-1.tar.gz" "${out}/${project}-2.tar.gz"; then
    echo "::error::${project} has a different digest at a different commit, so a merge that does not touch it republishes it"
    status=1
  fi
  echo "::endgroup::"
done
exit "$status"
