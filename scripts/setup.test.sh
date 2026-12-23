#!/usr/bin/env bash
# Tests for setup.sh and the hook that starts it: bash scripts/setup.test.sh
# They install nothing. The versions are compared with a second, independent reading of their owners.
set -uo pipefail

REPO=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
# shellcheck source=setup.sh
. "$REPO/scripts/setup.sh"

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
is() { [ "$1" = "$2" ] || { echo "  got '$1', expected '$2'"; return 1; }; }
not() { ! "$@"; }
quietly() { "$@" >/dev/null 2>&1; }

# --- the versions are the owners' ------------------------------------------------------------------

package() { jq -er "$1" "$REPO/src/Web/package.json"; }
check "node is engines.node" is "$(node_range)" "$(package .engines.node)"
check "pnpm is packageManager" is "pnpm@$(pnpm_version)" "$(package .packageManager)"
check "sdk is global.json's" is "$(sdk_version)" "$(jq -er .sdk.version "$REPO/global.json")"
check "aspire is the AppHost's package" is "$(aspire_version)" "$(python3 - "$REPO/Directory.Packages.props" <<'P'
import sys, xml.etree.ElementTree as tree
print(*[p.get("Version") for p in tree.parse(sys.argv[1]).iter("PackageVersion") if p.get("Include") == "Aspire.Hosting"])
P
)"
check "vale is the copy lint's" is "VALE_VERSION: $(vale_version)" "$(grep -o 'VALE_VERSION: .*' "$REPO/.github/workflows/tests.yml")"

# --- they follow the owners, and a lost owner is an error ------------------------------------------

fixture() {
  mkdir -p "$WORK/repo/src/Web" "$WORK/repo/.github/workflows"
  printf '{\n  "packageManager": "pnpm@%s+sha512.ab",\n  "engines": {\n    "pnpm": ">=9",\n    "node": "^26.1.0"\n  }\n}\n' 12.3.4 >"$WORK/repo/src/Web/package.json"
  printf '{\n  "sdk": {\n    "version": "12.0.200"\n  }\n}\n' >"$WORK/repo/global.json"
  printf '<PackageVersion Include="Aspire.Hosting.Yarp" Version="1.0.0" />\n<PackageVersion Include="Aspire.Hosting" Version="14.0.1" />\n' >"$WORK/repo/Directory.Packages.props"
  printf '    env:\n      VALE_VERSION: 4.5.6\n' >"$WORK/repo/.github/workflows/tests.yml"
}
fixture
versions_of_fixture() { (REPO_ROOT=$WORK/repo; print_versions 2>/dev/null); }
check "a changed owner changes the version" is "$(versions_of_fixture)" $'node=^26.1.0\npnpm=12.3.4\nsdk=12.0.200\naspire=14.0.1\nvale=4.5.6'
for owner in src/Web/package.json global.json Directory.Packages.props .github/workflows/tests.yml; do
  fixture
  echo '{}' >"$WORK/repo/$owner"
  check "$owner without its version fails" not quietly versions_of_fixture
done

# --- ranges ----------------------------------------------------------------------------------------

RANGE='^24.22.1 || >=26.12.1'
for version in 24.22.1 24.24.0 26.12.1 27.0.0; do check "$version is in $RANGE" satisfies "$version" "$RANGE"; done
for version in 22.24.0 24.22.0 24.9.0 25.99.0 26.12.0; do check "$version is not in $RANGE" not satisfies "$version" "$RANGE"; done
check "an unknown operator is not a match" not quietly satisfies 24.22.1 '~24.22.1'

# --- the devcontainer ------------------------------------------------------------------------------

DEVCONTAINER=$(grep -vE '^\s*//' "$REPO/.devcontainer/devcontainer.json")
check "the devcontainer runs the script" is "$(jq -r .postCreateCommand <<<"$DEVCONTAINER")" scripts/setup.sh
check "the devcontainer finds its tools" is "$(jq -r '.remoteEnv.PATH | split(":")[0]' <<<"$DEVCONTAINER")" "$NOCTURNE_TOOLS/bin"
check "the devcontainer finds its .NET" is "$(jq -r .remoteEnv.DOTNET_ROOT <<<"$DEVCONTAINER")" "$NOCTURNE_TOOLS/dotnet"
check "no devcontainer feature brings a tool the script installs" \
  is "$(jq -r '.features | keys[] | select(test("/(node|pnpm|dotnet|aspire)(:|@|$)"))' <<<"$DEVCONTAINER")" ""
check "the devcontainer image has the SDK's channel" \
  is "$(jq -r .image <<<"$DEVCONTAINER" | grep -oE -- '-[0-9]+\.[0-9]+-')" "-$(sdk_version | cut -d. -f1-2)-"

# --- the hook --------------------------------------------------------------------------------------

mkdir -p "$WORK/project/scripts" "$WORK/tmp"
# Its setup blocks, then fails: the session must see neither.
printf '#!/usr/bin/env bash\ntouch "%s/started"\nsleep 3\nexit 1\n' "$WORK" >"$WORK/project/scripts/setup.sh"
chmod +x "$WORK/project/scripts/setup.sh"

# Runs the registered hook command as Claude Code does, with CLAUDE_CODE_REMOTE=$1 and source $2.
hook() {
  rm -f "$WORK/started" "$WORK/env"
  mkdir -p "$WORK/project/.claude/hooks"
  cp "$REPO/.claude/hooks/session-start.sh" "$WORK/project/.claude/hooks/"
  # shellcheck disable=SC2016 # the command is for the hook's own shell
  echo "{\"source\": \"$2\"}" | env CLAUDE_CODE_REMOTE="$1" CLAUDE_PROJECT_DIR="$WORK/project" \
    CLAUDE_ENV_FILE="$WORK/env" TMPDIR="$WORK/tmp" timeout 2 \
    sh -c "$(jq -r '.hooks.SessionStart[].hooks[].command' "$REPO/.claude/settings.json")"
}
started() {
  local tries
  for tries in {1..20}; do [ -e "$WORK/started" ] && return 0; sleep 0.05; done
  return 1
}

for remote in '' false; do
  check "outside the cloud the hook says nothing (CLAUDE_CODE_REMOTE='$remote')" is "$(hook "$remote" startup; echo $?)" 0
  check "outside the cloud it starts nothing (CLAUDE_CODE_REMOTE='$remote')" not started
  check "outside the cloud it sets nothing (CLAUDE_CODE_REMOTE='$remote')" not test -e "$WORK/env"
done
check "in the cloud the hook returns while the setup runs" quietly hook true startup
check "in the cloud it starts the setup" started
check "the tools are first on the PATH, once" \
  is "$(PATH=/usr/bin:/bin; . "$WORK/env"; . "$WORK/env"; echo "$PATH")" "$NOCTURNE_TOOLS/bin:/usr/bin:/bin"
check "a compacted session keeps its environment" hook true compact
check "a compacted session starts no setup" not started
rm "$WORK/project/scripts/setup.sh"
check "a missing setup script does not fail the session" quietly hook true resume

[ "$failures" -eq 0 ] || { echo "$failures failed"; exit 1; }
echo "all passed"
