#!/usr/bin/env bash
# Publishes a dotnet image whose digest follows its contents: the gateway, the demo service and
# the push service.
# docker-publish.yml pushes them through it and the image-digests job in tests.yml builds them
# through it, so both build the same way. The digest rule is in the header of docker-publish.yml.
#   usage: publish-unstamped-image.sh <project directory> [dotnet publish arguments...]
# SOURCE_DATE_EPOCH is what src/SourceDateEpoch.props reads.
set -euo pipefail

project="$1"
shift

SOURCE_DATE_EPOCH=0 dotnet publish "$project" \
  -c Release \
  -p:PublishProfile=DefaultContainer \
  "$@"
