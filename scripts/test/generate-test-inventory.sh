#!/usr/bin/env bash
set -euo pipefail

repository_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$repository_root"

owners="$(jq -ce '["agent-family", (.packages[] | select(.artifactType == "sunderpkg") | .packageId)]' packages.json)"
projects_file="$(mktemp "${TMPDIR:-/tmp}/sunder-test-inventory.XXXXXX")"
trap 'rm -f "$projects_file"' EXIT
project_list="$(dotnet sln Sunder.AgentPackage.slnx list)"

while IFS= read -r project_path; do
  project_path="${project_path%$'\r'}"
  project_path="${project_path//\\//}"
  case "$project_path" in
    tests/*.Tests/*.csproj) ;;
    *) continue ;;
  esac

  metadata="$(dotnet msbuild "$project_path" -nologo \
    -getProperty:MSBuildProjectDirectory,IsTestProject,SunderTestOwner,SunderTestCategory,SunderTestCapabilities,SunderTestOS,SunderTestSize,SunderTestSourceMode,SunderTestPackageMode,SunderTestLanes,SunderTestSourceOnlyTests \
    -getItem:Compile)"

  # Parse each MSBuild response once. Keep large source lists off Windows argv.
  jq -ces --arg path "$project_path" --arg directory "${project_path%/*}" --argjson owners "$owners" '
    def require(ok; field): if ok then . else error("\($path): invalid \(field)") end;
    def values_list: split(";") | map(select(length > 0)) | unique;
    def one_of($choices): . as $value | type == "string" and ($choices | index($value)) != null;
    def mode($name):
      require(. == "true" or . == "false"; "\($name) mode") | select(. == "true") | $name;

    require(length == 1; "MSBuild response") | .[0] |
    .Properties as $p |
    require($p.IsTestProject == "true"; "IsTestProject") |
    # MSBuild supplies native Windows paths even when invoked from Git Bash.
    ($p.MSBuildProjectDirectory | gsub("\\\\"; "/") | rtrimstr("/" + $directory) + "/") as $root |
    {
      path: $path,
      owner: $p.SunderTestOwner,
      category: $p.SunderTestCategory,
      capabilities: ($p.SunderTestCapabilities | values_list),
      operatingSystems: ($p.SunderTestOS | values_list),
      size: $p.SunderTestSize,
      modes: [($p.SunderTestSourceMode | mode("source")), ($p.SunderTestPackageMode | mode("package"))],
      lanes: ($p.SunderTestLanes | values_list),
      sourceOnlyTests: ($p.SunderTestSourceOnlyTests | values_list),
      sources: ([.Items.Compile[].FullPath | gsub("\\\\"; "/") | select(startswith($root)) | ltrimstr($root)] | unique)
    } |
    require(.owner | one_of($owners); "owner") |
    require(.category | one_of(["Unit","Contract","Conformance","Component","UI","Artifact","System","Release","Stress"]); "category") |
    require(.size | one_of(["Small","Medium","Large"]); "size") |
    require(.modes != []; "test modes") |
    require(.capabilities - ["None","AvaloniaHeadless","Docker","Filesystem","HTTP","Native","PackageArchive","Process","SQLite","Worker"] == []; "capabilities") |
    require(.operatingSystems - ["Any","Linux","macOS","Windows"] == []; "operating systems") |
    require(.lanes == [] or (.lanes == ["PackageCompatibility"] and (.modes | index("package") != null)); "test lanes")
  ' <<< "$metadata" >> "$projects_file"
done <<< "$project_list"

jq -s '{schemaVersion: 2, solution: "Sunder.AgentPackage.slnx", projects: .}' < "$projects_file"
