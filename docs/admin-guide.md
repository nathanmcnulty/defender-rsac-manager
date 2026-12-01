# Device Control Manager administrator guide

The private v1 candidate is the Avalonia portable desktop application. The
[release gates](release-gates.md) define the evidence required before publication.
The [candidate validation run](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46632867778)
built commit `224e33873d778e04578096cb3fa6e1a98db04522`.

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
package, close it and delete only the extracted app directory. The hosted
checks covered the same archive on each runner. See [packaging evidence](../packaging/README.md)
for the scope of signing, native installers, and cross-version updates.

## Create, edit, and reopen a project

Create or open a `.dcproject` file. Pick Windows or macOS explicitly in each
workflow. Version 1 projects open in place and upgrade to version 2 when saved.
Keep a backup before upgrading.

1. In **Groups**, choose a platform group and import CSV. Map Name, Vendor and
   Product, plus Serial when available. Review invalid and duplicate rows.
   Select the rows to apply. A selected duplicate reuses the inventory identity
   and adds group membership once.
2. In **Policies**, import a Windows Groups and PolicyRules XML pair, macOS
   JSON, or a macOS mobileconfig for the selected platform. Review references
   and validation before export. Rule reference fields accept commas or
   newlines. Confirm that the exported files belong to the same policy revision.
3. In **Hunting**, use the bundled synthetic presets to practice filtering,
   export and creating a local review draft. Review the target policy, rule,
   operation, and specific identifier before confirming. Save and reopen the
   project to check inventory, policy references, and the local draft.

If paired Windows XML export reports a partial publication, keep the displayed
backup path and inspect both destinations. Recover the original pair before
using the files. Validate the final exports using the [native lab procedure](release-gates.md#native-validation).
The candidate's Hunting presets and Intune bridge use offline fixtures.
Live Graph authentication, policy enforcement and Intune apply require the
separate release evidence in the contract.

## Verify an installed copy

Run the [documented packaged smoke](../app/DeviceControl.Desktop/README.md#packaged-smoke)
in a graphical session, with `DEVICECONTROL_SMOKE_PROJECT_DIR` set to an
absolute, dedicated external directory. Verify all five markers and exit 0.
Repeat after portable replacement, then confirm that removing the app
directory leaves the external project and lock fingerprints intact.
