# Desktop before-state journal assessment

PR #6 at `c6386cd0cc61f7e9d8d1cbbda020f6840c2a61cc` gates tenant mutations on
`IOperationJournal.TrySaveAsync`. A desktop provider must be able to return
`true` only after it has committed the complete snapshot and operation ID to
storage that can recover both after a system crash or power loss. The existing
Linux implementation remains the available local provider. The SQLite probe
here does not implement the journal or enable tenant operations.

## Transaction design

Use one durable transaction for the operation ID and the snapshot. A
non-null primary key on the operation ID and a targeted
`INSERT ... ON CONFLICT(operation_id) DO NOTHING` make SQLite decide the
winner across processes. A uniqueness conflict returns `false`. Lock
timeouts, storage errors, and malformed payloads propagate as errors. The
snapshot codec must preserve the ordinal map and set comparers from PR #6.

Check cancellation before entering the transaction, immediately before
commit, and before publishing success. If cancellation or an I/O error
occurs at commit, withhold success and leave any committed row intact.
The orchestrator may only proceed on success. A retry using the same
operation ID must observe any row that survived. Provisioning and runtime
opening need separate entry points so a missing journal cannot silently
become an empty database.

## Desktop storage blocker

SQLite documents `synchronous=EXTRA` with a DELETE rollback journal and
`synchronous=FULL` with WAL as durable configurations subject to the VFS and
storage honoring the required ordering and syncs. Read back the settings
on each connection. The settings alone leave platform-specific gaps for
the required fail-closed contract.

- **Windows NTFS.** SQLite's Windows VFS flushes file handles and ignores the
  directory-sync argument to rollback-journal deletion. Microsoft's
  documented volume-wide flush requires administrative privileges. The
  driver documentation for `NtFlushBuffersFileEx` does not establish an
  ordinary desktop application's contract for persisting newly created
  directory entries. WAL avoids committing by journal deletion, but the
  database and live WAL names must survive too. A lost WAL can lose
  committed claims. An independently durable provisioned store or a
  supported namespace flush contract is still needed.
  [SQLite Windows VFS](https://raw.githubusercontent.com/sqlite/sqlite/master/src/os_win.c)
  [Microsoft FlushFileBuffers](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-flushfilebuffers)
  [Microsoft NtFlushBuffersFileEx](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntifs/nf-ntifs-ntflushbuffersfileex)
  [SQLite WAL](https://sqlite.org/wal.html)
- **macOS APFS.** SQLite exposes `fullfsync` and `checkpoint_fullfsync`,
  but its Unix VFS falls back to ordinary `fsync` when
  `F_FULLFSYNC` fails. Apple documents that ordinary `fsync` can leave
  writes in the drive cache. A successful PRAGMA readback therefore
  confirms configuration only. The provider needs a tested VFS or an
  equivalent ordering and flush path that propagates the stronger flush
  failure at each required boundary.
  [SQLite PRAGMA reference](https://sqlite.org/pragma.html)
  [SQLite Unix VFS](https://raw.githubusercontent.com/sqlite/sqlite/master/src/os_unix.c)
  [Apple fsync manual](https://developer.apple.com/library/archive/documentation/System/Conceptual/ManPages_iPhoneOS/man2/fsync.2.html)

Any desktop implementation also needs private provisioning from creation,
including a protected inheritable DACL on Windows and an owner-only
directory with restrictive ACLs on macOS. The database and all sidecars
must stay private. Validate the actual storage location, including mount
boundaries and aliases. Network shares, redirected or synchronized
directories, removable storage, and unknown filesystems are outside the
proposed support scope. SQLite depends on effective locking and flushes
through the entire storage stack.
[SQLite atomic commit assumptions](https://sqlite.org/atomiccommit.html)
[Microsoft file creation and security](https://learn.microsoft.com/en-us/windows/win32/fileio/creating-and-opening-files)

## Offline evidence

Run `python3 tests/sqlite_probe.py` from this directory. On Linux x64 tmpfs
with SQLite 3.46.1, one of 32 competing saves won. A new connection recovered
the committed row after immediate process exit, found no row after
pre-commit process exit, accepted an ID after explicit rollback, and
rejected a previously committed ID. This probes SQL transaction semantics
and process-exit recovery only. It exercises no desktop provisioning,
platform flush failures, host crash, or power loss.
