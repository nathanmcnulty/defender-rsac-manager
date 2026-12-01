# Private portable desktop packages

The private GitHub Actions workflow builds a self-contained archive on each
target OS and architecture. Jobs labeled `fixture` exercise the harness.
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
This checks payload file repeatability on the same runner. The update test stages another verified copy of the same
archive before replacing the app directory. Removal deletes that directory
and checks that the external project survives. Archive byte reproducibility,
cross-version upgrades, signing, and OS-native installer and uninstaller
behavior require separate evidence.

Verify the downloaded archive against the artifact's `SHA256SUMS` before
extracting. On Linux, run `sha256sum -c SHA256SUMS` from the artifact directory.
