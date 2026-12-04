# Device Control Manager administrator guide

The private v1 candidate is the Avalonia portable desktop application. The
[release gates](release-gates.md) define the evidence required before publication.
The [candidate validation run](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46632867778)
built commit `224e33873d778e04578096cb3fa6e1a98db04522`.
The installation and smoke instructions below apply to that historical package.
The project workflows apply to the candidate unless marked as current source.
Current-source instructions describe the desktop at `d5189ca`. Final release
commit and artifact selection remain open.

## Verify and install a portable package

Use the private release or authorized Actions artifact for your platform.
Choose Windows x64, macOS arm64, or Linux x64. Verify the archive digest against
its supplied `SHA256SUMS` and the source commit in `manifest.json` before
extracting. Run `DeviceControl.Desktop.exe` on Windows, the extracted app on
macOS, or `DeviceControl.Desktop` in a Linux graphical session. Preserve normal
OS trust and quarantine controls.

Keep project files in a separate user-controlled directory. To replace a
portable copy of this same package, close the app, retain a backup of the
project, verify and extract the archive to a fresh directory, and launch that
copy before removing the old app directory. To remove the validated portable
package, close it and delete only the extracted app directory. Each hosted runner built its own platform archive and reused that archive
for the replacement check. See [packaging evidence](../packaging/README.md)
for the scope of signing, native installers, and cross-version updates.

## Create, edit, and reopen a project

Create or open a `.dcproject` file. Pick Windows or macOS explicitly in each
workflow. Version 1 projects open in place and upgrade to version 2 when saved.
Keep a backup before upgrading.

1. In **Groups**, choose a platform group and import CSV. Map Name, Vendor and
   Product, plus Serial when available. Review invalid and duplicate rows.
   Select the rows to apply. A selected duplicate reuses the inventory identity
   and adds group membership once.

   **Current source only.** Commit `34ffd9c` added the **CSV origin** selector
   and provenance checks after the candidate build. Leave it set to
   **Unclassified** unless you know the file came from **Independent inventory**.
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
3. In **Hunting**, use the bundled synthetic presets to practice filtering and
   exporting results. To create a local deny draft, select Windows, import a
   Windows policy with an applicable deny rule, and select a deny event.
   Review the target policy, affected rule, operation, and specific identifier.
   Confirm the wider match scope before creating the draft. Save and reopen
   the project to check inventory, policy references, and the local draft.

If paired Windows XML export reports a partial publication, preserve the files
at both destinations and any backups named in the message. Restore originals
from backups where they exist. On a first export, there may be a partial output
and no original to restore. Re-export both files to fresh paths and validate the
new pair using the [native lab procedure](release-gates.md#native-validation).
See the [export rollback details](../app/DeviceControl.Desktop/README.md#native-ui-regression-harness)
for how the app handles occupied destinations.

## Preview an Intune fixture offline

**Current source only.** Commit `22f2785` added the desktop offline preview
and local macOS import controls after the candidate build.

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

## Opt in to live Hunting

**Current source only.** Commit `7fe294c` added the Hunting source selector
and live query controls after the candidate build. The candidate runs the
bundled synthetic presets directly. In current source, Hunting opens with
**Embedded fixtures (offline)** selected. Use **Discovery preset** or
**Policy impact preset** to work with synthetic data.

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
