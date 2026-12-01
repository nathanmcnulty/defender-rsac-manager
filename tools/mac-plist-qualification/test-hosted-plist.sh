#!/usr/bin/env bash
set -euo pipefail

if [[ "$(uname -s)" != Darwin || "${HOSTED_RUNNER:-}" != github-hosted || "${GITHUB_ACTIONS:-}" != true ]]; then
    echo 'This qualification requires a GitHub-hosted macOS job.' >&2
    exit 1
fi

evidence() {
    printf '%s\n' "$1"
    printf -- '- %s\n' "$1" >> "$GITHUB_STEP_SUMMARY"
}

trap 'status=$?; if (( status != 0 )); then evidence "FAILED: qualification exited with status $status."; fi' EXIT

commit=$(git rev-parse HEAD)
evidence "Commit: $commit"
if [[ "$commit" != "$GITHUB_SHA" ]]; then
    echo 'Checkout SHA did not match the triggering commit.' >&2
    exit 1
fi
evidence "OS: macOS $(sw_vers -productVersion) ($(sw_vers -buildVersion)), $(uname -m), runner image ${ImageVersion:-unknown}"

tool=tools/mac-plist-qualification
fixtures=core/dotnet/DeviceControl.Formats/Tests/Fixtures
output=$(mktemp -d "$RUNNER_TEMP/device-control-plist.XXXXXX")

dotnet build "$tool/ExportFixture.csproj" --configuration Release -warnaserror
dotnet run --project "$tool/ExportFixture.csproj" --configuration Release --no-build -- "$fixtures" "$output"

for file in created.mobileconfig created.json edited.mobileconfig edited.json; do
    digest=$(shasum -a 256 "$output/$file")
    evidence "$file SHA-256: ${digest%% *}"
done
lint_status=0
for profile in created.mobileconfig edited.mobileconfig; do
    status=0
    /usr/bin/plutil -lint -- "$output/$profile" || status=$?
    evidence "$profile Apple plutil lint exit status: $status"
    if (( status != 0 )); then
        lint_status=1
    fi
done

verification_status=0
python3 "$tool/verify-exports.py" "$fixtures" "$output" || verification_status=$?
evidence "Independent policy and settings comparison exit status: $verification_status"
if (( lint_status != 0 || verification_status != 0 )); then
    exit 1
fi
evidence 'PASSED: Apple plist lint and independent export comparisons. Scope covers files only.'
