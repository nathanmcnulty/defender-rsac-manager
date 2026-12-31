# Device Control Manager administrator guide

The portable installation steps below cover Preview 4. Start with the
[five-minute offline policy review](quickstart.md), or use the
[Preview 2 offline sample instructions](https://github.com/nathanmcnulty/defender-rsac-manager/blob/v0.1.0-preview.2/docs/admin-guide.md#try-the-offline-workflow)
if you downloaded Preview 2. See the [release gates](release-gates.md) for the scope of
lab verification.

For current-source .NET 11 portable builds, Windows and Linux x64 require an
x86-64-v2 CPU and an OS supported by .NET 11. macOS arm64 requires Apple silicon
and macOS 15 or later. [Current-source portable requirements](../packaging/README.md#current-source-build-and-portable-requirements)

## Verify and install a portable package

Download the archive and `SHA256SUMS` from the same
[GitHub release](https://github.com/nathanmcnulty/defender-rsac-manager/releases/tag/v0.1.0-preview.4).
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

The same steps apply to [Preview 4](https://github.com/nathanmcnulty/defender-rsac-manager/releases/tag/v0.1.0-preview.4)
and current-source builds. They use the Windows sample and its **Propose
exception** action.

1. On the start screen, choose **Try the offline sample** and save it to a new
   local project file. Keep **Windows** selected. The sample includes the
   **Sample Windows policy** with the **Block media** Write deny rule.
2. In **Hunting**, select **Offline sample data**, choose **Policy impact preset**,
   and select **Run query**. Select the first row, which has verdict **Deny**,
   and choose **Go to draft review**. Select **Sample Windows policy**,
   **Block media**, and **Write**. Choose **Review draft**, confirm the evidence,
   and choose **Save local draft**.
3. Choose **Open target policy** to open its reviewed drafts in **Policies**.
   You can also select **Sample Windows policy** and choose **View reviewed
   drafts**. Select the current review and choose **Propose exception**.
   You can also use **Tab** to focus the reviewed drafts list and the arrow keys
   to select a review.
   Verify the source, rule, Write mask 18 (disk and file-system Write), and all
   four literal criteria. The sample matches `RemovableMediaDevices`,
   `USBSTOR\DISK&VEN_SYNTH&PROD_PRACTICE&REV_1.00\SYNTHETIC1&0`,
   VID/PID `1234_ABCD`, and serial `SYNTHETIC1`. The same-model control has the
   same VID/PID and a distinct path and serial ending in `SYNTHETIC2&0` and
   `SYNTHETIC2`. Review the returned observation counts and choose **Create working copy**.
4. The comparison opens with **Sample Windows policy** selected as the baseline.
   Check for one added group and one modified rule. Under the rule’s **After**
   details, confirm that **Excluded groups** lists the new group. This is the
   `ExcludedIdList` in the exported XML. Endpoint policy may still deny Write.
   Close the comparison and **Save** to keep the
   copy. Reopen the project and select **Sample Windows policy (reviewed
   exception)** → **Compare**, then select the original baseline again.
5. Choose **Export compared handoff** and pick a local parent folder.
   Give the recipient the complete handoff directory. From a checkout with the
   verifier, run the command below against that directory. Check the successful
   verification and read the included review report.

   ```sh
   python3 packaging/verify_policy_handoff.py "/path/to/Policy-handoff"
   ```

The proposal accepts a current, bound review of a simple unconditional Deny rule
covering only Read, Write, or Execute. The rule must include only a group matching
all removable media and have no existing exclusions. Older reviews and reviews
with inconsistent local evidence binding can still be opened. Use Hunting to review
the event again for a proposal. The local digest checks consistency between saved
fields. It provides no authentication of the event, hardware, or project author.

The supported path subset follows the documented Defender USBSTOR Disk example.
It uses `USBSTOR\DISK&VEN_<vendor>&PROD_<product>&REV_<revision>\<serial>&0`.
The three model fields permit ASCII letters, digits, underscores, periods, and
hyphens, with respective limits of 8, 16, and 4 characters. Each must contain an
alphanumeric character. The first-slot suffix is literal. The serial must be 4–64
ASCII letters or digits and cannot consist of one repeated character. It must agree
with the separately reported `MediaSerialNumber`. The selected row must also
report unambiguous four-hex-digit `MediaVendorId` and `MediaProductId` and an
endpoint `DeviceId`. Wildcards, location-generated paths, and other enumerator
forms are unsupported. No identity is filled in from another row or inventory.

The review distinguishes repeats of the tuple on one endpoint from a same-model
device with a different path and serial. Reuse of the path or serial with conflicting
or incomplete data or a different endpoint blocks the proposal. Counts describe
the returned rows. Cloned or reused hardware IDs outside those results could still
match, and other rules or default enforcement may still deny the operation.
The project keeps historical reviews. A saved, bound conflict for the same rule,
operation, and policy revision blocks proposals for the affected event or device,
including when you select an earlier review. Investigate the conflicting telemetry
before proposing an exception.

The bundled Windows groups file uses the Defender Group Policy `PolicyGroups`
root and explicit `Type="Device"`. When proposing from a compatible imported
`Groups` file, the preview discloses that the detached copy uses `PolicyGroups`.
Existing group elements are preserved. The new exception group uses explicit
`Type="Device"`. Run the native parser on the exact exported pair before lab use.
[Microsoft Defender Group Policy XML format](https://learn.microsoft.com/en-us/defender-endpoint/device-control-configure#define-device-control-groups-in-group-policy)

[Defender rule and group semantics](https://learn.microsoft.com/en-us/defender-endpoint/device-control-policies) ·
[Hunting event fields](https://learn.microsoft.com/en-us/defender-endpoint/device-control-report) ·
[Windows instance IDs and location information](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/instance-ids) ·
[USBSTOR identifiers](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/identifiers-generated-by-usbstor-sys)

#### Windows lab validation

[Reviewed exception pilot qualification and open gates](release-gates.md#reviewed-exception-pilot)

Use a disposable, isolated Windows Defender Device Control lab with an Allow default,
removable-media control enabled, and two scratch USB drives of the same model.
In Device Manager, record a full serial-backed USBSTOR instance path, serial, and
VID/PID for each drive. Verify that the drives share VID/PID but have different
literal paths and serials. Use a fresh reviewed deny event for the selected drive
or substitute the measured path, serial, and VID/PID for both drives in the
[offline fixture](../core/dotnet/DeviceControl.Hunting/tests/Fixtures/policy-impact.json)
in a lab-only build. Keep a snapshot to restore the lab.

1. In **Policies**, select the original **Sample Windows policy** and choose
   **Export files**. Save both XML files to a baseline folder. Generate the
   candidate via the walkthrough and export the compared handoff to a separate
   folder. The desktop simulation and recipient verifier cover this workflow.
2. For **native parser qualification**, run the two
   `MpCmdRun.exe -DeviceControl -TestPolicyXml` commands from the handoff report
   against the baseline pair and the candidate pair. Record Defender platform
   version, output, and exit codes.
3. For **native enforcement**, use a separately authorized lab policy change.
   Under the baseline, verify both the selected and same-model control drives
   deny Write. Under the candidate, verify the selected drive can create and
   save a scratch file, and the same-model control still denies Write. For each
   drive, record read and execute results before and after using known lab-safe
   files. Save drive paths, Defender events, and results, then restore the snapshot.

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

## Start a Windows policy without XML

In Preview 4 or later, you can turn a blank project and an inventory CSV into a
Windows policy handoff. Use the [practice CSV](examples/preview-inventory.csv)
to try the steps with synthetic devices.

1. Choose **New project** and save it. In **Groups**, set **Platform** to
   **Windows**, then choose **Add group**. Select that inventory group and
   choose **Import CSV**. Review any suggested columns and map the remaining
   fields. Use **Name**, **Vendor ID**, **Product ID**, and **Serial number**.
   Choose **Preview rows**, then select the ready device and
   choose **Apply selected**. The inventory supplies identifiers for the later
   policy edit.
2. In **Policies**, choose **Create Windows starter**. The starter denies device
   and file-system writes for all removable media. It adds no rule entries for
   read or execute. Other endpoint policies and defaults still apply.
3. Keep **Removable media write block** as the baseline. Choose **Create working
   copy** and name the copy. In the copy, choose **Create group from inventory**,
   select the imported drive, and review its USB identifiers and serial before
   choosing **Create group**. The rule continues to use its original group
   until you edit it.
4. Select **Block writes to removable media** and choose **Edit selected item**.
   Under **Included groups**, choose the new group and select **Use only this
   group**. In Preview 4, choose **Add group** for the new group, then choose
   **All removable media** and select **Remove group**. Check that only the
   new group is listed, then choose **Apply**.
5. Choose **Compare** and select the original starter. Check for one added group
   and one modified rule, with **Included groups** changing from **All removable
   media** to the new group. Choose **Export compared handoff**, then save the
   project. Run the [recipient verifier](#review-and-hand-off-a-policy) and use
   the native lab steps in the report before applying the policy.

See [Microsoft’s device control policy reference](https://learn.microsoft.com/en-us/defender-endpoint/device-control-policies)
and the [GPO group examples](https://github.com/microsoft/mdatp-devicecontrol/tree/main/windows/device/Group%20Policy)
for the Windows group, rule, and access-mask conventions.

## Start a macOS policy without JSON

Available in current-source builds.

1. Open or create a project, select **macOS**, and open **Policies**.
2. Choose **Create macOS JSON starter** and review the scope before selecting
   **Create starter**. The template adds one rule denying writes to the
   entire removable-media class. It enables removable-media Device Control
   and sets default enforcement for unmatched operations to Allow.
3. Save the project. Use **Create working copy** to keep the starter as a
   baseline. In the copy, choose **Create group from inventory** and select
   a device with USB vendor and product IDs and a literal serial number.
   Review the preview, then create the group. The rule still has its
   original scope until you edit it.
4. Select the write-block rule and choose **Edit selected item**. Under
   **Included groups**, choose the new group, select **Use only this group**,
   then select **Apply**. Save and **Compare** against the starter. Use
   **Export compared handoff** to package the JSON, report, and checksums.
5. Verify the handoff offline, then validate the JSON on an isolated test
   Mac with Defender before evaluating deployment and endpoint behavior.
   [Microsoft's native policy validation instructions](https://learn.microsoft.com/en-us/defender-endpoint/mac-device-control-configure#create-and-validate-the-device-control-policy)

## Create a Windows policy group from inventory

In Preview 4 or later, open a Windows policy that passes offline checks and
choose **Create group from inventory**. Select one removable-media device and
confirm the name and criteria. The resulting group requires all three conditions
to match: removable media, the displayed USB vendor/product pair, and the
displayed literal serial number. Devices without a usable serial cannot be
selected for creation.

Save the project to keep the group. If you want a rule to use it, edit that
rule’s group references deliberately. Later inventory changes do not update the
policy group. Current-source builds also support macOS JSON and
mobileconfig. The macOS group requires the removable-media class and separate
vendor ID, product ID, and serial-number matches. Use the [native lab procedure](release-gates.md#native-validation)
to verify the device matches in Defender.

## Review and hand off a policy

Available in Preview 4 or later.

1. Select a group or rule in **Policies** to review matching conditions,
   named group references, and configured operations. Scroll to **Source**
   for the XML or JSON and any additional conditions.
   A Windows document warning names any file with root-level XML the inspector
   leaves uninterpreted. Review the full file in the handoff.
   Current-source builds show the configured macOS default enforcement for
   JSON policies and configuration profiles. **Unspecified** means the policy
   omits the setting. The inspector also lists explicitly enabled or disabled
   device features. Compare and the handoff report show changes to those
   settings, including when a switch is added or removed.
   The macOS rule inspector also shows each entry’s device type, operations,
   audit action, and configured options.
   The macOS group inspector keeps nested matching conditions together and
   shows referenced policy groups by name and ID.
2. Before editing, select a policy that passes offline checks and choose
   **Create working copy**. Accept or edit the suggested label, then select
   **Create copy**. The new policy is selected immediately. Its Windows XML
   pair, macOS JSON, or macOS configuration profile starts with the same
   contents as the original. Reviewed Hunting drafts stay with the original.
   Select **Cancel** to leave the project as it was. Save the project to keep
   the copy. This action is entirely local.
   If the inspector shows **Legacy Groups root**, use **Create PolicyGroups
   copy** to adopt the root documented for Group Policy. The original stays
   in the project, and the copy keeps the same group definitions and Rules
   XML. Validate the export against the Defender version you plan to use.
3. Use **Edit selected item** to add or remove included and excluded groups
   by name. The advanced ID fields remain available for direct edits.
4. With the working copy selected, choose **Compare** and select the original
   as the baseline. You can also import a baseline in the same format. In
   current-source builds, use **Source** to review both versions of a changed
   group, rule, or exported file. This includes document-wide settings and
   changes to the XML root. Review the differences before
   choosing **Export compared handoff**. For an export without a baseline,
   choose **Export handoff** from the Policies view.
5. Choose a parent folder. The app creates a new handoff folder with the
   policy files, `Review.md`, and `manifest.json`. A compared report
   identifies the baseline revision and summarizes changed group references.
   Follow the native validation steps in the report. If the app reports an incomplete handoff,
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
