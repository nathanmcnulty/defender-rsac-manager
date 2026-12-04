# Intune write orchestration

This .NET 10 library previews and applies tenant-bound Intune setting edits through
separate Windows and Mac adapter contracts. The tests use synthetic fixture
projections and an in-memory transport.

- In-place updates send only the settings in the diff. A reusable group's preview
  includes all referencing profiles and their assignments.
- Clone-for-profile creates a reusable group from the source's settings, scope tags
  and preserved metadata, then changes exactly one reference slot on the selected
  Windows profile. The preview still shows every source consumer. The apply checks
  the clone before attempting the reference update and again after verifying the
  updated profile.
- Apply rereads the previewed state, forwards the latest precondition when supplied
  and persists the before state before mutation. A no-op preview also undergoes drift
  checks and skips journaling. Read-back compares intended settings
  and preserved state. A failure stops the operation at the current step, with no
  automatic rollback or follow-on mutation.

Generate and retain an operation ID when accepting a preview. Reuse that ID when
checking or resubmitting the same operation. Keep journal entries and claims in a
private local directory because snapshots contain tenant data. Keep the directory and
its ancestors stable and protected from renames or deletion while using the journal.

The built-in file journal accepts writes on Linux x64 with a verified procfs
descriptor directory and ext-family filesystems along the journal path. It
flushes file contents, publishes snapshots relative to an open journal directory
descriptor, and syncs that directory and its ancestors before permitting a mutation.
Unsupported filesystems and sync errors prevent mutation. This relies on the
filesystem, mount configuration, and backing storage honoring flushes across host
failure. The fixture suite verifies application behavior and concurrent claims.
Power-loss recovery requires validation on the deployment storage stack. Other
platforms can supply an `IOperationJournal` that provides equivalent guarantees.

A recorded ID stays
claimed across process restarts. After an uncertain create, reconcile using the same
tenant and operation ID. Reconciliation is read-only and accepts a single
authoritatively correlated group with the exact planned state. It reports clone
identity only. Zero, multiple, or mismatched matches stay unresolved. A failed or
unverified binding requires separate inspection before further writes.

Adapters supply complete projections with ordinal keys and stable values, including
assignment filter state and metadata that must survive a write. An adapter should
fail closed if it cannot safely preserve that state or correlate a create. When a
precondition is unavailable, a concurrent service change can occur between reread
and mutation. The fixture suite exercises both precondition paths. Service behavior,
including preconditions, complete reference discovery and durable create correlation,
requires verification during adapter integration.

Run from the repository root.

```sh
dotnet test core/dotnet/DeviceControl.Intune/tests -c Release
```
