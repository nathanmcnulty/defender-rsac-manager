# Device Control Manager desktop

Build or run `DeviceControl.Desktop.csproj` with the .NET 10 SDK pinned in [global.json](../../global.json). Create or open a local `.dcproject` file and explicitly select Windows or macOS. The desktop reads project versions 1 through 3. A regular save upgrades version 1 to version 2. Saving a new reviewed draft uses version 3, which older apps cannot open. Use **Save a copy** to preserve the original.

- Choose **Try the offline sample** on the start screen to create a local practice project. It includes both platforms, example policies, and a built-in CSV exercise. [Walk through the sample](../../docs/admin-guide.md#try-the-offline-workflow).
- In **Groups**, create a group for the selected platform. Shared inventory can belong to groups on either platform. Choose a group, import a CSV, map name/vendor/product and optionally serial, preview, and check the rows to apply. Invalid rows are disabled. Selecting a duplicate reuses the same inventory identity and adds membership once.
- In **Policies**, choose a format and import a Windows XML pair, macOS JSON or a macOS mobileconfig for the active platform. Use **Edit label** to distinguish imports with the same filename, then save the project. This replaces the local name shown in Policies and Hunting and used in suggested export filenames. Policy contents and review validity stay unchanged. Inspect, edit and export validated policy groups and rules. References belong to the imported policy package. Inventory groups are managed in Groups. Reviewed Hunting drafts are listed under their local policy.
- In **Hunting**, the default source is **Offline sample data**. Run the unchanged Discovery or Policy impact preset, inspect the results, and export filtered results. Select a row and platform to review an inventory candidate and apply it to a group on that platform. For a deny event, load targets from imported Windows policies on the active platform, select the affected rule and operation, review the match evidence, and confirm the local draft. Save the project to keep changes.

To opt in, select **Live Microsoft Graph (read-only)** and enter the intended tenant's non-empty, hyphenated GUID and the absolute path to a trusted PowerShell 7 or later (`pwsh`) executable with `Microsoft.Graph.Authentication` 2.37.0 or later available. Review the KQL and interval, then select **Run live query**. The shipped helper can open a browser for delegated sign-in. See the [administrator guide](../../docs/admin-guide.md#opt-in-to-live-hunting-in-a-lab) for access and cancellation details and the [release gates](../../docs/release-gates.md) for open validation requirements.

Use **Ctrl+F** to focus the shared inventory search in Groups, the policy item
search in Policies, or the results filter after running a Hunting query.
Use **Ctrl+1** for Groups, **Ctrl+2** for Policies, and **Ctrl+3** for Hunting.
On macOS, use Command in place of Ctrl for these shortcuts.

## Packaged smoke

Run the installed `DeviceControl.Desktop` executable with only `--smoke` in a graphical session. On Linux, an Xvfb session can supply the display. On macOS, invoke the executable inside `.app/Contents/MacOS`. Wait for the process and capture stdout, stderr and exit code.

Set `DEVICECONTROL_SMOKE_PROJECT_DIR` to an absolute, dedicated directory outside the installed payload. It may be absent or empty on first launch. The first invocation creates and saves `offline-smoke.dcproject` and the store's sibling lock file, then closes and reopens the project. Subsequent invocations verify the existing synthetic project without changing its contents. Without the variable, smoke uses a temporary directory and removes it after the check.

Successful stdout contains these complete lines in order and exits 0.

```text
DESKTOP_SMOKE_OK Groups
DESKTOP_SMOKE_OK Policies
DESKTOP_SMOKE_OK Hunting
DESKTOP_SMOKE_OK CSV
DESKTOP_SMOKE_OK ProjectReopen
DESKTOP_SMOKE_OK
```

A smoke failure emits `DESKTOP_SMOKE_FAILED` with a diagnostic on stderr and exits 1. Invalid arguments exit 2. The optional `--smoke-fixtures` command checks the shared workflows without opening a desktop window.


## Native UI regression harness

Run `dotnet run --project tests/DeviceControl.Desktop.UiFixtures -c Release` from the repository root in a graphical session. The harness drives the Avalonia edit and project dialogs and the save, close, reopen and export buttons. It scripts file-picker results and injects a filesystem publication error. The packaged smoke and this UI harness run separately.

Windows XML export collects both local file paths before staging the files. It compares existing file identities and parent directory identities, including hard links and local Windows drive aliases. It rejects final-component symlinks and case-equivalent destinations. After a publication failure, rollback restores original files to empty destinations with an atomic no-overwrite move. Filesystems without that operation cannot publish the files. If a destination remains occupied, rollback leaves that file in place and reports the retained original backup path. Inspect the current files and the reported backups before retrying the export.

A partial export can therefore leave one newly published file alongside one restored original, even when no other process modified either file. Rollback leaves published destinations in place and restores only to a vacant path. This recovery does not cover process or machine crashes.

Use trusted destination directories for policy and Hunting CSV exports. Open handles keep staged, selected, and displaced file identities from being recycled while publication or recovery checks are in progress. Native moves reject an occupied target atomically. Source identity checks are separate observations from the move. Directory paths, file names, and file contents can change between observations or after the final check. Treat recovery paths in status messages as observations and inspect them before using them.
