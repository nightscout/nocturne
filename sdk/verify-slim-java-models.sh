#!/usr/bin/env bash
# Fails when the generated Java models are serialized per model again instead of through the one
# shared adapter in JSON.java. Per-model adapters doubled the SDK's size and made JSON.java name every
# model, so a shrinker such as R8 could drop none of them (xDrip's APK size limit; see
# sdk/java/templates/README.md).
# Usage: verify-slim-java-models.sh <generated-java-project-dir>
set -euo pipefail

root="${1:?Usage: verify-slim-java-models.sh <generated-java-project-dir>}/src/main/java/org/nightscoutfoundation/nocturne"
models="$root/model"
json="$root/JSON.java"

if ! compgen -G "$models/*.java" > /dev/null || [ ! -f "$json" ]; then
  echo "No generated models or JSON.java under $root" >&2
  exit 1
fi

failed=0

if grep -lE 'implements TypeAdapterFactory|CustomTypeAdapterFactory' "$models"/*.java; then
  echo "Models above declare their own type adapter factory. Check sdk/java/templates/libraries/okhttp-gson/pojo.mustache." >&2
  failed=1
fi

if grep -nF '.model.' "$json"; then
  echo "JSON.java names a model, so a shrinker keeps every model. Check sdk/java/templates/libraries/okhttp-gson/JSON.mustache." >&2
  failed=1
fi

# Every class model (not enums, not the stock oneOf base) goes through the shared adapter.
classes="$(grep -lE '^public class ' "$models"/*.java | grep -v '/AbstractOpenApiSchema\.java$' || true)"
if [ -z "$classes" ]; then
  echo "No model classes found under $models." >&2
  failed=1
else
  outside="$(echo "$classes" | xargs grep -LE '^public class .*implements JSON\.Model' || true)"
  if [ -n "$outside" ]; then
    echo "$outside"
    echo "Models above do not implement JSON.Model, so the shared adapter neither keeps their unknown fields nor checks their required ones." >&2
    failed=1
  fi
fi

exit "$failed"
