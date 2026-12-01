#!/usr/bin/env bash
set -euo pipefail

selector="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/core-fixture-scope.sh"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
git init -q "$scratch/repo"
cd "$scratch/repo"
git config user.name "Fixture scope test"
git config user.email "fixture-scope@example.invalid"
libraries=(Formats Graph Hunting Intune Intune.Adapters Intune.Bridge Projects)
for library in "${libraries[@]}"; do
  mkdir -p "core/dotnet/DeviceControl.$library"
  touch "core/dotnet/DeviceControl.$library/project"
done
mkdir -p app/DeviceControl.Desktop{,.Hunting,.Policies} tests/DeviceControl.Graph
touch app/DeviceControl.Desktop/DeviceControl.Desktop.csproj
git add .
git commit -qm base

assert_scope() {
  local path="$1" expected="$2" base actual
  base="$(git rev-parse HEAD)"
  printf 'fixture scope input\n' >> "$path"
  git add -- "$path"
  git commit -qm "Change $path"
  : > "$scratch/output"
  : > "$scratch/summary"
  BASE_SHA="$base" GITHUB_OUTPUT="$scratch/output" GITHUB_STEP_SUMMARY="$scratch/summary" \
    bash "$selector"
  actual="$(cat "$scratch/output")"
  if [[ "$actual" != "$expected" ]]; then
    printf '%s: expected %q, got %q\n' "$path" "$expected" "$actual" >&2
    exit 1
  fi
  printf '%s -> %s\n' "$path" "${actual:-skipped}"
}

core_shared='suites=Formats Graph Hunting Intune Intune.Adapters Intune.Bridge Projects'
for directory in '' core/ core/dotnet/ tests/; do
  for config in Directory.Build.targets Directory.Build.props Directory.Packages.props NuGet.Config nuget.config global.json; do
    assert_scope "$directory$config" "$core_shared"
  done
done
assert_scope tests/DeviceControl.Graph/fixture 'suites=Graph'
assert_scope core/dotnet/DeviceControl.Hunting/source 'suites=Hunting'
assert_scope core/dotnet/DeviceControl.Intune.Bridge/fixture 'suites=Intune Intune.Adapters Intune.Bridge'
assert_scope app/Directory.Build.props ''
assert_scope tests/README.md ''

mkdir -p tests/DeviceControl.Desktop.UiFixtures
assert_scope tests/DeviceControl.Desktop.UiFixtures/.gitignore 'suites=Desktop'
assert_scope tests/DeviceControl.Desktop.UiFixtures/DeviceControl.Desktop.UiFixtures.csproj 'suites=Desktop'
assert_scope app/DeviceControl.Desktop/MainWindow.cs 'suites=Desktop'
assert_scope app/DeviceControl.Desktop.Hunting/HuntingEditor.axaml 'suites=Desktop'
assert_scope app/DeviceControl.Desktop.Policies/PolicyEditorService.cs 'suites=Desktop'

for library in "${libraries[@]}"; do
  expected="suites=Desktop $library"
  if [[ "$library" == Intune.Bridge ]]; then
    expected='suites=Desktop Intune Intune.Adapters Intune.Bridge'
  fi
  assert_scope "core/dotnet/DeviceControl.$library/Source.cs" "$expected"
done
assert_scope $'core/dotnet/DeviceControl.Graph/file with spaces\nand a newline.ps1' 'suites=Desktop Graph'
assert_scope tests/DeviceControl.Graph/fixture-update 'suites=Graph'
for config in Directory.Build.targets Directory.Build.props Directory.Packages.props NuGet.Config nuget.config global.json; do
  assert_scope "app/$config" 'suites=Desktop'
done
assert_scope app/Directory.Build.props.bak ''
assert_scope app/README.md ''
assert_scope tests/Nuget.Config "suites=Desktop ${core_shared#suites=}"
