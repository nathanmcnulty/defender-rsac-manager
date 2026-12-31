"""Verify an offline replacement using pinned desktop builds."""
import argparse
from contextlib import redirect_stdout
import hashlib
import json
from pathlib import Path
import platform
import re
import shutil
import stat
import sys
import tempfile
from zipfile import ZipFile

from desktop import PLATFORMS, PRODUCT, sha256, tree_fingerprint, verify_bundle_links, verify_lifecycle

PINS = Path(__file__).with_name("upgrade-pins.json")
WINDOWS_PREVIEW_2 = {
    "tag": "v0.1.0-preview.2",
    "source_sha": "30bb3beab2a8e4afa12ab6e05c99e396eeff71cf",
    "sha256": {"win-x64": "23a94ad68b63ea2c831d214e2c1744690aa5011a003f0040d7084266aa9a327f"},
}


def verify_artifact(directory, pin, rid, staging, *, full_payload=False, include_links=False):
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
    links = manifest.get("installed_payload_symlinks", {})
    if not isinstance(links, dict) or (links and not (full_payload and rid == "osx-arm64")):
        raise RuntimeError(f"{directory}: unexpected installed payload symlinks")
    result = (snapshot, digest, entry, payload)
    return (*result, links) if include_links else result


def inspect_payload(snapshot, rid, entry, expected, *, full_payload, links=None, role="candidate"):
    # Inspect ZIP links as archive entries so verify-only works without macOS or
    # permission to create symlinks. Native lifecycle verifies ditto's output.
    if rid == "osx-arm64":
        inventory = {}
        actual_links = {}
        with ZipFile(snapshot) as package:
            for item in package.infolist():
                if item.filename in inventory or item.filename in actual_links:
                    raise RuntimeError(f"{snapshot.name}: duplicate ZIP entry {item.filename}")
                with package.open(item) as stream:
                    if stat.S_ISLNK(item.external_attr >> 16):
                        actual_links[item.filename] = stream.read(4096).decode("utf-8")
                    elif not item.is_dir():
                        inventory[item.filename] = hashlib.file_digest(stream, "sha256").hexdigest()
        verify_bundle_links(actual_links, links or {}, inventory)
    else:
        with tempfile.TemporaryDirectory(dir=snapshot.parent) as workspace:
            root = Path(workspace)
            options = {"filter": "data"} if rid == "linux-x64" else {}
            shutil.unpack_archive(snapshot, root, **options)
            inventory = tree_fingerprint(root)
    if entry.as_posix() not in inventory:
        raise RuntimeError(f"{snapshot.name}: archive is missing its entrypoint")
    if rid == "osx-arm64" and (entry.parents[1] / "Info.plist").as_posix() not in inventory:
        raise RuntimeError(f"{snapshot.name}: archive is missing Info.plist")
    prefix = entry.parent.as_posix() + "/"
    actual = inventory if full_payload else {
        name.removeprefix(prefix): digest for name, digest in inventory.items()
        if name.startswith(prefix)
    }
    if expected is not None and actual != expected:
        scope = f"{role} extraction-root" if full_payload else "historical executable-root"
        raise RuntimeError(f"{snapshot.name}: archive differs from {scope} inventory")
    return inventory


def verify_candidate(args, baseline_pin, candidate_pin, temp, *, retained_baseline=False):
    baseline_links = None
    if "tag" in baseline_pin:
        if args.rid != "win-x64":
            raise RuntimeError("The published Preview 2 baseline is pinned only for Windows x64")
        baseline = temp / args.earlier.name
        shutil.copyfile(args.earlier, baseline)
        digest = baseline_pin["sha256"][args.rid]
        if sha256(baseline) != digest:
            raise RuntimeError("Published Preview 2 baseline SHA-256 mismatch")
        app = PRODUCT.stem
        entry = Path(app, f"{app}.exe")
        # The trusted archive digest covers every file. Derive the comparison
        # inventory only after matching the independently pinned release digest.
        baseline_payload = inspect_payload(baseline, args.rid, entry, None, full_payload=True)
        baseline_reference = {"release_tag": baseline_pin["tag"]}
    elif retained_baseline:
        baseline, digest, entry, expected, baseline_links = verify_artifact(
            args.earlier.resolve(), baseline_pin, args.rid, temp / "baseline-archive",
            full_payload=True, include_links=True,
        )
        baseline_payload = inspect_payload(baseline, args.rid, entry, expected,
                                           full_payload=True, links=baseline_links, role="baseline")
        baseline_reference = {}
    else:
        baseline, digest, entry, legacy_payload = verify_artifact(
            args.earlier.resolve(), baseline_pin, args.rid, temp / "baseline-archive"
        )
        baseline_payload = inspect_payload(baseline, args.rid, entry, legacy_payload, full_payload=False)
        baseline_reference = {"run_id": baseline_pin["run_id"]}
    candidate, candidate_digest, candidate_entry, candidate_payload, links = verify_artifact(
        args.later.resolve(), candidate_pin, args.rid, temp / "candidate-archive",
        full_payload=True, include_links=True,
    )
    if entry != candidate_entry:
        raise RuntimeError("Replacement uses a different archive entrypoint")
    inspect_payload(candidate, args.rid, entry, candidate_payload, full_payload=True, links=links)

    receipt = {
        "rid": args.rid,
        "artifacts": {
            "baseline": {"source_sha": baseline_pin["source_sha"], **baseline_reference, "sha256": digest},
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
                links=baseline_links or None, replacement_links=links if links else None,
            )
    return receipt


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("rid", choices=PLATFORMS)
    parser.add_argument("earlier", type=Path, help="baseline artifact directory, or the Preview 2 ZIP with --windows-preview-2")
    parser.add_argument("later", type=Path, help="replacement artifact directory")
    parser.add_argument("--baseline-source-sha", help="independently known full retained baseline commit SHA")
    parser.add_argument("--baseline-sha256", help="independently known retained baseline archive SHA-256")
    parser.add_argument("--candidate-source-sha", help="independently known full candidate commit SHA")
    parser.add_argument("--candidate-sha256", help="independently known candidate archive SHA-256")
    parser.add_argument("--windows-preview-2", action="store_true",
                        help="use the published Windows x64 Preview 2 ZIP as the earlier argument")
    parser.add_argument("--verify-only", action="store_true", help="verify without launching")
    args = parser.parse_args()

    def read_pin(role, source_sha, digest):
        if source_sha is None and digest is None:
            return None
        if not re.fullmatch(r"[0-9a-fA-F]{40}", source_sha or "") or not re.fullmatch(
            r"[0-9a-fA-F]{64}", digest or ""
        ):
            parser.error(f"{role.title()} mode requires both --{role}-source-sha (40 hex digits) "
                         f"and --{role}-sha256 (64 hex digits)")
        return {"source_sha": source_sha.lower(), "sha256": {args.rid: digest.lower()}}

    candidate_pin = read_pin("candidate", args.candidate_source_sha, args.candidate_sha256)
    retained_pin = read_pin("baseline", args.baseline_source_sha, args.baseline_sha256)
    if args.windows_preview_2 and (not candidate_pin or args.rid != "win-x64"):
        parser.error("--windows-preview-2 requires Windows x64 candidate mode")
    if retained_pin and (not candidate_pin or args.windows_preview_2):
        parser.error("Retained baseline pins require candidate pins and cannot be used with --windows-preview-2")

    target_os, target_arches = PLATFORMS[args.rid]
    if not args.verify_only and (
        sys.platform != target_os or platform.machine().lower() not in target_arches
    ):
        parser.error("Smoke requires the target OS and architecture")

    pins = json.loads(PINS.read_text(encoding="utf-8"))
    if candidate_pin:
        baseline_pin = retained_pin or (WINDOWS_PREVIEW_2 if args.windows_preview_2 else pins["later"])
        if (candidate_pin["source_sha"] == baseline_pin["source_sha"]
                or candidate_pin["sha256"][args.rid] == baseline_pin["sha256"][args.rid]):
            parser.error("Candidate source SHA and archive digest must differ from the baseline")
        with tempfile.TemporaryDirectory(prefix="desktop-upgrade-") as workspace:
            receipt = verify_candidate(args, baseline_pin, candidate_pin, Path(workspace),
                                       retained_baseline=retained_pin is not None)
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
