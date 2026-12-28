#!/usr/bin/env bash
# Restores every NuGet package a CI job uses, for the shared cache (.github/actions/setup-dotnet).
# The test projects reach the API, the AppHost, the gateway and the demo service, with the runtime
# packs of the platforms their images are published for. The compose bundle script is a file-based
# program, which adds the native compiler. A package missed here is only downloaded by its job.
set -euo pipefail

sln="${RUNNER_TEMP:-$(mktemp -d)}/restore-all"
dotnet new sln -n all -o "$sln" --format slnx
dotnet sln "$sln/all.slnx" add --include-references false --solution-folder Unit tests/Unit/*/*.csproj
dotnet sln "$sln/all.slnx" add --include-references false --solution-folder Integration tests/Integration/*/*.csproj
dotnet sln "$sln/all.slnx" add --include-references false --solution-folder Parity tests/Parity/*/*.csproj
dotnet restore "$sln/all.slnx"
dotnet restore scripts/publish-release.cs
