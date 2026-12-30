#!/usr/bin/env bash
# Fails when a generated Kotlin model is a HashMap with named fields, which Gson leaves empty: see
# sdk/kotlin/named-properties-only.js. It also sees a model that comes from outside components.schemas, for
# which sdk/extension-data-samples.js writes no sample.
# Usage: verify-kotlin-models.sh <generated-kotlin-project-dir>
set -euo pipefail

models="${1:?Usage: verify-kotlin-models.sh <generated-kotlin-project-dir>}/src/main/kotlin/org/nightscoutfoundation/nocturne/models"

named="$(grep -lF '@SerializedName(' "$models"/*.kt || true)"
if [ -z "$named" ]; then
  echo "No generated models under $models" >&2
  exit 1
fi

if echo "$named" | xargs grep -lF 'HashMap<'; then
  echo "Models above are maps with named fields, so Gson reads and writes none of the fields. Check sdk/kotlin/named-properties-only.js." >&2
  exit 1
fi
