#!/usr/bin/env bash
# Puts the hand-written tests of an SDK, and the samples they read, where the generator writes the project.
# Run it on the filtered spec, before the step that rewrites the spec for the SDK. `./gradlew build` runs them.
# Usage: add-tests.sh <java|kotlin>
set -euo pipefail

sdk="$(cd "$(dirname "$0")" && pwd)"
target="${1:?Usage: add-tests.sh <java|kotlin>}"
tests="$sdk/$target/out/src/test"

mkdir -p "$tests/java/org/nightscoutfoundation/nocturne"
cp "$sdk"/tests/*.java "$sdk/$target"/tests/*.java "$tests/java/org/nightscoutfoundation/nocturne/"
node "$sdk/extension-data-samples.js" "$sdk/openapi-v4.json" "$tests/resources/extension-data-samples.json"
