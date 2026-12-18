#!/usr/bin/env bash
# Builds the Home Assistant app image from deploy/home-assistant/nocturne: the base image build.yaml
# names for the architecture, over the API and web images <images>/nocturne-{api,web}:<source tag>.
# docker-publish.yml pushes the result and tests.yml builds it over the images of a pull request.
# The tags, the cache and --push are the caller's, passed as docker buildx build arguments.
#   usage: build-home-assistant-image.sh <arch> <platform> <images> <source tag> <version> [buildx arguments...]
#   arch      amd64 or aarch64, a key of build.yaml
#   platform  linux/amd64 or linux/arm64
#   images    the repository the API and web images are in
#   version   the app's BUILD_VERSION label
# Reads GITHUB_SHA.
set -euo pipefail

arch="$1"
platform="$2"
images="$3"
source_tag="$4"
version="$5"
shift 5

cd "$(dirname "${BASH_SOURCE[0]}")/../../deploy/home-assistant/nocturne"
base=$(sed -n "s/^  ${arch}: //p" build.yaml)
[[ -n "$base" ]] || { echo "::error::build.yaml has no base image for ${arch}"; exit 1; }

docker buildx build \
  --platform "$platform" \
  --build-arg "BUILD_FROM=${base}" \
  --build-arg "BUILD_ARCH=${arch}" \
  --build-arg "BUILD_VERSION=${version}" \
  --build-arg "NOCTURNE_IMAGES=${images}" \
  --build-arg "NOCTURNE_TAG=${source_tag}" \
  --build-arg "GIT_COMMIT=${GITHUB_SHA}" \
  --build-arg "BUILD_DATE=$(date -u +%Y-%m-%dT%H:%M:%SZ)" \
  "$@" \
  .
