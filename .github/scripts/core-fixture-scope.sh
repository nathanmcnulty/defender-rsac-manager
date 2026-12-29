#!/usr/bin/env bash
set -euo pipefail
base="$BASE_SHA"
if [[ "$base" == 0000000000000000000000000000000000000000 ]]; then
  base="$(git hash-object -w -t tree --stdin </dev/null)"
fi

changes="$(mktemp)"
trap 'rm -f "$changes"' EXIT
git diff --name-only --no-renames -z "$base" HEAD > "$changes"

suites=()
shared=false
desktop_inputs_changed=false
while IFS= read -r -d '' path; do
  if [[ "$path" =~ ^(app/|core/dotnet/|core/|tests/)?(Directory[.]Build[.](props|targets)|Directory[.]Packages[.]props|[Nn]u[Gg]et[.][Cc]onfig|global[.]json)$ ]]; then
    if [[ "$path" == app/* ]]; then
      desktop_inputs_changed=true
    else
      shared=true
    fi
    continue
  fi
  case "$path" in
    docs/examples/*|app/DeviceControl.Desktop/*|app/DeviceControl.Desktop.FilePublication/*|app/DeviceControl.Desktop.Hunting/*|app/DeviceControl.Desktop.Policies/*|tests/DeviceControl.Desktop.UiFixtures/*)
      suites+=(Desktop) ;;
    core/dotnet/DeviceControl.Hunting/*) suites+=(Hunting) ;;
    core/dotnet/DeviceControl.Projects/*) suites+=(Projects) ;;
    core/dotnet/DeviceControl.Formats/*|tools/mac-plist-qualification/*) suites+=(Formats) ;;
    core/dotnet/DeviceControl.Graph/*|tests/DeviceControl.Graph/*) suites+=(Graph) ;;
    core/dotnet/DeviceControl.Intune/*) suites+=(Intune) ;;
    core/dotnet/DeviceControl.Intune.Adapters/*) suites+=(Intune.Adapters) ;;
    core/dotnet/DeviceControl.Intune.Bridge/*) suites+=(Intune Intune.Adapters Intune.Bridge) ;;
    core/dotnet/*|tests/DeviceControl.*)
      printf 'No fixture suite registered for changed path: %q\n' "$path" >&2
      exit 1 ;;
  esac

  # Bridge references the three production projects and links one adapter fixture.
  case "$path" in
    core/dotnet/DeviceControl.Intune.Adapters/fixtures/device-control.mobileconfig)
      suites+=(Intune.Bridge) ;;
    core/dotnet/DeviceControl.Intune/tests/*|core/dotnet/DeviceControl.Intune.Adapters/fixtures/*)
      ;;
    core/dotnet/DeviceControl.Graph/*.cs|core/dotnet/DeviceControl.Graph/DeviceControl.Graph.csproj|core/dotnet/DeviceControl.Graph/Invoke-DeviceControlGraph.ps1|\
    core/dotnet/DeviceControl.Intune/*.cs|core/dotnet/DeviceControl.Intune/DeviceControl.Intune.csproj|\
    core/dotnet/DeviceControl.Intune.Adapters/*.cs|core/dotnet/DeviceControl.Intune.Adapters/DeviceControl.Intune.Adapters.csproj)
      suites+=(Intune.Bridge) ;;
  esac

  # Every registered core library is in Desktop's project-reference graph.
  if [[ "$path" == core/dotnet/* ]]; then
    desktop_inputs_changed=true
  fi
done < "$changes"

if [[ ( "$shared" == true || "$desktop_inputs_changed" == true ) &&
      -f tests/DeviceControl.Desktop.UiFixtures/DeviceControl.Desktop.UiFixtures.csproj ]]; then
  suites+=(Desktop)
fi

if [[ "$shared" == true ]]; then
  for suite in Hunting Projects Formats Graph Intune Intune.Adapters Intune.Bridge; do
    if [[ -d "core/dotnet/DeviceControl.$suite" ]]; then
      suites+=("$suite")
    fi
  done
  if (( ${#suites[@]} == 0 )); then
    echo "Shared .NET configuration changed, but no registered core library is present." >&2
    exit 1
  fi
fi

if (( ${#suites[@]} == 0 )); then
  echo "No .NET core changes. Fixture jobs are skipped." | tee -a "$GITHUB_STEP_SUMMARY"
  exit 0
fi

selected="$(printf '%s\n' "${suites[@]}" | sort -u | paste -sd ' ' -)"
echo "suites=$selected" >> "$GITHUB_OUTPUT"
echo "Selected fixture suites: $selected" >> "$GITHUB_STEP_SUMMARY"
