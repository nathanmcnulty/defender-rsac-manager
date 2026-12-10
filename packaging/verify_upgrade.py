"""Verify an offline replacement using pinned desktop builds."""
import argparse
from contextlib import redirect_stdout
import json
from pathlib import Path
import platform
import re
import shutil
import sys
import tempfile

from desktop import PLATFORMS, PRODUCT, sha256, tree_fingerprint, verify_lifecycle

PINS = Path(__file__).with_name("upgrade-pins.json")


def verify_artifact(directory, pin, rid, staging, *, full_payload=False):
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
    payload = (manifest["installed_payload_file_sha256"] if full_payload
               else manifest["reproducibility"]["payload_file_sha256"])
    return snapshot, digest, entry, payload


def inspect_payload(snapshot, rid, entry, expected, *, full_payload):
    # Inspect only the already digest-verified snapshot, with host-independent
    # extraction. Native lifecycle verification checks the actual install again.
    with tempfile.TemporaryDirectory(dir=snapshot.parent) as workspace:
        root = Path(workspace)
        options = {"filter": "data"} if rid == "linux-x64" else {}
        shutil.unpack_archive(snapshot, root, **options)
        inventory = tree_fingerprint(root)
        if entry.as_posix() not in inventory:
            raise RuntimeError(f"{snapshot.name}: archive is missing its entrypoint")
        if rid == "osx-arm64" and (entry.parents[1] / "Info.plist").as_posix() not in inventory:
            raise RuntimeError(f"{snapshot.name}: archive is missing Info.plist")
        actual = inventory if full_payload else tree_fingerprint(root / entry.parent)
        if actual != expected:
            scope = "candidate extraction-root" if full_payload else "historical executable-root"
            raise RuntimeError(f"{snapshot.name}: archive differs from {scope} inventory")
        return inventory


def verify_candidate(args, baseline_pin, candidate_pin, temp):
    baseline, digest, entry, legacy_payload = verify_artifact(
        args.earlier.resolve(), baseline_pin, args.rid, temp / "baseline-archive"
    )
    candidate, candidate_digest, candidate_entry, candidate_payload = verify_artifact(
        args.later.resolve(), candidate_pin, args.rid, temp / "candidate-archive", full_payload=True
    )
    if entry != candidate_entry:
        raise RuntimeError("Replacement uses a different archive entrypoint")
    baseline_payload = inspect_payload(baseline, args.rid, entry, legacy_payload, full_payload=False)
    inspect_payload(candidate, args.rid, entry, candidate_payload, full_payload=True)

    receipt = {
        "rid": args.rid,
        "artifacts": {
            "baseline": {"source_sha": baseline_pin["source_sha"], "run_id": baseline_pin["run_id"],
                         "sha256": digest},
            "candidate": {"source_sha": candidate_pin["source_sha"], "sha256": candidate_digest},
        },
        "lifecycle": None,
    }
    if not args.verify_only:
        with redirect_stdout(sys.stderr):
            receipt["lifecycle"] = verify_lifecycle(
                baseline, digest, temp, args.rid, entry, True, baseline_payload,
                replacement=(candidate, candidate_digest, candidate_payload),
                full_payload=True, extraction_stdout=2, stage_before_smoke=True,
            )
    return receipt


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("rid", choices=PLATFORMS)
    parser.add_argument("earlier", type=Path, help="artifact directory from run 46632867778 (candidate mode: 46733211210)")
    parser.add_argument("later", type=Path, help="artifact directory from run 46733211210 (candidate mode: candidate)")
    parser.add_argument("--candidate-source-sha", help="independently known full candidate commit SHA")
    parser.add_argument("--candidate-sha256", help="independently known candidate archive SHA-256")
    parser.add_argument("--verify-only", action="store_true", help="verify without launching")
    args = parser.parse_args()
    candidate_mode = args.candidate_source_sha is not None or args.candidate_sha256 is not None
    if candidate_mode:
        if not re.fullmatch(r"[0-9a-fA-F]{40}", args.candidate_source_sha or "") or not re.fullmatch(
            r"[0-9a-fA-F]{64}", args.candidate_sha256 or ""
        ):
            parser.error("Candidate mode requires both --candidate-source-sha (40 hex digits) "
                         "and --candidate-sha256 (64 hex digits)")
        candidate_pin = {
            "source_sha": args.candidate_source_sha.lower(),
            "sha256": {args.rid: args.candidate_sha256.lower()},
        }
    target_os, target_arches = PLATFORMS[args.rid]
    if not args.verify_only and (
        sys.platform != target_os or platform.machine().lower() not in target_arches
    ):
        parser.error("Smoke requires the target OS and architecture")

    pins = json.loads(PINS.read_text(encoding="utf-8"))
    if candidate_mode:
        baseline_pin = pins["later"]
        if (candidate_pin["source_sha"] == baseline_pin["source_sha"]
                or candidate_pin["sha256"][args.rid] == baseline_pin["sha256"][args.rid]):
            parser.error("Candidate source SHA and archive digest must differ from the baseline")
        with tempfile.TemporaryDirectory(prefix="desktop-upgrade-") as workspace:
            receipt = verify_candidate(args, baseline_pin, candidate_pin, Path(workspace))
        print(json.dumps(receipt, indent=2))
        return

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
