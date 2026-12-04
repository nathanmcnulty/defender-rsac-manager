"""Verify an offline replacement using the two pinned private desktop builds."""
import argparse
from contextlib import redirect_stdout
import json
from pathlib import Path
import platform
import shutil
import sys
import tempfile

from desktop import PLATFORMS, PRODUCT, sha256, verify_lifecycle

PINS = Path(__file__).with_name("upgrade-pins.json")


def verify_artifact(directory, pin, rid, staging):
    manifest = json.loads((directory / "manifest.json").read_text(encoding="utf-8"))
    app = PRODUCT.stem
    extension = ".tar.gz" if rid == "linux-x64" else ".zip"
    archive = directory / f"{app}-{rid}{extension}"
    if rid == "osx-arm64":
        entry = Path(f"{app}.app", "Contents", "MacOS", app)
    else:
        entry = Path(app, f"{app}.exe" if rid == "win-x64" else app)
    digest = pin["sha256"][rid]
    expected = {
        "source_sha": pin["source_sha"],
        "rid": rid,
        "kind": "product",
        "product_smoke": "passed",
        "distribution": "portable-archive",
        "archive": archive.name,
        "entrypoint": entry.as_posix(),
        "sha256": digest,
    }
    for key, value in expected.items():
        if manifest.get(key) != value:
            raise RuntimeError(f"{directory}: manifest {key} disagrees with expected {value}")
    if (directory / "SHA256SUMS").read_text(encoding="ascii").splitlines() != [
        f"{digest}  {archive.name}"
    ]:
        raise RuntimeError(f"{directory}: SHA256SUMS disagrees with the pinned digest")
    staging.mkdir()
    snapshot = staging / archive.name
    shutil.copyfile(archive, snapshot)
    if sha256(snapshot) != digest or snapshot.stat().st_size != manifest["archive_size_bytes"]:
        raise RuntimeError(f"{archive}: archive digest or size mismatch")
    payload = manifest["reproducibility"]["payload_file_sha256"]
    return snapshot, digest, entry, payload


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("rid", choices=PLATFORMS)
    parser.add_argument("earlier", type=Path, help="unpacked artifact directory from run 46632867778")
    parser.add_argument("later", type=Path, help="unpacked artifact directory from run 46733211210")
    parser.add_argument("--verify-only", action="store_true", help="check archive bytes without launching")
    args = parser.parse_args()
    target_os, target_arches = PLATFORMS[args.rid]
    if not args.verify_only and (
        sys.platform != target_os or platform.machine().lower() not in target_arches
    ):
        parser.error("Smoke requires the target OS and architecture")

    pins = json.loads(PINS.read_text(encoding="utf-8"))
    receipt = {
        "rid": args.rid,
        "artifacts": {
            name: {"source_sha": pin["source_sha"], "run_id": pin["run_id"],
                   "sha256": pin["sha256"][args.rid]}
            for name, pin in pins.items()
        },
        "lifecycle": None,
    }
    with tempfile.TemporaryDirectory(prefix="desktop-upgrade-") as workspace:
        temp = Path(workspace)
        earlier, digest, entry, payload = verify_artifact(
            args.earlier.resolve(), pins["earlier"], args.rid, temp / "earlier-archive"
        )
        later, later_digest, _, later_payload = verify_artifact(
            args.later.resolve(), pins["later"], args.rid, temp / "later-archive"
        )
        if not args.verify_only:
            with redirect_stdout(sys.stderr):
                receipt["lifecycle"] = verify_lifecycle(
                    earlier, digest, temp, args.rid, entry, True, payload,
                    replacement=(later, later_digest, later_payload),
                    extraction_stdout=2,  # OS stderr, even if Python's stderr is redirected.
                )
    print(json.dumps(receipt, indent=2))


if __name__ == "__main__":
    main()
