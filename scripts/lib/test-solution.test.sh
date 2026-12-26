#!/usr/bin/env bash
# Tests for test-solution.sh, with a stand-in for dotnet: bash scripts/lib/test-solution.test.sh
set -uo pipefail

TEMP_DIR=$(mktemp -d)
trap 'rm -rf "$TEMP_DIR"' EXIT
ROOT="$TEMP_DIR/a & b"
mkdir "$ROOT"
# shellcheck source=test-solution.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/test-solution.sh"

display_path() { echo "$1"; }
say() { echo "$*" >> "$ROOT/said"; }
# `dotnet sln <file> list`, less the last DROPPED projects.
dotnet() {
  printf 'Project(s)\n----------\n'
  grep -o '[^"]*\.csproj' "$2" | head -n "-${DROPPED:-0}"
}

failures=0
check() {
  local name=$1
  shift
  if "$@"; then
    echo "ok   $name"
  else
    echo "FAIL $name"
    failures=$((failures + 1))
  fi
}
fails() { ! "$@"; }

for project in Unit/Api.Tests Unit/Core.Tests Integration/Api.Tests; do
  mkdir -p "$ROOT/tests/$project"
  touch "$ROOT/tests/$project/${project#*/}.csproj"
done
projects=("$ROOT"/tests/Unit/*/*.csproj "$ROOT"/tests/Integration/*/*.csproj)

# The projects of solution folder $1.
in_folder() {
  sed -n "/<Folder Name=\"\/$1\/\">/,/<\/Folder>/p" "$ROOT/full.slnx" | grep -o 'tests/[^"]*' | sort | paste -sd' '
}

check "a solution of every project is written" write_test_solution "$ROOT/full.slnx" "${projects[@]}"
check "the unit projects are in one folder" \
  test "$(in_folder Unit)" = "tests/Unit/Api.Tests/Api.Tests.csproj tests/Unit/Core.Tests/Core.Tests.csproj"
check "an ampersand in the path is escaped" grep -q '/a &amp; b/tests/Unit/' "$ROOT/full.slnx"
check "a project of the same name is in the other" \
  test "$(in_folder Integration)" = "tests/Integration/Api.Tests/Api.Tests.csproj"

DROPPED=1
check "a solution that holds fewer projects fails" fails write_test_solution "$ROOT/full.slnx" "${projects[@]}"
check "the failure counts them" grep -q 'holds 2 of 3 projects' "$ROOT/said"
DROPPED=0
check "a pattern that matches no project fails" fails write_test_solution "$ROOT/full.slnx" "$ROOT/tests/None/*/*.csproj"

if [ "$failures" -gt 0 ]; then
  echo "$failures failed"
  exit 1
fi
echo "all passed"
