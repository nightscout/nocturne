#!/usr/bin/env bash
# Builds the Samsung TV app as <out>/nocturne-tv.tpk, with its checksum beside it. Without a
# certificate of its own the build signs with the test certificates of Samsung's SDK package. They let
# no TV install it: each person signs the file again for their own TV.
#   usage: build-tv-app.sh <out> [release version]
#   release version  1.2.3 or 1.2.3-rc.1, both as 1.2.3: a TV app has a version of numbers only.
#                    Without one the app keeps the version in tizen-manifest.xml.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
project="$root/src/Tv/Nocturne.Tv"
mkdir -p "$1"
out="$(cd "$1" && pwd)"
release="${2:-}"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
fail() { echo "::error::$*"; exit 1; }
package_version() { sed -n 's/^<manifest .* version="\([^"]*\)".*/\1/p' "$1"; }

mkdir "$work/manifest"
manifest="$work/manifest/tizen-manifest.xml"
cp "$project/tizen-manifest.xml" "$manifest"
version="$(package_version "$manifest")"
if [[ -n "$release" ]]; then
  [[ "$release" =~ ^([0-9]+\.[0-9]+\.[0-9]+)(-.+)?$ ]] || fail "$release is not <major>.<minor>.<patch>[-<pre-release>]"
  version="${BASH_REMATCH[1]}"
  sed -i '/^<manifest /s/ version="[^"]*"/ version="'"$version"'"/' "$manifest"
fi

# ContinuousIntegrationBuild keeps the folder of this build, with the name of its user, out of the files.
dotnet build "$project" -c Release -p:ContinuousIntegrationBuild=true "-p:TizenManifestFile=$manifest"

built=("$project"/bin/Release/*/*.tpk)
[[ ${#built[@]} -eq 1 && -f "${built[0]}" ]] || fail "the build left not one package but: ${built[*]}"

unzip -q "${built[0]}" -d "$work/package"
[[ "$(package_version "$work/package/tizen-manifest.xml")" == "$version" ]] || fail "the package does not have the version $version"
for signature in author-signature.xml signature1.xml; do
  [[ -s "$work/package/$signature" ]] || fail "the package is not signed: it has no $signature"
done
if grep -rlaF "$root/" "$work/package"; then
  fail "these files of the package name a folder of the computer that built it"
fi

cp "${built[0]}" "$out/nocturne-tv.tpk"
cd "$out"
sha256sum nocturne-tv.tpk > nocturne-tv.tpk.sha256
echo "Nocturne for Samsung TVs $version: $(cat nocturne-tv.tpk.sha256)"
