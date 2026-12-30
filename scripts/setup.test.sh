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
check "the devcontainer brings no tool the script installs" \
  is "$(jq -r '.image, (.features | keys[]) | select(test("node|pnpm|dotnet|aspire"))' <<<"$DEVCONTAINER")" ""

# --- the steps, on stub commands -------------------------------------------------------------------

STUBS=$WORK/stubs
mkdir -p "$STUBS"
stub() { printf '#!/usr/bin/env bash\n%s\n' "$2" >"$1"; chmod +x "$1"; }
# Runs step $1 on the fixture as main does, with $2.. as extra environment, and sets STATUS. Call it on
# a line of its own: errexit is off inside a condition, so also inside check.
step() {
  local step=$1
  shift
  : >"$WORK/calls"
  (set -e; REPO_ROOT=$WORK/repo NOCTURNE_TOOLS=$WORK/tools; export WORK PATH="$STUBS:$PATH" "$@"; "step_$step") >/dev/null 2>&1
  STATUS=$?
}
calls() { cat "$WORK/calls"; }
fixture
mkdir -p "$WORK/tools/bin" "$WORK/repo/src/Web/packages/app"

BROWSERS=$WORK/browsers
stub "$STUBS/node" 'printf "chromium 1223\nchromium_headless_shell 1223"'
stub "$STUBS/pnpm" 'echo "pnpm $*" >>"$WORK/calls"'
INSTALL='pnpm exec playwright install --with-deps chromium'
browsers() {
  local dir
  rm -rf "$BROWSERS"
  for dir in "$@"; do mkdir -p "$BROWSERS/${dir%!}"; [ "$dir" = "${dir%!}" ] && touch "$BROWSERS/$dir/INSTALLATION_COMPLETE"; done
}
for present in '' 'chromium-1223! chromium_headless_shell-1223!' 'chromium-1200 chromium_headless_shell-1200'; do
  # shellcheck disable=SC2086 # a list
  browsers $present
  step chromium PLAYWRIGHT_BROWSERS_PATH="$BROWSERS" PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=
  check "Playwright downloads its browser beside '$present'" is "$STATUS" 0
  check "  with the installer" is "$(calls)" "$INSTALL"
  check "  and no link" is "$(find "$WORK/browsers" -type l 2>/dev/null)" ""
done
browsers chromium-1243 chromium_headless_shell-1243
step chromium PLAYWRIGHT_BROWSERS_PATH="$BROWSERS" PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=1
check "the browsers of an image are linked" is "$STATUS" 0
check "  each to its own kind" is "$(readlink "$BROWSERS/chromium-1223" "$BROWSERS/chromium_headless_shell-1223")" \
  "$BROWSERS/chromium-1243"$'\n'"$BROWSERS/chromium_headless_shell-1243"
check "  without a download" is "$(calls)" ""
browsers chromium-1223 chromium_headless_shell-1223
step chromium PLAYWRIGHT_BROWSERS_PATH="$BROWSERS" PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=
check "a complete browser stays" is "$STATUS" 0
check "  without a download" is "$(calls)" ""
rm "$STUBS/node" "$STUBS/pnpm"

# An SDK directory that was cut off, and an install that is cut off now.
mkdir -p "$WORK/tools/dotnet/sdk/12.0.200"
stub "$STUBS/dotnet" 'exit 1'
install_sdk() { echo "install" >>"$WORK/calls"; [ -z "${CUT_OFF:-}" ] || return 1; mkdir -p "$1"; stub "$1/dotnet" 'exit 0'; }
step dotnet CUT_OFF=1
check "a failed SDK install fails the step" is "$STATUS" 1
step dotnet
check "a partial SDK is replaced" is "$STATUS" 0
check "  by a working one" test -x "$WORK/tools/bin/dotnet"
step dotnet
check "a second run" is "$STATUS" 0
check "  installs no SDK" is "$(calls)" ""

# No machine has Node 99.
sed -i 's/\^26.1.0/^99.1.0/' "$WORK/repo/src/Web/package.json"
mkdir -p "$WORK/archive/node/bin" "$WORK/tools/node/bin"
stub "$WORK/archive/node/bin/node" 'echo v99.2.0'
for tool in npm npx; do stub "$WORK/archive/node/bin/$tool" 'true'; done
tar -czf "$WORK/node.tar.gz" -C "$WORK/archive" node
fetch() {
  echo "fetch" >>"$WORK/calls"
  case "$1" in
    */SHASUMS256.txt) for arch in x64 arm64; do echo "${SUM:-$(sha256sum "$WORK/node.tar.gz" | cut -d' ' -f1)}  node-v99.2.0-linux-$arch.tar.gz"; done ;;
    *) cp "$WORK/node.tar.gz" "$3" ;;
  esac
}
# A Node that was cut off before npm.
cp "$WORK/archive/node/bin/node" "$WORK/tools/node/bin/"
ln -s "$WORK/tools/node/bin/node" "$WORK/tools/bin/node"
step node SUM=00
check "a Node archive with another checksum is refused" is "$STATUS" 1
step node
check "a partial Node is replaced" is "$STATUS" 0
check "  by a complete one" test -x "$WORK/tools/bin/npm"
step node
check "a second run" is "$STATUS" 0
check "  downloads no Node" is "$(calls)" ""

CLIENT=$WORK/repo/src/Web/packages/api-client/src/nocturne-api-client.ts
stub "$STUBS/dotnet" 'echo "dotnet $1" >>"$WORK/calls"
cd "$WORK/repo"
mkdir -p src/API/Nocturne.API/bin src/Web/packages/app/src/lib/api/generated src/Web/packages/api-client/src
for f in app/src/lib/api/api-client.generated.ts api-client/src/{nocturne-api-client,schemas,known-oauth-clients,credential-routes,scope-rules,data-sources}.ts api-client/src/openapi.json; do echo generated >"src/Web/packages/$f"; done'
git init -q "$WORK/repo"
mkdir -p "$WORK/repo/src/API" "$WORK/repo/src/Web/utils" "$WORK/repo/crates"
touch "$WORK/repo/src/API/a.cs" "$WORK/repo/src/Web/utils/a.ts" "$WORK/repo/crates/a.rs"
git -C "$WORK/repo" add src/API/a.cs src/Web/utils crates global.json src/Web/package.json
builds() {
  step api
  check "$1" is "$STATUS $(calls)" "0 $2"
}
builds "the first run builds the API" "dotnet build"
builds "a second run builds nothing" ""
echo other >"$CLIENT"
builds "another branch's client is built again" "dotnet build"
rm "$CLIENT"
builds "a missing client is built again" "dotnet build"
for source in src/API/a.cs src/Web/utils/a.ts crates/a.rs; do
  echo changed >"$WORK/repo/$source"
  git -C "$WORK/repo" add "$source"
  builds "a changed $source is built" "dotnet build"
done
builds "and once" ""

sed -i 's/^cd .*/&; [ -z "${SWITCH:-}" ] || { echo b >src\/API\/a.cs; git add src\/API\/a.cs; }/' "$STUBS/dotnet"
rm "$CLIENT"
step api SWITCH=1
check "a branch switch during the build fails the step" is "$STATUS" 1
builds "and the next run builds again" "dotnet build"

rm -rf "$WORK/owned"
(NOCTURNE_TOOLS=$WORK/owned; claim_tools)
check "the tools directory is made" test -w "$WORK/owned"
check "it is not the directory of an installed instance" not grep -qx "INSTALL_DIR=$NOCTURNE_TOOLS" "$REPO/deploy/install/install.sh"
quietly timeout 5 env GIT_DIR="$WORK/none" bash "$REPO/scripts/setup.sh"
check "a checkout git refuses ends the setup at once" is "$?" 2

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
