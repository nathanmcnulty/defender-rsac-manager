#!/usr/bin/env bash
set -euo pipefail

selector="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/core-fixture-scope.sh"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
git init -q "$scratch/repo"
cd "$scratch/repo"
git config user.name "Fixture scope test"
git config user.email "fixture-scope@example.invalid"
mkdir -p core/dotnet/DeviceControl.{Graph,Hunting,Intune,Intune.Adapters,Intune.Bridge} tests/DeviceControl.Graph
touch core/dotnet/DeviceControl.{Graph,Hunting,Intune,Intune.Adapters,Intune.Bridge}/project
git add .
git commit -qm base

assert_scope() {
  local path="$1" expected="$2" base actual
  base="$(git rev-parse HEAD)"
  touch "$path"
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

for directory in '' core/ core/dotnet/ tests/; do
  for config in Directory.Build.targets Directory.Build.props Directory.Packages.props NuGet.Config nuget.config global.json; do
    assert_scope "$directory$config" 'suites=Graph Hunting Intune Intune.Adapters Intune.Bridge'
  done
done
assert_scope tests/DeviceControl.Graph/fixture 'suites=Graph'
assert_scope core/dotnet/DeviceControl.Hunting/source 'suites=Hunting'
assert_scope core/dotnet/DeviceControl.Intune.Bridge/fixture 'suites=Intune Intune.Adapters Intune.Bridge'
assert_scope tests/README.md ''

mkdir -p app/DeviceControl.Desktop{,.Hunting,.Policies} tests/DeviceControl.Desktop.UiFixtures
assert_scope tests/DeviceControl.Desktop.UiFixtures/.gitignore 'suites=Desktop'
assert_scope tests/DeviceControl.Desktop.UiFixtures/DeviceControl.Desktop.UiFixtures.csproj 'suites=Desktop'
assert_scope app/DeviceControl.Desktop/MainWindow.cs 'suites=Desktop'
assert_scope app/DeviceControl.Desktop.Hunting/HuntingEditor.axaml 'suites=Desktop'
assert_scope app/DeviceControl.Desktop.Policies/PolicyEditorService.cs 'suites=Desktop'

desktop_shared='suites=Desktop Graph Hunting'
if [[ -d core/dotnet/DeviceControl.Intune.Bridge ]]; then
  desktop_shared+=' Intune Intune.Adapters Intune.Bridge'
fi
assert_scope tests/Nuget.Config "$desktop_shared"
