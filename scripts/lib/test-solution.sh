# shellcheck shell=bash
# Sourced by scripts/test-gate.sh, which defines display_path and say.

# Writes a solution of the given test projects to $1, each in a solution folder named after the
# directory its project directory is in (Unit, Integration), and fails unless it holds every one.
# Unit and Integration each hold a Nocturne.API.Tests and a Nocturne.Infrastructure.Data.Tests, and
# `dotnet sln add` skips the second project of a name in one folder and exits 0.
write_test_solution() {
  local sln=$1 project kind held
  shift
  local -A folders=()
  for project in "$@"; do
    [ -f "$project" ] || { say "no such test project: $project"; return 1; }
    kind=$(basename "$(dirname "$(dirname "$project")")")
    folders[$kind]+="    <Project Path=\"$(display_path "$project")\" />"$'\n'
  done
  {
    echo '<Solution>'
    for kind in "${!folders[@]}"; do
      printf '  <Folder Name="/%s/">\n%s  </Folder>\n' "$kind" "${folders[$kind]}"
    done
    echo '</Solution>'
  } > "$sln" || return 1
  held=$(dotnet sln "$(display_path "$sln")" list | grep -c '\.csproj')
  [ "$held" -eq $# ] || { say "the test solution holds $held of $# projects"; return 1; }
}
