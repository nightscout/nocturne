#!/usr/bin/env bash
# Makes a new Linux machine able to build and test this repository. The devcontainer runs it once it is
# created, a Claude Code cloud session at each start (.claude/hooks/session-start.sh). A second run
# checks each step and installs nothing.
#
# It holds no version: each is read from the file that owns it, and `scripts/setup.sh versions` prints
# them. Every tool is reached through $NOCTURNE_TOOLS/bin, so that directory at the front of PATH and
# DOTNET_ROOT=$NOCTURNE_TOOLS/dotnet are the whole environment, known before anything is installed.
#
# A failed step does not stop the others; the script ends with the list of them and exit code 1.
set -uo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
NOCTURNE_TOOLS=${NOCTURNE_TOOLS:-/opt/nocturne}

say() { echo "setup: $*" >&2; }

# --- versions --------------------------------------------------------------------------------------

# Prints what sed expression $2 finds first in file $1, and fails when it finds nothing.
read_pin() {
  local value
  value=$(sed -nE "$2" "$REPO_ROOT/$1" | head -n 1)
  [ -n "$value" ] || { say "$1 no longer declares the version this script reads from it"; return 1; }
  echo "$value"
}

node_range() { read_pin src/Web/package.json '/"engines"/,/\}/s/.*"node": *"([^"]+)".*/\1/p'; }
pnpm_version() { read_pin src/Web/package.json 's/.*"packageManager": *"pnpm@([^"+]+).*/\1/p'; }
sdk_version() { read_pin global.json '/"sdk"/,/\}/s/.*"version": *"([^"]+)".*/\1/p'; }
aspire_version() { read_pin Directory.Packages.props 's/.*<PackageVersion Include="Aspire\.Hosting" Version="([^"]+)".*/\1/p'; }
vale_version() { read_pin .github/workflows/tests.yml 's/^ *VALE_VERSION: *"?([0-9.]+)"?.*/\1/p'; }

print_versions() {
  local name value status=0
  for name in node_range pnpm_version sdk_version aspire_version vale_version; do
    value=$("$name") || { status=1; continue; }
    echo "${name%_*}=$value"
  done
  return "$status"
}

# Succeeds when version $1 is in range $2: caret and >= comparisons joined by ||.
satisfies() {
  local version=$1 alternative floor
  while read -r alternative; do
    case "$alternative" in
      '^'[1-9]*) floor=${alternative#^}; [ "${version%%.*}" = "${floor%%.*}" ] || continue ;;
      '>='[0-9]*) floor=${alternative#>=} ;;
      *) say "cannot read the version range '$alternative'"; return 2 ;;
    esac
    printf '%s\n' "$floor" "$version" | sort -V -C && return 0
  done < <(sed 's/ *|| */\n/g' <<<"$2")
  return 1
}

# --- steps -----------------------------------------------------------------------------------------

as_root() { if [ "$(id -u)" -eq 0 ]; then "$@"; else sudo "$@"; fi; }

fetch() { curl -fsSL --retry 3 "$@"; }

link_tool() { ln -sfn "$1" "$NOCTURNE_TOOLS/bin/$(basename "$1")"; }

step_docker() {
  docker info >/dev/null 2>&1 && return 0
  say "starting Docker"
  as_root setsid nohup dockerd >"${TMPDIR:-/tmp}/dockerd.log" 2>&1 </dev/null &
  local tries
  for tries in {1..60}; do
    docker info >/dev/null 2>&1 && return 0
    sleep 1
  done
  say "Docker did not start; see ${TMPDIR:-/tmp}/dockerd.log"
  return 1
}

# .NET does not start without the ICU library.
step_icu() {
  ldconfig -p | grep -q libicuuc && return 0
  as_root apt-get update -q
  local package
  package=$(apt-cache pkgnames libicu | grep -E '^libicu[0-9]+$' | sort -V | tail -n 1)
  as_root apt-get install -y -q "$package"
}

sdk_in() { (cd "$REPO_ROOT" && DOTNET_ROOT=$1 "$1/dotnet" --version) >/dev/null 2>&1; }

# Microsoft's download hosts are closed on some cloud networks, where its container registry is open.
install_sdk() {
  local dir=$1 channel script container
  channel=$(sdk_version | cut -d. -f1-2)
  script=$(mktemp)
  if fetch https://dot.net/v1/dotnet-install.sh -o "$script" \
      && bash "$script" --channel "$channel" --install-dir "$dir" --no-path; then
    rm -f "$script"
    return 0
  fi
  rm -f "$script"
  say "copying the .NET SDK from its container image"
  container=$(docker create "mcr.microsoft.com/dotnet/sdk:$channel")
  docker cp -q "$container:/usr/share/dotnet/." "$dir/"
  docker rm "$container" >/dev/null
}

step_dotnet() {
  local root=$NOCTURNE_TOOLS/dotnet existing
  if ! sdk_in "$root"; then
    [ -L "$root" ] && rm "$root"
    existing=$(PATH=${PATH#"$NOCTURNE_TOOLS/bin:"} command -v dotnet) && existing=$(dirname "$(realpath "$existing")")
    if [ ! -e "$root" ] && [ -n "$existing" ] && sdk_in "$existing"; then
      ln -s "$existing" "$root"
    else
      say "installing the .NET SDK"
      mkdir -p "$root"
      install_sdk "$root"
      sdk_in "$root" || { say "the installed .NET SDK does not satisfy global.json"; return 1; }
    fi
  fi
  link_tool "$root/dotnet"
}

step_node() {
  local range candidate dir arch major sums file
  range=$(node_range)
  for candidate in "$NOCTURNE_TOOLS/bin/node" "$(command -v node)" /opt/node*/bin/node; do
    [ -x "$candidate" ] || continue
    satisfies "$("$candidate" --version | tr -d v)" "$range" || continue
    dir=$(dirname "$(realpath "$candidate")")
    break
  done
  if [ -z "${dir:-}" ]; then
    case "$(uname -m)" in x86_64) arch=x64 ;; aarch64) arch=arm64 ;; *) say "no Node build for $(uname -m)"; return 1 ;; esac
    major=$(sed -E 's/^[^0-9]*([0-9]+).*/\1/' <<<"$range")
    sums=$(fetch "https://nodejs.org/dist/latest-v$major.x/SHASUMS256.txt")
    file=$(grep -oE "node-v[0-9.]+-linux-$arch\.tar\.gz" <<<"$sums")
    say "installing ${file%.tar.gz}"
    satisfies "$(sed -E 's/node-v([0-9.]+)-.*/\1/' <<<"$file")" "$range"
    local archive
    archive=$(mktemp)
    fetch "https://nodejs.org/dist/latest-v$major.x/$file" -o "$archive"
    echo "$(grep -F " $file" <<<"$sums" | cut -d' ' -f1)  $archive" | sha256sum --check --status
    rm -rf "$NOCTURNE_TOOLS/node"
    mkdir -p "$NOCTURNE_TOOLS/node"
    tar -xzf "$archive" -C "$NOCTURNE_TOOLS/node" --strip-components 1
    rm -f "$archive"
    dir=$NOCTURNE_TOOLS/node/bin
  fi
  local tool
  for tool in node npm npx; do link_tool "$dir/$tool"; done
}

# The version is asked outside the repository: inside it, pnpm runs the pinned release itself.
step_pnpm() {
  local version
  version=$(pnpm_version)
  [ "$(cd / && "$NOCTURNE_TOOLS/bin/pnpm" --version 2>/dev/null)" = "$version" ] && return 0
  npm install --global --prefix "$NOCTURNE_TOOLS" "pnpm@$version"
}

step_aspire() {
  local version
  version=$(aspire_version)
  dotnet tool list --tool-path "$NOCTURNE_TOOLS/bin" | grep -qiE "^aspire\.cli +${version//./\\.} " && return 0
  dotnet tool update Aspire.Cli --tool-path "$NOCTURNE_TOOLS/bin" --version "$version" --allow-downgrade
}

step_vale() {
  local version arch
  version=$(vale_version)
  [ "$("$NOCTURNE_TOOLS/bin/vale" --version 2>/dev/null)" = "vale version $version" ] && return 0
  case "$(uname -m)" in x86_64) arch=64-bit ;; aarch64) arch=arm64 ;; *) say "no Vale build for $(uname -m)"; return 1 ;; esac
  fetch "https://github.com/errata-ai/vale/releases/download/v$version/vale_${version}_Linux_$arch.tar.gz" \
    | tar -xz -C "$NOCTURNE_TOOLS/bin" vale
}

step_web() {
  cd "$REPO_ROOT/src/Web"
  pnpm install --frozen-lockfile --config.confirmModulesPurge=false
}

# A cloud image brings its own Chromium, often of another revision than the one Playwright looks for,
# and that revision works. Anywhere else Playwright downloads the one it wants.
step_chromium() {
  cd "$REPO_ROOT/src/Web/packages/app"
  local browsers=${PLAYWRIGHT_BROWSERS_PATH:-$HOME/.cache/ms-playwright} wanted name revision present
  wanted=$(node -p '
    const { createRequire } = require("node:module");
    const test = createRequire(process.cwd() + "/").resolve("@playwright/test/package.json");
    const core = createRequire(createRequire(test).resolve("playwright/package.json")).resolve("playwright-core/package.json");
    require(require("node:path").join(core, "..", "browsers.json")).browsers
      .filter((b) => b.name === "chromium" || b.name === "chromium-headless-shell")
      .map((b) => b.name.replaceAll("-", "_") + " " + b.revision).join("\n")')
  while read -r name revision; do
    [ -e "$browsers/$name-$revision" ] && continue
    present=$(find "$browsers" -maxdepth 1 -type d -name "$name-[0-9]*" 2>/dev/null | sort -V | tail -n 1)
    if [ -z "$present" ]; then
      PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD='' pnpm exec playwright install --with-deps chromium
      return
    fi
    say "Playwright wants $name $revision; it gets $(basename "$present")"
    ln -sfn "$present" "$browsers/$name-$revision"
  done <<<"$wanted"
}

# Without Rust the API build downloads the library main published for this crates/ tree.
step_alerts() {
  command -v cargo >/dev/null || return 0
  cd "$REPO_ROOT/crates"
  cargo build --release -p nocturne-alerts-ffi
}

# The committed files the API build and the web client generated by it are made from.
api_inputs() {
  cd "$REPO_ROOT"
  {
    git ls-files -s -- src crates global.json '*.props' '*.targets' ':!src/Web'
    git ls-files -s -- src/Web/utils src/Web/package.json src/Web/remote-codegen.config.ts
  } | sha256sum
}

step_api() {
  local stamp inputs
  stamp=$(git -C "$REPO_ROOT" rev-parse --absolute-git-dir)/setup-api.stamp
  inputs=$(api_inputs)
  cd "$REPO_ROOT"
  if [ "$(cat "$stamp" 2>/dev/null)" = "$inputs" ] \
      && [ -d src/API/Nocturne.API/bin ] \
      && [ -d src/Web/packages/app/src/lib/api/generated ] \
      && [ -f src/Web/packages/app/src/lib/api/api-client.generated.ts ]; then
    return 0
  fi
  dotnet build src/API/Nocturne.API/Nocturne.API.csproj
  echo "$inputs" >"$stamp"
}

# --- run -------------------------------------------------------------------------------------------

main() {
  case "${1:-}" in
    versions) print_versions; return ;;
    '') ;;
    *) echo "usage: scripts/setup.sh [versions]" >&2; return 2 ;;
  esac
  [ "$(uname -s)" = Linux ] || { say "this sets up a Linux machine"; return 2; }

  # test-gate.sh takes the same slot, so a test run waits for a setup in progress, and so does a
  # second setup.
  # shellcheck source=lib/slots.sh
  . "$REPO_ROOT/scripts/lib/slots.sh" || return 2
  slot_take "the other run in this worktree" "scripts/setup.sh" \
    "$(git -C "$REPO_ROOT" rev-parse --absolute-git-dir)/test-gate.lock" || return

  export PATH="$NOCTURNE_TOOLS/bin:$PATH" DOTNET_ROOT="$NOCTURNE_TOOLS/dotnet"
  export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
  if [ ! -w "$NOCTURNE_TOOLS" ]; then
    as_root mkdir -p "$NOCTURNE_TOOLS" && as_root chown "$(id -u):$(id -g)" "$NOCTURNE_TOOLS" || return 1
  fi
  mkdir -p "$NOCTURNE_TOOLS/bin"

  local step started status failed=()
  for step in docker icu dotnet node pnpm aspire vale web chromium alerts api; do
    started=$SECONDS
    # Not in a condition, which would switch errexit off inside the step.
    (set -e; "step_$step") </dev/null
    status=$?
    if [ "$status" -eq 0 ]; then
      say "$step: ok ($((SECONDS - started))s)"
    else
      say "$step: FAILED (exit $status)"
      failed+=("$step")
    fi
  done
  if [ "${#failed[@]}" -gt 0 ]; then
    say "finished in ${SECONDS}s; FAILED: ${failed[*]}"
    return 1
  fi
  say "ready in ${SECONDS}s"
}

if [ "${BASH_SOURCE[0]}" = "$0" ]; then
  # On one line: bash reads a script as it runs it, and a branch switch may replace this file meanwhile.
  main "$@"; exit
fi
