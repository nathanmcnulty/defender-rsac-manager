# Portable desktop packaging

The GitHub Actions workflow builds and smoke-tests a self-contained archive on
each target OS and architecture. It runs for pull requests from branches in the
canonical repository. Private runs upload packages automatically. Public runs
require an explicit manual opt-in.
Jobs labeled `fixture` exercise the harness.
Product evidence requires jobs labeled `product` at a commit containing both
the Avalonia project and packaging workflow.

### Current-source build and portable requirements

Build current source with the .NET 11 SDK pinned in `global.json` and Python 3.12
or later. The self-contained archives bundle the .NET 11 runtime. Windows and
Linux x64 builds require an x86-64-v2 CPU and an OS supported by .NET 11. The
macOS arm64 build requires Apple silicon and macOS 15 or later.
[Supported operating systems](https://github.com/dotnet/core/blob/main/release-notes/11.0/supported-os.md) ·
[.NET 11 CPU requirements](https://learn.microsoft.com/en-us/dotnet/core/compatibility/jit/11/minimum-hardware-requirements)

These requirements apply to builds from current source. Published and staged
archives retain the requirements of their original builds.

From a clean checkout:

```sh
xvfb-run -a python3 packaging/desktop.py linux-x64 /absolute/empty/output \
  --kind product --source-sha "$(git rev-parse HEAD)"
```

On Apple silicon, this example sets `CFBundleShortVersionString` and
`CFBundleVersion` in `Contents/Info.plist`.

```sh
python3 packaging/desktop.py osx-arm64 /absolute/empty/output \
  --kind product --source-sha "$(git rev-parse HEAD)" \
  --macos-version 0.1.0 --macos-build 2
```

Supply both options together. Use three dot-separated numbers for the version
and a positive integer without leading zeros for the build. Omit both options
to keep the legacy values `1.0.0` and `1`.

Use `win-x64` or `osx-arm64` on those hosts with a desktop available. Use
`--kind fixture` to exercise the packaging automation by itself. Product
launches pass only `--smoke` and set an absolute external
`DEVICECONTROL_SMOKE_PROJECT_DIR`. The first launch creates the synthetic
`offline-smoke.dcproject` and the second reopens it read-only. The harness
checks the ordered native smoke markers and fingerprints the external project.

The manifest records the exact commit, SDK, runner, archive digest, and file
digests from two publishes with fresh intermediates at the same build path.
This checks payload file repeatability on the same runner. The separate
`installed_payload_file_sha256` inventory records the packaged files relative
to the extraction directory, including files such as the macOS bundle's
`Contents/Info.plist`. macOS packages record relative link paths and targets in
`installed_payload_symlinks`. The bundle places managed files in
`Contents/Resources` and native binaries in `Contents/MacOS`. The links preserve
the self-contained runtime's search paths and must point to a regular file of
the same name in the other directory.

The harness checks the inventory on fresh extraction and again on the staged
copy before replacing the app directory. Removal
deletes that directory and checks that the external project survives. Archive byte reproducibility,
cross-version upgrades, signing, and OS-native installer and uninstaller
behavior require separate evidence.

Verify the downloaded archive against the artifact's `SHA256SUMS` before
extracting. On Linux, run `sha256sum -c SHA256SUMS` from the artifact directory.

## Cross-version portable check

Use locally available artifact directories from private runs 46632867778 and
46733211210, in that order. Each directory contains the product archive,
`manifest.json`, and `SHA256SUMS`. The verifier checks them against
`upgrade-pins.json` and prints a JSON receipt after the checks complete. It
copies each archive into a separate subdirectory of a private temporary
workspace, verifies those copies against the pins, and uses those copies for
native extraction. The workspace is removed when verification finishes.

```sh
xvfb-run -a python3 packaging/verify_upgrade.py linux-x64 /path/to/earlier /path/to/later
```

Use the matching RID on a Windows x64 or macOS arm64 desktop. Add
`--verify-only` to check the pinned archive bytes on any host. For a native
run, the earlier app creates a disposable external project and lock. The
later app reopens and exercises that project after the payload swap. The
verifier compares both files' digests after staging, launch, and removal.
The pinned archives have the older inventory rooted at the executable's
directory. On macOS their lifecycle file comparison covers `Contents/MacOS`.
The pinned SHA256 still covers the entire archive.

### Check a new candidate against the historical .NET 8 baseline

Pass the artifact directory from run 46733211210 first and the candidate
directory second. Supply both the full source commit SHA and the archive
SHA-256 for the chosen RID. Obtain those values from trusted build evidence
independent of the candidate directory's `manifest.json` and `SHA256SUMS`.

```sh
python3 packaging/verify_upgrade.py linux-x64 /path/to/baseline /path/to/candidate \
  --candidate-source-sha "$CANDIDATE_SOURCE_SHA" \
  --candidate-sha256 "$CANDIDATE_ARCHIVE_SHA256" --verify-only
```

Candidate mode verifies both archive snapshots, checks the historical
inventory relative to the baseline executable, and checks the candidate's
complete `installed_payload_file_sha256` inventory relative to the
extraction root. The baseline snapshot supplies the full inventory for
checking the native extraction, including the macOS bundle's
`Contents/Info.plist`. Both archives must use the same entrypoint and have
distinct source commits and archive digests.

`--verify-only` runs these checks on any host and leaves `lifecycle` null in
the JSON receipt. For native lifecycle verification, omit that flag and use
the matching OS and architecture with a desktop available (for example,
prefix the Linux command with `xvfb-run -a`). The verifier checks both
native extractions before the first launch, then runs product smoke across
the replacement and verifies that the external project and lock survive
replacement and removal.

### Check a candidate against a retained modern release

For each build, use a directory containing the archive, its original build
manifest, and its single-archive `SHA256SUMS`. Supply independently recorded
source commits and archive digests for both builds.

```sh
python3 packaging/verify_upgrade.py osx-arm64 /path/to/baseline /path/to/candidate \
  --baseline-source-sha "$BASELINE_SOURCE_SHA" --baseline-sha256 "$BASELINE_ARCHIVE_SHA256" \
  --candidate-source-sha "$CANDIDATE_SOURCE_SHA" --candidate-sha256 "$CANDIDATE_ARCHIVE_SHA256" --verify-only
```

Both archives use their complete installed inventories, including macOS
bundle symlinks and the installed files from a signed Windows build. Omit
`--verify-only` on a matching desktop to exercise native replacement and
project preservation.

### Check the signed Windows candidate against the public Preview 2 archive

The manual **Hosted Windows preview upgrade** workflow downloads the published
Windows x64 Preview 2 ZIP and the pinned signed candidate from its signing run.
It verifies the public baseline ZIP against a pinned release digest and derives
its file inventory from those bytes. The candidate uses its signed build
manifest and independently pinned archive digest. The workflow reports native
replacement and project preservation. Native picker and enforcement checks
have separate evidence.

To verify both archives locally, pass the Preview 2 ZIP as the earlier
argument and the candidate artifact directory as the later argument. Include
`--windows-preview-2` and both candidate pin options. Use `--verify-only`
for archive checks without a Windows desktop.

## Windows Artifact Signing candidate

Use **Sign Windows desktop candidate** in GitHub Actions and dispatch from
`main` as `nathanmcnulty`. The workflow and verifier come from the exact
dispatch commit. The product checkout is pinned separately to
the `APPROVED_SOURCE_SHA` recorded in the workflow. To sign another source
commit, review a change
to `APPROVED_SOURCE_SHA` and land it on canonical `main` before dispatching.

The signing job uses the `artifact-signing` GitHub environment. Restrict its
deployment branch to `main` so other refs cannot use the environment-based
OIDC identity. This repository's [immutable OIDC subject](https://docs.github.com/en/actions/reference/security/oidc#immutable-subject-claims)
includes the numeric owner and repository IDs. Use the exact environment
subject below when configuring the dedicated Azure identity:

| Field | Value |
| --- | --- |
| Issuer | `https://token.actions.githubusercontent.com` |
| Audience | `api://AzureADTokenExchange` |
| Subject | `repo:nathanmcnulty@6653432/defender-rsac-manager@1479046521:environment:artifact-signing` |

Grant the identity's service principal **Artifact Signing Certificate Profile
Signer** on the chosen certificate profile. The scope is
`/subscriptions/<subscription-id>/resourceGroups/<resource-group>/providers/Microsoft.CodeSigning/codeSigningAccounts/<account>/certificateProfiles/<profile>`.
See [Microsoft's role assignment guide](https://learn.microsoft.com/en-us/azure/artifact-signing/tutorial-assign-roles).

Set these variables on the `artifact-signing` environment:

| Variable | Value |
| --- | --- |
| `RSAC_SIGNING_CLIENT_ID` | Application or managed identity client ID |
| `RSAC_SIGNING_TENANT_ID` | Microsoft Entra tenant ID |
| `RSAC_SIGNING_SUBSCRIPTION_ID` | Azure subscription ID for the signing account |
| `RSAC_SIGNING_ENDPOINT` | [Regional HTTPS endpoint](https://learn.microsoft.com/en-us/azure/artifact-signing/how-to-signing-integrations) for the account |
| `RSAC_SIGNING_ACCOUNT` | Artifact Signing account name |
| `RSAC_SIGNING_PROFILE` | Certificate profile name in that account |
| `RSAC_SIGNING_PROFILE_EKU` | Expected Artifact Signing profile OID from the signing certificate's Enhanced Key Usage extension |
| `RSAC_SIGNING_SUBJECT` | Full expected signer certificate Subject DN as displayed by Windows Authenticode |

The workflow compares two unsigned publishes, signs the apphost and the
explicitly listed first-party assemblies, and verifies embedded Authenticode,
the publisher subject, the profile EKU and the timestamp. It regenerates the
file inventory and SHA256 receipt from the signed candidate and exercises
fresh extraction, same-archive replacement and portable removal. Intermediate
files stay on the runner. Private runs retain the verified signed candidate.
On the public repository, explicitly select **Upload the verified signed
archive and receipts as a workflow artifact** to retain the ZIP, manifest
and checksums. The workflow never creates a GitHub Release.

Live Azure signing and the signed portable lifecycle first passed in
[run 48670084174](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/48670084174)
against the previous source pin.

## macOS Developer ID candidate

For current-source .NET 11 candidates, run on an Apple Silicon Mac with macOS
15 or later. The `finish` phase launches the candidate to verify its native
portable lifecycle. Previously archived builds retain the OS requirements of
their original builds. The signing procedure requires Python 3.11 or later,
Apple developer tools that provide `notarytool` and `stapler`, and a desktop
session that can run native smoke. Import the **Developer ID Application**
identity and private key into the signing Mac's Keychain. Set up a local
`notarytool` Keychain profile for the same Apple Developer team using
[Apple's notarization instructions](https://developer.apple.com/documentation/security/customizing-the-notarization-workflow).
Use the certificate fingerprint from `security find-identity -v -p codesigning`
and the Team ID. The command takes neither an Apple password nor a private key.

Start from the unsigned macOS artifact produced by the bundle-layout packager.
Pin its exact build source and ZIP SHA-256. Keep the work directory private
because it contains the staged app and Apple submission logs.

```sh
python3 packaging/macos_candidate.py stage \
  --unsigned "$unsigned_artifact" --work "$signing_work" \
  --source-sha "$source_sha" --unsigned-sha256 "$macos_archive_sha256" \
  --identity "$developer_id_fingerprint" --team-id "$apple_team_id"

python3 packaging/macos_candidate.py finish \
  --work "$signing_work" --output "$notarized_candidate" \
  --notary-profile "$notary_keychain_profile"
```

`stage` signs the native binaries and app with a secure timestamp, hardened
runtime, and the apphost's JIT entitlement. `finish` submits that exact ZIP to
Apple, staples the accepted ticket, and verifies a fresh extraction of the
final ZIP before running portable replacement and removal. Use the final
`manifest.json`, archive, and checksum to prepare the release draft.

If a wait or stapling attempt fails after Apple has returned an ID, rerun
`finish` with the same work directory to resume that submission. If upload
fails before an ID is recorded, inspect the private work directory and check
the existing submission in Apple's service before starting another signing
attempt. Keep Apple's log private and review its findings before publishing.
Test the actual quarantined download on a separate clean Mac and record
native picker and recovery results against the final archive digest.

## Prepare a portable preview draft

Start with three selected portable archives and independently recorded SHA-256
pins for their exact bytes. Use the flat `SHA256SUMS` format with one line for
each archive's basename. Supply each archive's build manifest, including the
signed manifest when using a signed archive. Provide the binary build commit
and draft notes that describe the selected signing and test evidence.

```bash
python3 packaging/prepare_preview.py \
  --linux-x64 linux/DeviceControl.Desktop-linux-x64.tar.gz \
  --linux-x64-manifest linux/manifest.json \
  --osx-arm64 macos/DeviceControl.Desktop-osx-arm64.zip \
  --osx-arm64-manifest macos/manifest.json \
  --win-x64 windows/DeviceControl.Desktop-win-x64.zip \
  --win-x64-manifest windows/manifest.json \
  --pins verified-SHA256SUMS \
  --source-sha "$BINARY_BUILD_COMMIT" \
  --tag v0.1.0-preview.1 \
  --notes review/release-notes.md \
  --output preview-draft
```

The command copies and hashes each selected archive, then verifies its build
manifest against the selected source commit, platform, checksum, size, and
portable smoke result. The `assets/` subdirectory contains the archives, combined
`SHA256SUMS`, and inventory. The release notes are alongside it. Run signing
and native smoke as separate steps for the selected candidate. Review the
notes against the exact receipts before publication.

The sibling `upgrade-evidence/<rid>/` directory retains each unmodified build
manifest and a single-archive `SHA256SUMS`. Keep the complete draft directory
in durable release storage before the Actions artifacts expire. Attach only
the selected files from `assets/` to the release draft. To qualify a later
upgrade, gather the retained archive from `assets/` and the two files from
`upgrade-evidence/<rid>/` into one directory per build and platform. Use the
[retained modern release check](#check-a-candidate-against-a-retained-modern-release)
with the independently recorded source commits and archive digests.

To build the portable release archives through GitHub Actions, select the
**Desktop portable verification** workflow on the intended source ref and
enable **Upload the tested portable archives as Actions artifacts**. Successful
platform jobs upload the archive, manifest and checksums. On a public
repository the opted-in workflow artifacts are available through the run
until they expire.
Use the release assembler to verify the exact archives before attaching them
to a draft release.

### Hosted Windows native project picker pilot

Manually dispatch **Hosted Windows native project picker pilot** from canonical
`main`. It downloads the pinned signed Windows candidate and compares the full
extracted inventory before launching. The pilot requires an interactive runner
session. UI Automation targets the launched process and its owned native dialogs.
The workflow reports named pass/fail checks and removes its temporary files.

The pilot covers saving the synthetic offline sample, closing it, and reopening
it through the native project picker. It checks the reopened status, sample
JSON, and byte preservation. CSV pickers, other picker paths, and office endpoints
remain outside this pilot.

The filename resolver checks for one visible File name label and a unique
writable control to its right inside the verified dialog. A row match overlaps
more than half the height of the shorter of the label and control. A row edit
can identify its nearest ComboBox in the same dialog if that ComboBox provides
the writable ValuePattern. The pilot prefers a writable edit when both
representations are available. Discovery failures report only allowlisted counts.
