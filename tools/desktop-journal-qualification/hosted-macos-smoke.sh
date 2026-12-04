#!/bin/bash
set -euo pipefail
export LC_ALL=C

report() {
  printf '%s\n' "$1"
  printf '%s\n' "$1" >> "$GITHUB_STEP_SUMMARY"
}

gap() {
  report "Evidence gap (macOS): $1"
  exit 0
}

check_path() {
  local path=$1 expected_type=$2 permissions entry acl
  [[ ! -L "$path" ]] || gap "A fixture path component is a symbolic link."
  permissions=$(/bin/ls -ldeb "$path") || gap "Cannot inspect fixture path permissions."
  entry=${permissions%% *}
  [[ ${entry:0:1} == "$expected_type" ]] || gap "Unexpected fixture path component type."
  if [[ "$entry" == *+* || "$permissions" == *$'\n'* ]]; then
    acl=${permissions#*$'\n'}
    # macOS home directories can carry this single, non-inheritable deny.
    # It cannot grant access or let another account replace a child.
    [[ "$path" != "${scratch:-}" && "$expected_type" == d &&
       "$acl" =~ ^[[:blank:]]*0:\ group:everyone\ deny\ delete$ ]] ||
      gap "A fixture path component has an unrecognized extended ACL."
  fi
}

[[ "${RUNNER_ENVIRONMENT:-}" == github-hosted && "$EUID" -ne 0 ]] ||
  gap "Expected a non-root GitHub-hosted runner."
case "${RUNNER_TEMP:-}" in
  /*) ;;
  *) gap "Expected an absolute RUNNER_TEMP path." ;;
esac
physical=$(cd -P -- "$RUNNER_TEMP" && pwd -P) || gap "Cannot resolve RUNNER_TEMP."
[[ "$physical" == "$RUNNER_TEMP" && "$physical" != / ]] ||
  gap "RUNNER_TEMP is not a canonical non-root path."

# Check from the root down so a less trusted ancestor cannot replace a child.
IFS=/ read -r -a components <<< "${physical#/}"
path=/
for component in "" "${components[@]}"; do
  if [[ -n "$component" ]]; then
    path="${path%/}/$component"
  fi
  check_path "$path" d
  metadata=$(/usr/bin/stat -f '%u %OLp' "$path") || gap "Cannot inspect ancestor ownership and mode."
  read -r owner mode <<< "$metadata"
  [[ "$owner" == 0 || "$owner" == "$EUID" ]] ||
    gap "An ancestor is owned by an account other than root or the runner."
  (( (8#$mode & 022) == 0 )) || gap "An ancestor is group- or world-writable."
done
[[ "$owner" == "$EUID" && -w "$physical" ]] || gap "RUNNER_TEMP is not writable runner-owned storage."
if ! /bin/df -lP "$physical" >/dev/null || ! /bin/df -P -T apfs "$physical" >/dev/null; then
  gap "RUNNER_TEMP is not verified local APFS."
fi

umask 077
scratch=$(/usr/bin/mktemp -d "$physical/journal-flush.XXXXXXXX")
fixture="$scratch/fixture"
cleanup() {
  /bin/rm -f -- "$fixture"
  /bin/rmdir -- "$scratch"
}
trap cleanup EXIT

check_path "$scratch" d
[[ $(/usr/bin/stat -f '%u %OLp' "$scratch") == "$EUID 700" ]] ||
  gap "Scratch directory is not owned by the runner with mode 0700."
(set -o noclobber; printf 'Synthetic desktop journal flush fixture\n' > "$fixture")
check_path "$fixture" -
[[ $(/usr/bin/stat -f '%u %OLp %l' "$fixture") == "$EUID 600 1" ]] ||
  gap "Fixture is not a single-link runner-owned file with mode 0600."

fingerprint() {
  /usr/bin/stat -f '%d %i %z %m %c' "$fixture" &&
    /usr/bin/shasum -a 256 < "$fixture"
}

before=$(fingerprint)
if ! output=$(./flush_probe "$fixture"); then
  report "macOS native API smoke failed: the flush probe exited unsuccessfully."
  exit 1
fi
printf '%s\n' "$output"
if [[ "$output" != 'F_FULLFSYNC returned success' ]]; then
  report "macOS native API smoke failed: the flush probe did not report F_FULLFSYNC success."
  exit 1
fi
after=$(fingerprint)
if [[ "$before" != "$after" ]]; then
  report "macOS native API smoke failed: the synthetic fixture fingerprint changed."
  exit 1
fi
cleanup
trap - EXIT
report "macOS native API smoke passed on local APFS. F_FULLFSYNC succeeded and the synthetic fixture fingerprint was unchanged."
