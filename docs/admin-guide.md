# Device Control Manager administrator guide

This guide uses [Preview 2](https://github.com/nathanmcnulty/defender-rsac-manager/releases/tag/v0.1.0-preview.2)
for the sample walkthrough. Use the portable app to edit local Device Control
projects and practice with synthetic data. See the [release gates](release-gates.md)
for the scope of lab verification.

## Verify and install a portable package

Download the archive and `SHA256SUMS` from the same
[GitHub release](https://github.com/nathanmcnulty/defender-rsac-manager/releases/tag/v0.1.0-preview.2).
From the download directory, run the command for your platform and compare the
printed digest with the entry for that archive in `SHA256SUMS`.
If the digests differ, stop before extracting and obtain the matching archive.

| Platform | Check the archive | Open after extracting |
| --- | --- | --- |
| Windows x64 | `Get-FileHash -Algorithm SHA256 .\DeviceControl.Desktop-win-x64.zip` in PowerShell | `DeviceControl.Desktop/DeviceControl.Desktop.exe` |
| macOS arm64 (Apple silicon) | `shasum -a 256 DeviceControl.Desktop-osx-arm64.zip` | `DeviceControl.Desktop.app` |
| Linux x64 | `sha256sum DeviceControl.Desktop-linux-x64.tar.gz` | `DeviceControl.Desktop/DeviceControl.Desktop` in a graphical session |

The archives include the .NET runtime. Check the release notes for the build
commit and signing status. Follow your organization's software trust policy if
the OS reports an unsigned or untrusted app.

On macOS, Gatekeeper may block a downloaded app that lacks Developer ID signing
or notarization. If the system blocks the preview, record the exact alert before
trying to open the app again. [Apple's guidance for downloaded apps](https://support.apple.com/en-us/102445)

Keep project files in a separate user-controlled directory. To replace a
portable copy of this same package, close the app, retain a backup of the
project, verify and extract the archive to a fresh directory, and launch that
copy before removing the old app directory. To remove the validated portable
package, close it and delete only the extracted app directory.
See [packaging evidence](../packaging/README.md)
for the scope of signing, native installers, and cross-version updates.

## Try the offline workflow

Choose **Try the offline sample** on the start screen and save it as a local
project. The sample includes a synthetic Windows practice group and example
policies for Windows and macOS. Use the example exports for practice only.

1. In **Groups**, choose **Try practice CSV**. In Preview 2, select **Preview
   rows** to see one ready, one duplicate, and one invalid row. Choose
   **Select ready rows**, **Apply selected**, and **Save**. The Windows
   practice group now includes **Sample USB**.
2. In **Policies**, select **Sample Windows policy**. Choose a policy group,
   select **Edit selected item**, and rename it. Choose **Export files** and
   save both XML files to a practice folder.
3. In **Hunting**, select **Offline sample data**. Choose **Policy impact
   preset** and **Run query**. Select the denied row and scroll to **Local deny
   draft**. Choose **Load project policies** and review the **Block media**
   rule for **Write**. Review the wider match scope before saving the local
   draft. Save the project to keep it.

The Windows practice group is an inventory group. Adding Sample USB to that
group leaves the example policy's removable-media match criteria intact. A
saved Hunting draft records a review in the project. Policy edits and export
are separate actions.

**On main after Preview 2:** Practice CSV opens to the preview immediately.
The selected policy item stays in view after editing. A denied result offers
**Go to draft review**, which opens the local draft controls.

### Practice with separate input files

1. Choose **New project** and save it in a folder for your work. Select
   **Windows** as the active platform. In **Groups**, choose **Add group**
   and create an inventory group.
2. With that group selected, choose **Import CSV** and open the
   [synthetic inventory](examples/preview-inventory.csv). Choose
   **Independent inventory** and map the Name, Vendor, Product, and Serial
   columns. Choose **Preview rows**. Expect one ready row, one duplicate,
   and one invalid row.
3. Choose **Select ready rows**, then **Apply selected**. To reuse inventory
   through a duplicate row, select that row individually. For this exercise,
   apply just the ready row. Save, close, and reopen the project. The group
   should contain one device named **Sample USB**.
4. In **Policies**, import the synthetic Windows pair
   [Groups XML](examples/preview-groups.xml) and
   [PolicyRules XML](examples/preview-rules.xml). In **Hunting**, run the
   **Policy impact preset** with **Offline sample data** selected.
   Select the denied row, load the project policies, and review a local draft
   against the **Block media** rule for the **Write** operation.

## Create, edit, and reopen a project

Create or open a `.dcproject` file. Pick Windows or macOS explicitly in each
workflow. Opening a project leaves the file unchanged. Version 1 projects
upgrade to version 2 on save. If the project file changes on disk while you
are editing, **Save** reports a conflict.

Saving a newly reviewed draft writes format 3.
Older apps cannot open format 3. To keep the original file in its earlier
format, choose **Save a copy** before saving the new draft. Use the same
action to keep your edits when **Save** reports a conflict. Choose a new
file and the app switches to it after saving. See the [published preview evidence](release-gates.md#published-preview-2).

1. In **Groups**, choose a platform group and import CSV. Map Name, Vendor and
   Product, plus Serial when available. Review invalid and duplicate rows.
   Select the rows to apply. A selected duplicate reuses the inventory identity
   and adds group membership once.

   Leave **CSV origin** set to **Unclassified** unless you know the file came
   from **Independent inventory**.
   Hunting exports with the reserved provenance header retain
   their Hunting restrictions under either choice. Hunting and unclassified
   rows require macOS field validation before import. If a serial may have
   been spreadsheet-escaped, use the original source value.
   Unclassified CSV and CSV with the Hunting provenance header require unique
   column names, including unmapped columns. Header comparison trims surrounding
   whitespace and uses ordinal case-insensitive matching. Unmarked independent
   inventory requires uniqueness only for the columns you map.
2. In **Policies**, import a Windows Groups and PolicyRules XML pair, macOS
   JSON, or a macOS mobileconfig for the selected platform. Review references
   and validation before export. Rule reference fields accept commas or
   newlines. Confirm that the exported files belong to the same policy revision.
   If an imported policy has several errors, correct its source files and
   import the corrected policy as a new copy. You can also remove the invalid project copy if it has no reviewed drafts.
3. In **Hunting**, use the bundled synthetic presets to practice filtering and
   exporting results. To create a local deny draft, select Windows, import a
   Windows policy with an applicable deny rule, and select a deny event.
   Review the target policy, affected rule, operation, and specific identifier.
   Confirm the wider match scope before creating the draft. Save and reopen
   the project to check inventory, policy references, and the local draft.

Choose **View reviewed drafts** in **Policies**.
A stale review means the
policy payload differs from the reviewed revision, even if only formatting
changed. Review the current policy again before relying on that draft. Older
drafts have no recorded revision and remain marked as unavailable. New drafts
store SHA-256 digests of the policy and hunting evidence alongside the review
details. The project does not include the raw query or response.

If paired Windows XML export reports a partial publication, preserve the files
at both destinations and any backups named in the message. Restore originals
from backups where they exist. On a first export, there may be a partial output
and no original to restore. Re-export both files to fresh paths and validate the
new pair using the [native lab procedure](release-gates.md#native-validation).
See the [export rollback details](../app/DeviceControl.Desktop/README.md#native-ui-regression-harness)
for how the app handles occupied destinations.

## Create a Windows policy group from inventory

In current-source builds, open a Windows policy that passes offline checks and
choose **Create group from inventory**. Select one removable-media device and
confirm the name and criteria. The resulting group requires all three conditions
to match: removable media, the displayed USB vendor/product pair, and the
displayed literal serial number. Devices without a usable serial cannot be
selected for creation.

Save the project to keep the group. If you want a rule to use it, edit that
rule’s group references deliberately. Later inventory changes do not update the
policy group. Use the [native lab procedure](release-gates.md#native-validation)
to verify the device matches in Defender.

## Review and hand off a policy

Available in current source after Preview 2.

1. Select a group or rule in **Policies** to review matching conditions,
   named group references, and configured operations. Scroll to **Source**
   for the XML or JSON and any additional conditions.
2. Before editing, select a policy that passes offline checks and choose
   **Create working copy**. Accept or edit the suggested label, then select
   **Create copy**. The new policy is selected immediately. Its Windows XML
   pair, macOS JSON, or macOS configuration profile starts with the same
   contents as the original. Reviewed Hunting drafts stay with the original.
   Select **Cancel** to leave the project as it was. Save the project to keep
   the copy. This action is entirely local.
3. Use **Edit selected item** to add or remove included and excluded groups
   by name. The advanced ID fields remain available for direct edits.
4. With the working copy selected, choose **Compare** and select the original
   as the baseline. You can also import a baseline in the same format. Inspect
   the differences before choosing **Export compared handoff**. For an export
   without a baseline, choose **Export handoff** from the Policies view.
5. Choose a parent folder. The app creates a new handoff folder with the
   policy files, `Review.md`, and `manifest.json`. Follow the native
   validation steps in the report. If the app reports an incomplete handoff,
   start a fresh export.

From a source checkout with Python 3.9 or later, run the
[handoff verifier](../packaging/verify_policy_handoff.py) against the exported
folder:

```sh
python3 packaging/verify_policy_handoff.py "/path/to/Policy-handoff"
```

The verifier checks the policy files and review report against the manifest.
For a handoff you receive, ask the sender to share the printed manifest digest
separately and pass it as `--manifest-sha256`. This lets you check the exact
manifest the sender reviewed.

**Offline checks passed** describes the checks the app can run locally.
Validate the files and confirm endpoint behavior separately before relying
on the policy. Review what the policy payload itself contains before sharing
the handoff.

## Preview an Intune fixture offline

1. In **Policies**, select the active platform to match the fixture, then choose
   **Preview Intune fixture (offline)** and open a local JSON file that follows
   the [Intune fixture format](../app/DeviceControl.Desktop/IntuneFixture.md).
2. Review the source tenant, resource ID, and applicable template or definition
   ID as fixture-supplied provenance. Read the reported assignments and scope
   tag IDs; missing scope metadata is unknown. The preview does not establish
   effective targeting (group membership, filter results, or delivery). Windows
   reference semantics and XML mapping are also unknown.
3. Windows profiles and reusable settings are preview-only. For an eligible
   macOS configuration with a project open, select **Confirm local macOS
   import** to add the full mobileconfig to that local project. The project
   retains the exact mobileconfig source, and the import is persisted only when
   you select **Save**. **Close preview** leaves the project unchanged.

## Use bundled Hunting presets

Hunting opens with **Offline sample data** selected. Use **Discovery
preset** or **Policy impact preset** to work with synthetic data.

## Opt in to live Hunting in a lab

Live Hunting is available for lab evaluation. End-to-end live qualification
remains open.

1. In **Hunting**, select **Live Microsoft Graph (read-only)**.
2. Enter the intended tenant's non-empty, hyphenated GUID. Enter the absolute
   path to a trusted PowerShell 7 or later (`pwsh`) executable. That executable
   must be able to load `Microsoft.Graph.Authentication` 2.37.0 or later.
3. Review the KQL and interval, then explicitly select **Run live query**.
   The shipped helper can open a browser for delegated
   `ThreatHunting.Read.All` sign-in in the public Microsoft cloud. The account
   needs tenant consent and Defender hunting access. **Cancel** stops the
   helper. The browser may stay open.

A failed live run shows a diagnostic and leaves results empty, with no
fallback to embedded data. A successful query may return zero matching rows.

The Intune bridge uses offline fixtures. The live Graph authentication, policy
enforcement, and Intune apply gates remain open. See the
[release gates](release-gates.md) for the required evidence.

## Verify an installed copy

Run the installed executable with
[`--smoke`](../app/DeviceControl.Desktop/README.md#packaged-smoke)
in a graphical session, with `DEVICECONTROL_SMOKE_PROJECT_DIR` set to an
absolute, dedicated external directory. Require these complete stdout lines in
order, including the final standalone marker, and require exit code 0.

```text
DESKTOP_SMOKE_OK Groups
DESKTOP_SMOKE_OK Policies
DESKTOP_SMOKE_OK Hunting
DESKTOP_SMOKE_OK CSV
DESKTOP_SMOKE_OK ProjectReopen
DESKTOP_SMOKE_OK
```

After the first successful smoke, record SHA-256 fingerprints for
`offline-smoke.dcproject` and its sibling `offline-smoke.dcproject.lock`.
Repeat smoke after portable replacement and compare both fingerprints to that
baseline. Remove the app directory and compare both fingerprints again.
