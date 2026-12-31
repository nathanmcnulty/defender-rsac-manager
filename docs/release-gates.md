# Release gates

Close a gate by recording the tested commit, platform and version, observable outcome, and private evidence link. Use disposable lab targets for live checks. Record interrupted or unavailable runs with the reason and leave their gates open.

The public preview covers the portable offline app. Record its exact source,
archive digests, portable smoke results, and signing status. In the release
notes, say which native picker workflows were verified and list any gaps.
Live Graph and Hunting, Intune writes and recovery, and Defender enforcement
are separate lab qualifications.

| Gate | Evidence required | Status |
| --- | --- | --- |
| Desktop framework | Same 10,000-device workflow on packaged Tauri and Avalonia builds on Windows, macOS, and Linux. Record package bytes, cold startup, whole process-tree memory, and import and filter timings. Record unavailable measurements separately. | Avalonia selected. Comparable macOS total memory remains open. [Decision and evidence](desktop-framework.md) |
| Packages and smoke | Launch the release-candidate portable archive and exercise Groups, Policies, Hunting, CSV and project reopen on each OS. Verify the external smoke project survives replacement and portable removal. Record the runner or host and archive checksum. | See [.NET 11 Preview 4](#net-11-preview-4) for the latest archive and lifecycle results. |
| Local projects and CSV | Map a CSV, review invalid and duplicate rows, add selected devices to a group in each platform, save, close, and reopen the project. Check that references and unrelated data survive. | Linux native pickers passed for [.NET 11 Preview 4](#net-11-preview-4). Windows and macOS picker walkthroughs remain open. [Earlier picker evidence](#offline-review-candidate) |
| Windows XML | Import and export the groups and rules with GUIDs and references intact. Capture MpCmdRun validation for both exported files on a disposable Windows lab device. | Defender accepted the exact XML from the [reviewed exception pilot](#reviewed-exception-pilot) and the [current-source Linux guided starter handoff](#current-source-guided-windows-starter-on-linux). Earlier guided starter exports and endpoint enforcement remain open. |
| macOS local formats and enforcement | Validate v2 JSON against the Microsoft schema, round trip the mobileconfig and confirm unrelated settings survive, load the profile on the disposable onboarded Mac, and observe one allowed and one denied operation. | The selected Linux package passed independent schema and XML plist checks of its exported macOS formats. Native macOS checks, profile application, and enforcement remain open. |
| Graph authentication | Test browser authorization code with PKCE and loopback on all three OSes using the authorized tenant and the default Graph PowerShell client, Microsoft Graph Command Line Tools (14d82eec-204b-4c2f-b7e8-296a70dab67e). Check delegated scopes, MFA and Conditional Access. Record successful `form_post` evidence separately from whether Microsoft’s February 23, 2027 service enforcement was in effect. The announced browser response requirement applies to the default client; customer-owned registrations are excluded. If the direct gate fails, verify the process-scoped PowerShell 7 helper with Microsoft.Graph.Authentication 2.37 or later. | Open |
| Live hunting and exception draft | Execute the Graph v1 hunting presets in the lab, and record a known lab deny event. Require the applicable preset and its exported CSV to contain that event’s device, operation and rule, then convert the same row to a local draft with a target, affected deny rule, operation, specific identifier and wider-match confirmation. | Open |
| Windows Intune | Import native Windows profiles and reusable groups. Preview then create and update disposable, unassigned resources and verify read-back. Check both clone-for-profile and in-place behavior. | Open |
| macOS Intune | Import a custom macOS configuration. Preview then create and update a disposable, unassigned configuration and verify read-back, including unrelated settings and scope tags. | Open |
| Intune failure recovery | Verify shared-use warnings, stale-edit rejection, snapshots, stopping on partial failure, and reconciliation after uncertain create. Interrupt one multi-write run, reconcile which writes landed, exercise the documented recovery, and check resulting resources and references by read-back. Keep live write targets disposable. Read back assignments and require an empty collection before each live update and after each live creation, update, or recovery. Run Windows and macOS assigned-profile fixture updates with nonempty known assignments and assert identical before and after assignments. | Open |
| Public preview | Verify the release's source commit, platform archives, checksums and signing status. Review the administrator guide and release notes against those artifacts. | [Preview 4 published](#net-11-preview-4). Native picker and lab qualifications for stable release remain separate. [Preview 2 evidence](#published-preview-2) |

## .NET 11 Preview 4

[Preview 4](https://github.com/nathanmcnulty/defender-rsac-manager/releases/tag/v0.1.0-preview.4) uses product source
`aa0f788e8e1862548a87a006d2f2ec7bffa47152` and bundles .NET runtime 11.0.1.
[Portable smoke](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52213929275)
passed on Linux, macOS and Windows. The [Windows signing run](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52214225394)
verified 12 timestamped signatures and ran smoke on the repacked signed archive.
macOS is unsigned and unnotarized. The release includes `SHA256SUMS` for the
three exact archives.

Preview 2 replacement preserved the synthetic project and lock on Linux x64
and macOS arm64. The exact Linux archive also passed native GTK project save
and reopen, selective CSV import, and compared handoff export. The independent
recipient verifier accepted all three handoff files. Windows and macOS native
picker walkthroughs and endpoint enforcement for these archives remain open.

## Current-source Avalonia 12 Linux qualification

The local self-contained Linux x64 archive built from source
`815819ef3c67aeac5b199673c433d4f95af0fcbe` has SHA-256
`4966b50e4b0c96b891f7d57c368bc4790f3d2e48b3cdafccbc47bc25c89ab4ea`.
Repeat publish produced identical payload inventories. Native replacement
from the published Preview 4 Linux archive passed both smoke launches and
preserved the external project and lock through replacement and removal.

The same locally built archive passed the [policy rename quickstart](quickstart.md)
on a private X11 display with native GTK pickers. The working copy preserved
both original policies, and the recipient verifier accepted all three compared
handoff files. Selective CSV import added one device to the intended group.
After a simulated save conflict, cancelling **Save a copy** kept the pending
edit, and retrying saved and reopened the recovery copy while preserving
the original file bytes. This qualification covers Linux x64.

## Current-source guided Windows starter on Linux

A local, self-contained Linux x64 archive built from
`9ba3ba66a7e61074d712784dec6d918f56c094f7` had SHA-256
`9641d0a8fa11bf0f1f816323188b400fee9dcd1d07eaf775f6be11ff4006975b`.
The two publishes produced matching payload inventories, and all 255 extracted
files matched the manifest. Native replacement from the published Preview 4
Linux archive passed smoke on both versions and preserved the external project
and lock through replacement and removal.

A synthetic run of the [guided Windows starter walkthrough](admin-guide.md#start-a-windows-policy-without-xml)
used native GTK dialogs on a private Linux desktop. The CSV preview showed one
ready row, one duplicate and one invalid row. Applying the ready row added one
inventory device. The working copy kept only the newly created device group
in the rule’s included list and retained the Write deny entry. Compare showed
one added group and one modified rule, and Source displayed the baseline and
candidate export files side by side. Save and native reopen preserved the
format 2 project and both policies.

The exported handoff passed independent verification of all three files using
manifest SHA-256 `6c1d938c647869919e5514fd132de4de91a5413db4f93c88e9adc71db6537e72`.
The baseline and candidate revision digests were recomputed from the saved
project. This run qualifies the offline walkthrough on Linux x64.

The [hosted native parser run](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/53040118659)
used Windows Server 2025 and Defender `4.18.26100.4` at workflow checkout
`1dd0e8e4d8bd896682ad603061abe16bb9a32174`. The job verified both file hashes
before `MpCmdRun -DeviceControl -TestPolicyXml`. Both commands exited `0`, and
Groups validation reported no dependency loop.

| Exact export | SHA-256 |
| --- | --- |
| Groups.xml | `0c42d02494f602922532810ade85d218f6d2abd1f2187e8dc85320fa73ee78b7` |
| PolicyRules.xml | `844f82b9955d03ab78cd4cad3ff22e568a17ab1232b70c3fd35e0570330ba57d` |

The runner validated the two synthetic XML files from this Linux handoff.
Windows and macOS picker walkthroughs and endpoint enforcement remain open.

## Offline review candidate

The newer staged product source is
`b71eb2d644dd411e0a529da3407384c820147f29`. It includes the latest
offline comparison, handoff report and explicit legacy Groups working
copy. The earlier guided Windows starter candidate remains recorded below.
Preview 2 was the published download when this candidate was tested.

[Core fixtures](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52079646978)
and [hosted portable verification](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52079748133)
passed on all three platforms. The [Windows signing run](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52079964169)
built the pinned product from workflow commit
`c6a547b51c38745c44a7e33298e7fa00db0450c3`, verified 12 timestamped
Authenticode signatures and exercised the repacked signed archive.

| Archive | SHA-256 | Native cross-version replacement |
| --- | --- | --- |
| Linux x64 | `2411c7685a8354910a286ad22a45a904ea3a3e7b19a2aa5b645990bdb7a84190` | Passed from published Preview 2, pinned .NET 8 and the earlier guided starter candidate |
| Windows x64, signed | `826753f8d5a72b71f38aa240b23477dc5180c1712f7ef0ecedc0ece66dab3cda` | Passed from signed Preview 2 on hosted Windows. Pinned .NET 8 archive verification passed, with that native replacement pending |
| macOS arm64, unsigned and unnotarized | `359bf445d8426642b12b84c23e153fa84b2b313478a6b0edafbe2a5b8ae0ef0c` | Passed from published Preview 2 and Preview 3. Pinned .NET 8 archive verification passed, with that native replacement pending |

The native upgrades from [published Preview 2](https://github.com/nathanmcnulty/defender-rsac-manager/releases/tag/v0.1.0-preview.2)
used its pinned archives from source
`30bb3beab2a8e4afa12ab6e05c99e396eeff71cf`. The Linux x64 run used an
isolated X11 display, the macOS arm64 run used a native Mac host, and the
[hosted Windows run](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52083008030)
used both exact signed archives. All three passed the six smoke markers
before and after same-path replacement and preserved the external project
and lock bytes through reopen and removal.

The selected Linux archive passed a native GTK walkthrough on an isolated X11
display. It covered selective CSV import, project save and reopen, legacy XML
import, an explicit PolicyGroups working copy, and a reviewed exception. The
recipient verifier accepted both compared handoffs with their manifest digests
pinned. The original XML was preserved. Cancelling Save a copy retained the
pending edit, and retry saved it only to the copy.

On the same selected Linux archive, a separate GTK walkthrough imported
synthetic macOS v2 JSON and an XML mobileconfig, edited a rule name in each
working copy, compared each copy against its original, and exported both
compared handoffs. Reopening the saved project preserved both originals
byte-for-byte and retained the two edited copies. The recipient verifier
validated both handoffs against independently computed manifest digests.

Ajv 8.20.0 validated the standalone and embedded JSON against the
[pinned Microsoft Draft 2019-09 schema](https://github.com/microsoft/mdatp-devicecontrol/blob/ae2e00ee7f12e024f931357b6e5a22bf589c4053/macOS/policy/device_control_policy_schema.json).
Python plistlib parsed the original exported bytes in explicit XML mode and
confirmed that unrelated profile settings and the sibling payload were
preserved. On Python 3.13, automatic plist detection rejected this edited
export's leading newline and DOCTYPE without a preceding XML declaration.
The walkthrough establishes Linux GTK and offline format evidence. The
selected macOS archive's native pickers, Apple plist validation, profile
application, and enforcement remain open.

Defender `4.18.26100.4` accepted all four XML files from the two exact
[packaged Linux handoffs](../tools/windows-xml-qualification/packaged-b71eb2d).
Each parser invocation exited 0, and both Groups files reported no dependency
loop. The hosted job verified all four file digests before running the parser.
[Hosted native parser run](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52082040148)

The terminal hosted Windows picker pilot used
`DeviceControl.Desktop-win-x64.zip` from the
[signed Windows x64 artifact](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52079964169/artifacts/17964600745)
for source `b71eb2d644dd411e0a529da3407384c820147f29`, with SHA-256
`826753f8d5a72b71f38aa240b23477dc5180c1712f7ef0ecedc0ece66dab3cda`. The
pilot verified the complete installed inventory before launch and reached the
app-owned native Save dialog. UI Automation found one visible File name label
and four edits, two writable, with zero row edits, row ComboBoxes, or vertically
overlapping controls. The run stopped at filename discovery before the sample
was saved or reopened. [Terminal hosted run](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52091265909)

Windows native picker qualification remains pending an operator walkthrough on
an authorized Windows desktop using the exact signed archive. The macOS picker
walkthrough also remains open. Validation of exports produced by the signed
Windows archive, earlier exact lab exports, and observed endpoint enforcement
also remain open.

## Guided Windows starter candidate

The locally staged candidate uses product source
`99df86bbc8ef76b9e882af743a62fc9fe7d9bd72`. The Windows signer ran from workflow
commit `a74a96fec5b2b965c73e83e2ce127f3481a69b0d` and built that pinned product
source. Preview 3 remains a separate draft from `4e5a91f8`.

[Full core fixtures](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52069584100) passed
on Windows, macOS, and Linux. [Portable verification](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52069581294)
passed hosted smoke and same-archive lifecycle on all three platforms.
[Windows signing](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52070056097)
then verified timestamped Authenticode on 12 allowlisted binaries and
exercised the repacked signed Windows archive.

| Selected archive | SHA-256 | Native cross-version replacement | Native picker walkthrough |
| --- | --- | --- | --- |
| Linux x64 | `93a045f29b1a964b1d48288e3b769d0f28a10fb742f4d8c7400d09a98f8e1205` | Passed from pinned .NET 8 and Preview 3 | Passed on a private X11 display with GTK dialogs |
| Windows x64, signed | `f6256e127cae1615a0d0c46e5e8b3b4e319542f1124bf03227a86555a39c3740` | Passed from pinned .NET 8 using a bounded normal-startup retry | Pending an authorized desktop session |
| macOS arm64, unsigned and unnotarized | `a422262bd08bb92f6f8392391582d7bce4c3695187189ebafaf71aef87adc30d` | Passed from the exact Preview 3 ZIP | Pending console operation or authorized desktop control |

Each selected archive matched its build receipt and full installed
inventory. In each native replacement, both versions completed the same six
smoke markers and preserved the project and lock bytes through removal.
The stock Windows verifier timed out on baseline startup, as did the first
normal warmup. The normal-startup retry passed from the same install path.
The Mac's Preview 3 inventory was computed from the ZIP pinned by the draft
asset digest. The pinned .NET 8 Mac upgrade is open because the Actions
artifact expired and the retained baseline is on another host.
[.NET 8 baseline pins](../packaging/upgrade-pins.json)

The selected Linux x64 archive passed a GUI walkthrough using native GTK
dialogs on a private X11 display. The run covered selective CSV import,
project save and reopen, and native folder export for both a narrowed Windows
starter and a reviewed exception. The recipient verifier accepted all three
files in each handoff. After a simulated save conflict, cancelling **Save a
copy** kept the unsaved edit available. Retrying saved it to a new project
and preserved the conflicted original byte-for-byte.

The starter generator and policy format sources match the staged product
source. A hosted Windows run at `40cf47f` generated a fresh starter pair
and Defender `4.18.26110.10` accepted both files. Groups reported no
dependency loop. The overall run failed because the separate legacy
`Groups` root fixture returned `0x80070057`. Its Rules XML passed.
The starter hashes in the run identify that newly generated pair. Parsing
the previously retained Windows lab exports remains open.
[Hosted parser results and exact fixture hashes](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52077367362)

Two follow-up runs on Defender `4.18.26100.4` accepted both the identical
legacy `Groups` fixture and the `PolicyGroups` variant, which changed only
the root element. Both Groups results reported no dependency loop. The same
legacy file was rejected by `4.18.26110.10` in the run above. Neither
follow-up used that newer platform build, so the root-only change has yet
to be checked on it.
[First root comparison](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52078661413) ·
[Second root comparison](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/52078786231)

**Release gates still open for this candidate**

- Record native picker workflows on the selected Windows x64 and macOS arm64
  downloads. Hosted and cross-version smoke checks do not exercise the real
  file pickers. Preview 3 picker evidence remains scoped to that draft’s
  archives.
- Record the selected Mac archive’s distribution trust status. Developer ID
  signing and notarization have yet to be qualified.
- Run the [Windows native parser](#native-validation) on both starter XML files
  using an authorized elevated lab token. The lab generated and hashed the
  starter pair from the shared generator, but the available token lacked
  elevation. Parser results for the reviewed exception pilot below cover a
  different XML pair. Endpoint enforcement requires its own lab evidence.

## Reviewed exception pilot

This entry covers the reviewed removable-media exception workflow on current
main, introduced at `219e3926c21a299e4205123b68326342b7376086`.
[PR #80](https://github.com/nathanmcnulty/defender-rsac-manager/pull/80)

- **Linux GUI operator simulation.** At `23acd7a1cbfbbd1d9431bafdb87f2f331e4695db`,
  an agent acting as a first-time operator completed all five offline
  walkthrough steps with synthetic data, exported the compared handoff through
  the native Linux folder picker, and verified it with the recipient verifier.
  The walkthrough was clarified after the run.
- **Final PR head fixtures and offline handoff.** At
  `426a994dbe3b22f27950647a489766accb182d1b`, the full and compact desktop
  fixtures, Hunting and packaging tests, and Linux portable smoke and lifecycle
  checks passed. The recipient verifier accepted the compared Windows handoff.
  [Core fixtures](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/49486346055) ·
  [Portable verification](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/49486345903)
- **Native Windows parser.** Defender `MpCmdRun.exe -DeviceControl -TestPolicyXml`
  on platform `4.18.26110.10` accepted all four synthetic XML files exported by
  the focused UI fixture from a clean, detached rebuild of the exact final PR
  head. Product smoke and recipient verification also passed on that rebuild.
  Each file was independently SHA-256 verified on Windows after transfer and
  before parsing. All four invocations exited 0, and both groups files passed
  the dependency-loop check. No policy was applied.

| Synthetic XML | SHA-256 |
| --- | --- |
| Baseline `Groups.xml` | `6db18c5ee863aad96839defc218441794b5ea99e52483b7f16b93f962b129c8e` |
| Baseline `PolicyRules.xml` | `56f94268331a86dda56bfc1ccec149336ae4ad294e19b787cbaf27c7a1d0ad5a` |
| Candidate `Groups.xml` | `7f4a2d230315b7fced275e63ddc75a73b105759666b35afda1a005c80a5de07d` |
| Candidate `PolicyRules.xml` | `e6e9c9180fc72102b0aef6b620e74a3857724d2040c85d1a96d2a532fbbdd4c4` |

The rebuilt handoff's `manifest.json` records
`appVersion` as `1.0.0+426a994dbe3b22f27950647a489766accb182d1b`.
The manifest SHA-256 is
`d90107d13e7acd3c1881eff9e0ce86f417a7b87976d32aad33c740f16fb25936`.

**Native Windows endpoint enforcement remains open.** Use two same-model
scratch USB drives with matching VID/PID and distinct serials and instance paths.
The baseline must deny Write on both. The candidate must let the selected drive
create and save a scratch file while the control drive still denies Write.
Verify that Read and Execute outcomes for both drives match the baseline.
Capture the Defender events and observed results, restore the lab snapshot, and
verify the pre-test policy state.
[Windows lab validation procedure](admin-guide.md#windows-lab-validation)

**Preview 3 macOS native picker remains open.** The arm64 archive is from
`4e5a91f8b9570dee7f437684cbda5c0b8ee256d4` and has its own qualification gate.
Its checksum and headless smoke were verified. The locked desktop session
prevented an interactive picker run.

## Offline policy handoff candidate

The selected product source is
`4e5a91f8b9570dee7f437684cbda5c0b8ee256d4`. It contains the readable inspector,
named group editing, explicit baseline comparison, checksum-verified handoff
export, diagnostic navigation and reviewed-draft links.

- [Full offline suites on Windows, macOS and Linux](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/49016769590)
- [Exact portable archives and native smoke on all three hosted platforms](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/49016767078)
- [Windows signing and signed-archive verification run](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/49017051440)

The exact Linux archive passed upgrade and removal from Preview 2 and the
pinned .NET 8 baseline. The external project and lock stayed byte-for-byte
identical through each replacement and removal. A 900×560 native Linux
desktop walkthrough opened a project from disk, selected a baseline, and
exported a compared handoff through the real folder picker. The exported rule
reference and all emitted file digests matched the review. The desktop
fixtures also passed at 125% X11 scaling. The exact Linux package also
passed save-conflict recovery at 990 × 720. Cancellation kept focus on
Save a copy and the external revision intact. The native Open picker
reopened the recovered project with the selected CSV member, and both
file digests remained unchanged. A separate native CSV import mapped all
four columns and persisted only the selected ready row in a fresh copy.

The selected Windows archive has verified timestamped Authenticode signatures.
The native CSV picker, mapping, selective application, save, and reopen passed
on the signed app. The project bytes stayed identical during reopen. Both native
policy XML pickers returned the synthetic pair, and the edited group name was
verified on disk and in the handoff exported through the native folder picker.
The exported files matched the SHA-256 manifest. A deliberately conflicting
external project revision survived a failed save and cancellation of the
native Save a copy dialog. Retrying saved the local policy edit and kept the
existing rule content and inventory. Reopening the recovered file through the
native picker preserved both the original and recovered file digests.

Signed Preview 2 replacement and removal preserved the external project and
lock. Microsoft Defender's native XML parser accepted the synthetic XML pairs
exported on Windows and Linux and found no group dependency loops. Both files
from the signed app's Windows handoff matched the manifest before and after
validation. All referenced group IDs resolved within that handoff.
The exact macOS archive also completed
native smoke and project-preserving replacement from Preview 2 on Apple
Silicon. Apple's property-list parser accepted the synthetic created and
edited profiles. The edited profile retained unrelated
settings in the independent comparison.

Interactive native macOS workflows remain open for this candidate, along
with macOS Developer ID signing and notarization and
enforcement validation on disposable endpoints. These fixture, parser,
and lifecycle results use synthetic offline inputs.

## Published Preview 2

[Preview 2](https://github.com/nathanmcnulty/defender-rsac-manager/releases/tag/v0.1.0-preview.2)
ships archives built from `30bb3beab2a8e4afa12ab6e05c99e396eeff71cf`.
The Windows archive is timestamp-signed. The macOS archive is unsigned and
unnotarized. Hosted native smoke, same-archive replacement and portable removal
passed for all three packages. Linux also passed a native replacement from
Preview 1 and the pinned .NET 8 baseline. Published checksums matched the
independently verified archives.

- [Portable build and lifecycle run](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/48964538803)
- [Windows signing and lifecycle run](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/48965035472)

## Historical .NET 10 candidate evidence

The proposed offline binaries were built from
`2f9d251fd50ef9ddd17b5767324450bc2c440412` with SDK 10.0.405.
All eight offline fixture suites passed on Windows, macOS, and Linux for the
candidate pull request. Those archives use project format 2. The administrator
guide marks format 3 draft provenance, Save a copy, and invalid-policy removal
as features of current source builds until matching binaries are selected and
qualified. [Candidate CI](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/48655833501)

The retained archives passed native smoke and the pinned .NET 8 upgrade. On
Windows, the stock lifecycle harness timed out. A manual swap on the logged-in
desktop verified both payloads and preserved the external project and lock
through replacement and removal. The macOS native smoke and upgrade ran after
the display was reactivated. Its native picker walkthrough remains pending.

## Hosted portable candidate

**Historical .NET 8 evidence.** [Private desktop packages run 46632867778](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46632867778),
attempt 1, succeeded on December 1, 2026. All three product jobs built
`224e33873d778e04578096cb3fa6e1a98db04522` in self-contained Release
configuration with .NET SDK 8.0.428. Each downloaded inner archive matched
both its supplied `SHA256SUMS` and `manifest.json`. The archive SHA-256 values
are recorded under `earlier` in [the upgrade pins](../packaging/upgrade-pins.json).

| Product job | Hosted image and version | Private artifact and archive |
| --- | --- | --- |
| [win-x64 job](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46632867778/job/142591754367) | `win25-vs2026` `20261123.321.1` | [`DeviceControl.Desktop-win-x64.zip`](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46632867778/artifacts/15479554066) |
| [osx-arm64 job](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46632867778/job/142591754387) | `macos15` `20261123.0558.1` | [`DeviceControl.Desktop-osx-arm64.zip`](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46632867778/artifacts/15479881445) |
| [linux-x64 job](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46632867778/job/142591754283) | `ubuntu24` `20261122.23.1` | [`DeviceControl.Desktop-linux-x64.tar.gz`](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46632867778/artifacts/15479726655) |

Each job log shows this exact stdout sequence twice, once after fresh extraction
and once after replacement with a new extraction of the same verified archive.
The harness required exit code 0 on both launches.

```text
DESKTOP_SMOKE_OK Groups
DESKTOP_SMOKE_OK Policies
DESKTOP_SMOKE_OK Hunting
DESKTOP_SMOKE_OK CSV
DESKTOP_SMOKE_OK ProjectReopen
DESKTOP_SMOKE_OK
```

Each manifest records both smoke passes and SHA-256 fingerprints for
`offline-smoke.dcproject` and `offline-smoke.dcproject.lock` in a directory
outside the app. The lifecycle check compared the baseline fingerprints after
putting the replacement in place, after its smoke, and after deleting the
extracted app directories. Each platform also recorded matching payload file contents from
two same-commit publishes.

**Scope and remaining checks.** These were GitHub-hosted runs using synthetic
data. Same-archive replacement and directory removal cover the private portable
candidate. Native installer and uninstaller behavior, signing, cross-version
upgrades, and archive-byte reproducibility remain unverified separate claims.

The Local projects and CSV gate requires a manual pass through the packaged UI
for the selected archives. Create or open a project, exercise the mapping and
row review dialogs, apply selected devices to Windows and macOS groups, and
save, close, and reopen to check membership, references, and unrelated data.
When exercising the
[administrator workflows](admin-guide.md#create-edit-and-reopen-a-project),
also verify the policy file pickers and exports and the Hunting preset, CSV
export, and draft confirmation controls. The smoke markers show automated
fixture workflows and view checks. Native Windows XML validation, onboarded
Mac validation and enforcement, live Graph and Hunting, and disposable Intune
read-back and recovery still need the lab evidence in the table.

## Hosted offline evidence

To run the full .NET fixture matrix, open **Actions → .NET core fixtures**,
select **Run workflow**, and choose the branch you want to verify.
Record the checkout SHA and the results for Windows, macOS, and Linux. The
manual dispatch selects all eight offline suites on each OS (Desktop, Formats,
Graph, Hunting, Intune, Intune.Adapters, Intune.Bridge, and Projects). Pull
requests and pushes to `main` continue to select suites based on changed paths.

The portable packaging workflow discovers the offline Python tests in
`packaging/`, including the upgrade verifier and Windows signing allowlist
tests. Live tenant, device enforcement, and manual packaged UI checks still
require the evidence listed in the release gates above.

**Local projects and CSV (#28).** The post-merge run at
`f7aec3b1d63942132f5f1b92e2f197f971c6fd83` reported
`UI_FIXTURE_OK GroupsCsvRoundTrip` on Linux, Windows, and macOS. The native
Avalonia fixture uses scripted file pickers and drives the application's CSV
mapping and preview dialogs. It checks invalid and duplicate rows, applies
selected devices to Windows and macOS groups, then saves, closes, and reopens
the project to verify membership, policy payloads containing rule references,
and unrelated data. The manual packaged workflow, including operating-system
file pickers, remains open. [Private run 46740863734](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46740863734)

**Hunting query context (#26).** The post-merge run at
`b23134f62b14181165d029dcf894589d919194a1` reported
`UI_FIXTURE_OK HuntingQueryContext` on Linux, Windows, and macOS. The scripted
transport returned a synthetic HTTP 200 after the query context was invalidated.
The fixture verified that stale rows, CSV export, inventory preview, draft
actions, and status stayed cleared and that a fresh query published its own row.
The live Hunting and exception draft gate remains open.
[Private run 46740412621](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46740412621)

**macOS plist parsing (#27).** On hosted arm64 macOS 15.8.2 (24H232), Apple
`plutil -lint` returned 0 for the created and edited synthetic product exports
at tested PR head `5a766ec55dec143516fb6ad88eb058adb782c676`
(merged as `e5f9c7e2cb47d6b87daf39047bb36ca04bebf264`). The independent
verifier matched both embedded policy strings to their standalone JSON
exports, confirmed `DC_in_dlp` was enabled in both profiles, and verified
unrelated settings were preserved in the edited profile. The run records all
four SHA-256 hashes. This qualifies the exported Apple plist files. Microsoft
v2 JSON schema validation, Defender acceptance, profile installation, and
observed allow and deny enforcement on the onboarded Mac remain open.
[Private run 46739836300](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46739836300)

**Windows XML parsing (#24).** On hosted `windows-2025` image
`20261123.321.1`, Defender `MpCmdRun.exe` version `4.18.26100.4`
successfully parsed and verified both synthetic product exports at tested PR
head `f393d437edd809c0c74d14b1655a9b4c52550754`
(merged as `9e13cd3d898d70f860dcbde7a32ac4a05ef2c5f1`).
The `-Groups` and `-Rules` checks each returned exit code 0. Validation on
the disposable Windows lab device remains open.
[Private run 46732932049](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46732932049)

## Microsoft references for verification

- [Microsoft Device Control samples](https://github.com/microsoft/mdatp-devicecontrol)
- [Configure Device Control on macOS](https://learn.microsoft.com/en-us/defender-endpoint/mac-device-control-manual)
- [Graph v1 hunting endpoint and delegated permission](https://learn.microsoft.com/en-us/graph/api/security-security-runhuntingquery?view=graph-rest-1.0)
- [Microsoft Graph PowerShell issue 3629](https://github.com/microsoftgraph/msgraph-sdk-powershell/issues/3629)

## Native validation

Run these from an elevated PowerShell session with the current Defender platform's `MpCmdRun.exe` on the disposable Windows device. Retain the exit codes and validation output. [Microsoft Windows XML validation](https://learn.microsoft.com/en-us/defender-endpoint/device-control-deploy-manage-gpo)

```powershell
.\MpCmdRun.exe -DeviceControl -TestPolicyXml "C:\Policies\Groups.xml" -Groups
.\MpCmdRun.exe -DeviceControl -TestPolicyXml "C:\Policies\PolicyRules.xml" -Rules
```

The **Hosted Windows XML qualification** workflow can run on canonical
public `main` by manual dispatch with **public_synthetic** enabled. The job
generates its fixtures from the checkout and publishes sanitized results only.
It records the runner image, Defender version, existing token privileges, and
any reason it had to skip. When the native parser runs, the job summary records the checkout SHA,
the SHA-256 of each exported file and its parser result. The fixtures exercise
the legacy round trip, a variant with only the group document root changed to
`PolicyGroups`, and the write-block starter generated by the app’s formatter.
The root comparison uses the same Rules XML for both variants. A hosted pass covers syntax validation for the newly generated
XML at the recorded source commit. The starter uses fresh IDs, so the hashes
identify that run's files. Validate any earlier export separately using its
exact files. A groups pass also requires confirmation that there is no group
dependency loop. Record observed enforcement separately.

Extract the policy JSON from the exported profile and run validation on the onboarded disposable Mac. After loading the profile, verify the effective rules and groups, then attempt the intended operations on separate allowed and blocked test peripherals. Capture the actual results with the profile's checksum. [Microsoft macOS validation and verification](https://learn.microsoft.com/en-us/defender-endpoint/mac-device-control-manual)

```bash
mdatp device-control policy validate --path ./device-control-policy.json
mdatp health --details device_control
mdatp device-control policy rules list
mdatp device-control policy groups list
```

## Shared lab

Use one operator at a time for tenant writes or changes to a test endpoint's policy. Record which disposable resource or endpoint is reserved and release it after the check. Read-only fixture work can proceed in parallel. If a Graph create result is uncertain, reconcile against the tenant before trying again. Retain sanitized before-state and read-back evidence in the private project.
