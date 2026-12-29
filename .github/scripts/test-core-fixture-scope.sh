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
mkdir -p app/DeviceControl.Desktop{,.FilePublication,.Hunting,.Policies} tests/DeviceControl.Graph \
  core/dotnet/DeviceControl.Intune/tests core/dotnet/DeviceControl.Intune.Adapters/fixtures
touch app/DeviceControl.Desktop/DeviceControl.Desktop.csproj
git add .
git commit -qm base

assert_selection() {
  local label="$1" base="$2" expected="$3" actual
  : > "$scratch/output"
  : > "$scratch/summary"
  BASE_SHA="$base" GITHUB_OUTPUT="$scratch/output" GITHUB_STEP_SUMMARY="$scratch/summary" \
    bash "$selector"
  actual="$(cat "$scratch/output")"
  if [[ "$actual" != "$expected" ]]; then
    printf '%s: expected %q, got %q\n' "$label" "$expected" "$actual" >&2
    exit 1
  fi
  printf '%s -> %s\n' "$label" "${actual:-skipped}"
}

assert_scope() {
  local path="$1" expected="$2" base
  base="$(git rev-parse HEAD)"
  printf 'fixture scope input\n' >> "$path"
  git add -- "$path"
  git commit -qm "Change $path"
  assert_selection "$path" "$base" "$expected"
}

core_shared='suites=Formats Graph Hunting Intune Intune.Adapters Intune.Bridge Projects'
assert_selection 'Initial push' 0000000000000000000000000000000000000000 "suites=Desktop ${core_shared#suites=}"
for directory in '' core/ core/dotnet/ tests/; do
  for config in Directory.Build.targets Directory.Build.props Directory.Packages.props NuGet.Config nuget.config global.json; do
    assert_scope "$directory$config" "$core_shared"
  done
done
mkdir -p tools/mac-plist-qualification
assert_scope tools/mac-plist-qualification/verify-exports.py 'suites=Formats'
assert_scope tests/DeviceControl.Graph/fixture 'suites=Graph'
assert_scope core/dotnet/DeviceControl.Hunting/source 'suites=Hunting'
assert_scope core/dotnet/DeviceControl.Intune.Bridge/fixture 'suites=Intune Intune.Adapters Intune.Bridge'
assert_scope app/Directory.Build.props ''
assert_scope tests/README.md ''
mkdir -p docs/examples
for sample in preview-inventory.csv preview-groups.xml preview-rules.xml preview-policy-macos.json; do
  assert_scope "docs/examples/$sample" 'suites=Desktop'
done

mkdir -p tests/DeviceControl.Desktop.UiFixtures
assert_scope tests/DeviceControl.Desktop.UiFixtures/.gitignore 'suites=Desktop'
assert_scope tests/DeviceControl.Desktop.UiFixtures/DeviceControl.Desktop.UiFixtures.csproj 'suites=Desktop'
assert_scope app/DeviceControl.Desktop/MainWindow.cs 'suites=Desktop'
assert_scope app/DeviceControl.Desktop.Hunting/HuntingEditor.axaml 'suites=Desktop'
assert_scope app/DeviceControl.Desktop.FilePublication/ExportFileMove.cs 'suites=Desktop'
assert_scope app/DeviceControl.Desktop.Policies/PolicyEditorService.cs 'suites=Desktop'

for library in "${libraries[@]}"; do
  expected="suites=Desktop $library"
  case "$library" in
    Graph|Intune|Intune.Adapters) expected+=" Intune.Bridge" ;;
    Intune.Bridge) expected='suites=Desktop Intune Intune.Adapters Intune.Bridge' ;;
  esac
  assert_scope "core/dotnet/DeviceControl.$library/Source.cs" "$expected"
  case "$library" in
    Graph|Intune|Intune.Adapters)
      assert_scope "core/dotnet/DeviceControl.$library/DeviceControl.$library.csproj" "$expected" ;;
  esac
done
assert_scope core/dotnet/DeviceControl.Graph/Invoke-DeviceControlGraph.ps1 'suites=Desktop Graph Intune.Bridge'
assert_scope core/dotnet/DeviceControl.Intune/tests/OrchestrationTests.cs 'suites=Desktop Intune'
assert_scope core/dotnet/DeviceControl.Intune.Adapters/fixtures/Program.cs 'suites=Desktop Intune.Adapters'
assert_scope core/dotnet/DeviceControl.Intune.Adapters/fixtures/windows.json 'suites=Desktop Intune.Adapters'
assert_scope core/dotnet/DeviceControl.Intune.Adapters/fixtures/device-control.mobileconfig.bak 'suites=Desktop Intune.Adapters'
assert_scope core/dotnet/DeviceControl.Intune.Adapters/fixtures/device-control.mobileconfig 'suites=Desktop Intune.Adapters Intune.Bridge'
assert_scope $'core/dotnet/DeviceControl.Graph/file with spaces\nand a newline.ps1' 'suites=Desktop Graph'
assert_scope tests/DeviceControl.Graph/fixture-update 'suites=Graph'
for config in Directory.Build.targets Directory.Build.props Directory.Packages.props NuGet.Config nuget.config global.json; do
  assert_scope "app/$config" 'suites=Desktop'
done
assert_scope app/Directory.Build.props.bak ''
assert_scope app/README.md ''
assert_scope tests/Nuget.Config "suites=Desktop ${core_shared#suites=}"

base="$(git rev-parse HEAD)"
unknown_path=core/dotnet/Unregistered/Source.cs
mkdir -p "${unknown_path%/*}"
touch "$unknown_path" core/dotnet/DeviceControl.Graph/AdditionalSource.cs
git add -- "$unknown_path" core/dotnet/DeviceControl.Graph/AdditionalSource.cs
git commit -qm 'Change a registered project and an unknown core path'
: > "$scratch/output"
: > "$scratch/summary"
if BASE_SHA="$base" GITHUB_OUTPUT="$scratch/output" GITHUB_STEP_SUMMARY="$scratch/summary" \
  bash "$selector" 2>"$scratch/error"; then
  echo "Selector succeeded with an unknown core path." >&2
  exit 1
fi
expected_error="No fixture suite registered for changed path: $unknown_path"
if [[ -s "$scratch/output" || -s "$scratch/summary" || "$(< "$scratch/error")" != "$expected_error" ]]; then
  echo "Expected an unknown-path diagnostic and no selection output." >&2
  exit 1
fi
printf '%s -> rejected without selection output\n' "$unknown_path"
