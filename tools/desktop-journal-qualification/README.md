# Desktop journal qualification

Apply calls `IOperationJournal.TrySaveAsync` before its first mutation. Success
must mean that the operation ID and complete before-state can be recovered
together after host failure. A duplicate must stop apply, and an uncertain save
must never authorize it. The current default supports writes on Linux x64 ext,
with deployment power-loss validation still pending.

## Decision

For the single-file candidate, an independently durable file and path can
remove apply-time namespace dependencies. Open the existing file exclusively and update only reserved
ranges. Never create, resize, rename, unlink, or replace it during apply.
Preallocation can bound the logical address space, but it cannot prove
physical write isolation or remove filesystem metadata updates. APFS uses
copy-on-write. Neither a successful file flush nor a filesystem label establishes
the failure behavior of a later, interrupted update to that file.
[Apple APFS FAQ](https://developer.apple.com/library/archive/documentation/FileManagement/Conceptual/APFS_Guide/FAQ/FAQ.html)
[SQLite atomic commit assumptions](https://sqlite.org/atomiccommit.html)

SQLite is the preferred transaction engine if the actual VFS can meet the
contract. Rollback mode uses a sidecar and WAL uses a separate log. Keeping WAL
sidecars on last close still requires multiple files. A qualified multi-file
design is also permissible if it proves durable publication and recovery for
every required file and namespace change, including during checkpoint or
cleanup. Turning journaling off drops crash recovery. SQLite's batch-atomic capability requires an actual
persistent atomic-commit implementation, for which this assessment found no
documented contract on the target NTFS or APFS stacks. On macOS the stock Unix
VFS can fall back to `fsync` after `F_FULLFSYNC` fails, so PRAGMA readback cannot
qualify the flush path. A patched or custom VFS would still need to demonstrate
the transaction and recovery guarantees for its chosen layout.
[SQLite PRAGMAs](https://sqlite.org/pragma.html)
[SQLite WAL format](https://sqlite.org/walformat.html)
[SQLite batch-atomic file controls](https://sqlite.org/c3ref/c_fcntl_begin_atomic_write.html)
[SQLite Unix VFS](https://raw.githubusercontent.com/sqlite/sqlite/master/src/os_unix.c)
[SQLite Windows VFS](https://raw.githubusercontent.com/sqlite/sqlite/master/src/os_win.c)

## Offline checks

The [prior private SQLite assessment](https://github.com/nathanmcnulty/defender-rsac-manager/commit/e1ef321289c9b64f8edfefc5961b7f4067bd4856)
checked competing claims and process exit before or after commit. It is background
for the transaction design. Running this preflight requires only the files here.

On each representative desktop, run the probe from an ordinary account
only on an **existing, verified regular disposable fixture** under trusted
owner-only ancestor directories on the intended internal volume. Verify the
fixture's type, owner, link count, effective file and directory permissions,
and storage before running the probe. Use an absolute path, check every
ancestor for links, junctions, and unsafe permissions, and keep the fixture
offline and unused by other processes. Avoid temporary locations on a
different volume. From the probe source directory, build with an installed
toolchain and run on the verified fixture. On Windows use a non-elevated MSVC
Developer Command Prompt.

```bat
cl /nologo /W4 /WX flush_probe.c
flush_probe.exe "C:\path\to\private\disposable-fixture"
```

```sh
cc -Wall -Wextra -Werror -o flush_probe flush_probe.c
./flush_probe /path/to/private/disposable-fixture
```

Save the OS build, filesystem, drive/controller and firmware, cache
policy, encryption or virtualization layers, and the exit code. Expect
exit 0 for an accepted native flush, 1 for a rejected path or failed flush,
and 2 for incorrect usage. Before open, Windows rejects directories, reparse
points, and device attributes with `GetFileAttributesW`. macOS rejects
nonregular entries, including symlinks and special files, with `lstat` and
retains a no-follow, nonblocking open. These path checks do not eliminate
rebind races between inspection and open. An arbitrary input could still cause
a nonregular object to be opened. The probe validates the opened handle and
its NTFS or local APFS volume before calling `FlushFileBuffers` or
`F_FULLFSYNC` directly, with no weaker fallback. The probe issues no create,
write, or delete operations. A successful call can flush already pending
buffers and only shows API acceptance. Effective ACLs, ancestor validation,
and storage qualification remain operator responsibilities.

Hosted checks compile the native binaries and exercise incorrect usage,
relative-path rejection, and pre-open rejection of the runner's checkout
directory. On macOS, a bounded smoke test checks for a non-root runner and
trusted scratch storage on local APFS. It creates a private synthetic file,
expects `F_FULLFSYNC` success, and compares the file's identity, size,
modification and change times, and SHA-256 before and after the call. The
workflow summary records API acceptance or the reason the runner could not
safely exercise it. A failed probe or changed fingerprint fails the job.

The Windows job reports a positive-smoke evidence gap because GitHub-hosted
Windows runs as administrator with UAC disabled. Hosted acceptance covers
only the runner configuration. Representative storage and independent
power-loss evidence remain required by the [release gates](../../docs/release-gates.md).
[GitHub-hosted runner privileges](https://docs.github.com/en/actions/reference/runners/github-hosted-runners#administrative-privileges)

[Microsoft FlushFileBuffers](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-flushfilebuffers)
[Apple fcntl](https://developer.apple.com/library/archive/documentation/System/Conceptual/ManPages_iPhoneOS/man2/fcntl.2.html)

## Release evidence still required

- Validate the opened object and path. Start with internal local NTFS or
  APFS. Reject remote, removable, redirected, synchronized, and unknown
  storage, symlink or reparse traversal, hard links, and paths writable or
  replaceable by another account. Check ownership and effective ACLs on the
  file and its protecting directories. Use handle-based volume and security
  checks on Windows and descriptor-based filesystem, mode, and ACL checks on
  macOS. On Windows reject a missing or null DACL. Treat file or provisioning
  identity mismatches as errors, including a missing or replaced store.
  [Microsoft GetVolumeInformationByHandleW](https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-getvolumeinformationbyhandlew)
  [Microsoft GetSecurityInfo](https://learn.microsoft.com/en-us/windows/win32/api/aclapi/nf-aclapi-getsecurityinfo)
- For any candidate, run an offline fake-transport matrix. Inject short
  writes, truncation, invalid lengths and checksums, mismatched IDs, and a
  required flush failure at each barrier. Fail closed on full capacity,
  unsettled slots, and corruption anywhere in the store. Race separate
  processes for the same ID. Validate under the same exclusive lock used
  for the save. Preserve the snapshot's ordinal comparers and verify the
  complete snapshot after reopen. Assert zero fake mutations on every
  rejection. Retain claims across reopen and never recycle IDs while
  they can be retried. Trace the actual native calls and return values and
  prove an injected strong-flush failure cannot fall back to a weaker call.
- On each proposed production storage configuration, obtain independent
  evidence that the provisioned path and initialized file already survive
  power loss before apply for the preprovisioned candidate. For a multi-file
  candidate, qualify every required namespace transition and recovery path.
  For either design, show that an acknowledged save survives failure during
  a later save. The recovery oracle is the full set of previously
  acknowledged IDs and snapshots, compared against an independent log.
  A torn or unsettled save must block later mutation. Abrupt process exit
  and injected I/O faults exercise application recovery. They cannot show
  whether the OS, controller, or device retained the acknowledged bytes
  when power was removed.

**Operator blocker.** Supply representative NTFS and APFS storage profiles
and existing independently reviewed durability evidence, or arrange a
separate authorized storage qualification. This pass calls for no forced
reboot, power interruption, elevation, or tenant access. Until that evidence
and a candidate passing the offline matrix are available, keep desktop
journal writes disabled.
