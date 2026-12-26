# shellcheck shell=bash
# Sourced by scripts/test-gate.sh, which defines display_path and say.

# Writes a solution of the given test projects to $1, each in a solution folder named after the
# directory its project directory is in (Unit, Integration), and fails unless it holds every one.
# One folder cannot hold two projects of a name, and both directories hold a Nocturne.API.Tests.
write_test_solution() {
  local sln=$1 project kind path held
  shift
  local -A folders=()
  for project in "$@"; do
    [ -f "$project" ] || { say "no such test project: $project"; return 1; }
    kind=${project%/*/*}
    kind=${kind##*/}
    path=$(display_path "$project")
    folders[$kind]+="    <Project Path=\"${path//&/"&amp;"}\" />"$'\n'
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
