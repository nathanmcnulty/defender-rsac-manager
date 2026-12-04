# Portable desktop packaging

The GitHub Actions workflow builds and smoke-tests a self-contained archive on
each target OS and architecture. It runs for pull requests from branches in the
canonical repository. Package and evidence uploads require a private repository.
Jobs labeled `fixture` exercise the harness.
Product evidence requires jobs labeled `product` at a commit containing both
the Avalonia project and packaging workflow.

From a clean checkout, with the .NET SDK specified in `packaging/global.json`
and Python 3.12 or later:

```sh
xvfb-run -a python3 packaging/desktop.py linux-x64 /absolute/empty/output \
  --kind product --source-sha "$(git rev-parse HEAD)"
```

Use `win-x64` or `osx-arm64` on those hosts with a desktop available. Use
`--kind fixture` to exercise the packaging automation by itself. Product
launches pass only `--smoke` and set an absolute external
`DEVICECONTROL_SMOKE_PROJECT_DIR`. The first launch creates the synthetic
`offline-smoke.dcproject` and the second reopens it read-only. The harness
checks the ordered native smoke markers and fingerprints the external project.

The manifest records the exact commit, SDK, runner, archive digest, and file
digests from two publishes with fresh intermediates at the same build path.
This checks payload file repeatability on the same runner. The separate
`installed_payload_file_sha256` inventory records the packaged files relative
to the extraction directory, including files such as the macOS bundle's
`Contents/Info.plist`. The harness checks that inventory on fresh extraction
and again on the staged copy before replacing the app directory. Removal
deletes that directory and checks that the external project survives. Archive byte reproducibility,
cross-version upgrades, signing, and OS-native installer and uninstaller
behavior require separate evidence.

Verify the downloaded archive against the artifact's `SHA256SUMS` before
extracting. On Linux, run `sha256sum -c SHA256SUMS` from the artifact directory.

## Cross-version portable check

Use locally available artifact directories from private runs 46632867778 and
46733211210, in that order. Each directory contains the product archive,
`manifest.json`, and `SHA256SUMS`. The verifier checks them against
`upgrade-pins.json` and prints a JSON receipt after the checks complete. It
copies each archive into a separate subdirectory of a private temporary
workspace, verifies those copies against the pins, and uses those copies for
native extraction. The workspace is removed when verification finishes.

```sh
xvfb-run -a python3 packaging/verify_upgrade.py linux-x64 /path/to/earlier /path/to/later
```

Use the matching RID on a Windows x64 or macOS arm64 desktop. Add
`--verify-only` to check the pinned archive bytes on any host. For a native
run, the earlier app creates a disposable external project and lock. The
later app reopens and exercises that project after the payload swap. The
verifier compares both files' digests after staging, launch, and removal.
The pinned archives have the older inventory rooted at the executable's
directory. On macOS their lifecycle file comparison covers `Contents/MacOS`.
The pinned SHA256 still covers the entire archive.
