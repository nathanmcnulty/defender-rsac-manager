# Device Control Manager roadmap

## Definition of done

A Defender administrator can bring a real Windows or macOS policy, explain
which devices and operations it affects, make a narrow change, review the
difference, and hand off one validated package for a pilot. They can complete
that workflow from the quickstart, without a tenant sign-in or help from the
maintainer. The original policy remains recoverable after edits, failed
exports, and upgrades.

## Starting point

[Preview 2](https://github.com/nathanmcnulty/defender-rsac-manager/releases/tag/v0.1.0-preview.2)
ships signed Windows x64 and portable Linux x64 and macOS arm64 archives.
The macOS preview is unsigned and unnotarized. [PR 60](https://github.com/nathanmcnulty/defender-rsac-manager/pull/60)
added GUI walkthrough improvements after Preview 2.

Astra 6.3 reviewed the tree at `f23b094d873ddcb112272c16d18d568ae38b4a73`,
the test coverage, actual GUI screenshots, and retained release evidence.
The review found a gap in the sample itself. Adding Sample USB to an inventory
group leaves the example policy targeting all removable media. The desktop
also calls policies “Valid” after structural or schema checks. The UI should
make it easy to tell which group controls policy matching, which checks have
run, and what a local Hunting draft records.

## First, fix the download and quickstart pages

Give visitors a direct download link, a platform and signing table, actual
screenshots, and a five-minute walkthrough for the published build. Identify
features that have landed only on main. Explain project format 3 compatibility
and the distinction between inventory, policy groups, and reviewed drafts.
Provide a brief way to report issues using sanitized examples.

**Done when** a new user can pick the right archive, understand its trust
status, and complete the published sample using one guide.

## Next milestone — Offline policy review and handoff

| Work | Acceptance criteria |
| --- | --- |
| Readable inspector | Show match conditions, named include and exclude groups, actions, and supported operations in plain language. Mark unknown constructs clearly and keep the source and IDs available. |
| Actionable validation | Use “Offline checks passed.” Show blocking errors, warnings, and native checks still to run. A diagnostic identifies the affected item and points to what the user can inspect or correct. |
| Clear edits and comparison | Let users pick groups by name and keep GUID entry for advanced use. Compare the edited policy with an explicit baseline. Show changed references and behavior while preserving unrelated fields, IDs, and ordering. Cancellation leaves the project intact. |
| One export handoff | Export the matched policy files together with a readable change report and a manifest containing file checksums, platform, application version, and policy revision. Verify the files and publish the manifest last. The report includes native validation instructions and excludes raw Hunting rows, inventory, and tenant metadata by default. |
| Clear path from a draft | Link a reviewed draft to its target policy and show freshness. Keep the distinction between reviewed evidence and a change to the policy visible. |

**Milestone test.** An administrator imports an existing Windows XML pair or
supported macOS policy, explains its scope, changes one supported reference,
checks the diff, and hands another administrator a verifiable package. The
receiver can identify the intended change and run the vendor validation from
the supplied instructions. Test canceled edits, stale baselines, and failed
exports as part of that walkthrough.

Reuse the .NET 10/Avalonia architecture, existing format validators, project
store, and safe file publication. Build typed summaries and comparison over the
format snapshots. A user-selected baseline or imported session snapshot keeps
this slice compatible with the existing project format.

## Qualify the stable offline release alongside that work

- Exercise the exact downloadable build on Windows x64, macOS arm64 and Linux
  x64. Include real native pickers, keyboard navigation, compact and scaled
  windows, save-conflict recovery, upgrade and removal. Ask a first-time user
  to follow the quickstart and record where they get stuck.
- Retain Windows Authenticode signing and verify the signing workflow's source
  pin. Complete Apple Developer ID signing and notarization, then test the
  downloaded package on a clean Mac. Verify each manifest's source commit and
  every platform archive's checksum before publishing.
- Validate representative exported Windows XML, macOS JSON, and mobileconfig
  files with the appropriate vendor tools. Record native parsing, profile
  application, and observed allow and deny behavior as separate results.
  Label enforcement claims with the disposable lab evidence that supports them.
  Publish a release-specific support and evidence table. [Release gates](release-gates.md)

## Then build guided authoring and reviewed exceptions

Start with a small set of supported Windows removable-media templates.
Let users explicitly convert selected inventory into a policy group after
they inspect the resulting match criteria. Call out when choosing a model
or omitting a serial broadens scope. Turn an eligible Hunting review into
a proposed change on a separate policy copy, with stale-review checks and
the same diff and export workflow. Add macOS-specific creation separately
using its supported matches and profile formats.

**Done when** an administrator can prepare, reopen, compare, and natively
validate one narrow exception. Ambiguous or unsupported cases remain available
for inspection and review.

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
