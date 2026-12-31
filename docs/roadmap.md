# Device Control Manager roadmap

## Definition of done

A Defender administrator can bring a real Windows or macOS policy, explain
which devices and operations it affects, make a narrow change, review the
difference, and hand off one validated package for a pilot. They can complete
that workflow from the quickstart, without a tenant sign-in or help from the
maintainer. The original policy remains recoverable after edits, failed
exports, and upgrades.

## Available today

[Preview 4](https://github.com/nathanmcnulty/defender-rsac-manager/releases/tag/v0.1.0-preview.4)
is the current .NET 11 preview. It ships a timestamp-signed Windows x64 archive
and portable Linux x64 and macOS arm64 archives. Its macOS build is unsigned
and unnotarized. Start with the [five-minute offline policy review](quickstart.md).

Preview 4 includes the readable policy inspector, item-level
diagnostics, named group editing, and explicit baseline comparison. It can
export policy files with a review report and checksums for independent
verification. The Windows workflow also supports separate policy working
copies, explicit inventory-to-policy group creation, and a narrowly scoped
proposal from eligible Hunting evidence. Try the
[reviewed exception walkthrough](admin-guide.md#try-the-offline-workflow).

## Preview follow-up — Test the remaining native workflows

| Remaining work | Acceptance criteria |
| --- | --- |
| Windows and macOS portable walkthroughs | Run the exact preview archives through native pickers. Map and selectively apply a CSV, save and reopen a project, edit and compare a supported policy, export and verify its handoff, and exercise cancellation and recovery from a save conflict. |
| Package trust | Record source, archive hashes, and signing status for each published artifact. Qualify Developer ID signing, notarization, and the downloaded archive on a clean Mac before claiming those properties. |
| Quickstart feedback | Have a first-time operator follow the published quickstart and fix any confusing steps. |

Record enforcement evidence separately from offline checks and native parsing.
Defender accepted the four Windows baseline and candidate XML files in the
reviewed exception pilot. The two-drive Windows enforcement check and native
macOS policy application and enforcement remain open.
[Release gates and evidence](release-gates.md)

## Next product milestone — Qualify guided Windows authoring

A new administrator should be able to start with a small, explicit removable
media policy, review its scope, and hand it off without writing XML first.
Use the existing policy inspector, working copy, comparison, and handoff.

- The first template previews the targeted device class, rule action, and
  affected operations before creating a local policy.
  [Create a Windows starter](admin-guide.md#start-a-windows-policy-without-xml)
- Reuse the existing inventory-to-policy group flow so the operator can
  deliberately narrow the scope. Show the resulting criteria before saving.
- Preserve the starter as a comparison baseline and export the edited copy
  with a review report and a verifiable manifest.

**Done when** a first-time operator creates a starter, narrows it in a copy,
reopens the project, compares the two policies, and verifies the exported
handoff offline. Run native parser checks separately before qualifying the
template for a Windows pilot. The current-source
[macOS JSON starter](admin-guide.md#start-a-macos-policy-without-json)
begins a separate authoring workflow. Native Defender validation of its
exports and endpoint qualification remain open.

The [packaged Linux walkthrough](release-gates.md#current-source-guided-windows-starter-on-linux)
covers this offline path using synthetic inventory. Hosted Defender accepted
both XML exports from that handoff. First-time operator feedback and endpoint
enforcement remain open.

## Later, qualify live read-only integration

Qualify optional Graph Hunting against a known deny event in a disposable
lab. Cover tenant identity, consent, cancellation, empty or incomplete
results, and reproducing the event in an export and a local review. Evaluate
read-only Intune imports where they remove manual handoff steps. Make the
difference between configured assignments and effective deployment explicit.

Reassess live Intune writes, installers, auto-update, and broad translation
after pilot feedback. If live writes earn a place, start with a disposable,
unassigned resource and require explicit target review, stale-state rejection,
read-back, and exercised recovery from partial failure.
