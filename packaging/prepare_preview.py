"""Stage a portable preview from three independently pinned archives."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import tempfile

from desktop import sha256

ARCHIVES = {
    "linux-x64": "DeviceControl.Desktop-linux-x64.tar.gz",
    "osx-arm64": "DeviceControl.Desktop-osx-arm64.zip",
    "win-x64": "DeviceControl.Desktop-win-x64.zip",
}


def read_pins(path):
    pins = {}
    for line in path.read_text(encoding="ascii").splitlines():
        entry = re.fullmatch(r"([0-9a-fA-F]{64}) [ *]([^ ]+)", line)
        if entry is None or entry[2] not in ARCHIVES.values() or entry[2] in pins:
            raise ValueError("Expected one SHA-256 pin per platform archive")
        pins[entry[2]] = entry[1].lower()
    if set(pins) != set(ARCHIVES.values()):
        raise ValueError("Expected one SHA-256 pin per platform archive")
    return pins


def verify_receipt(path, rid, name, source_sha, digest, size):
    contents = path.read_bytes()
    receipt = json.loads(contents)
    expected = {
        "source_sha": source_sha,
        "rid": rid,
        "archive": name,
        "sha256": digest,
        "archive_size_bytes": size,
        "kind": "product",
        "configuration": "Release",
        "product_smoke": "passed",
        "distribution": "portable-archive",
    }
    if not isinstance(receipt, dict):
        raise ValueError(f"{rid}: expected a desktop build manifest")
    for field, value in expected.items():
        if receipt.get(field) != value:
            raise ValueError(f"{rid}: build manifest {field} does not match the selected release artifact")
    if receipt.get("self_contained") is not True:
        raise ValueError(f"{rid}: build manifest must describe a self-contained release")
    return hashlib.sha256(contents).hexdigest()


def prepare(archives, receipts, pins, source_sha, tag, notes, output):
    with tempfile.TemporaryDirectory(prefix=".preview-staging-", dir=output.parent) as temporary:
        staging = Path(temporary)
        assets = staging / "assets"
        assets.mkdir()
        evidence = staging / "upgrade-evidence"
        inventory = []
        checksums = []
        for rid, name in ARCHIVES.items():
            archive = archives[rid]
            if archive.name != name:
                raise ValueError(f"{rid}: expected archive named {name}")
            snapshot = assets / name
            shutil.copyfile(archive, snapshot)
            digest = pins[name]
            if sha256(snapshot) != digest:
                raise ValueError(f"{name}: archive does not match its independent SHA-256 pin")
            size = snapshot.stat().st_size
            platform_evidence = evidence / rid
            platform_evidence.mkdir(parents=True)
            manifest = platform_evidence / "manifest.json"
            shutil.copyfile(receipts[rid], manifest)
            receipt_digest = verify_receipt(manifest, rid, name, source_sha, digest, size)
            checksum = f"{digest}  {name}\n"
            (platform_evidence / "SHA256SUMS").write_text(checksum, encoding="ascii")
            inventory.append({
                "rid": rid, "archive": name, "sha256": digest,
                "archive_size_bytes": size, "build_manifest_sha256": receipt_digest,
            })
            checksums.append(checksum)
        (assets / "SHA256SUMS").write_text("".join(checksums), encoding="ascii")
        (assets / "artifact-inventory.json").write_text(json.dumps({
            "status": "draft", "proposed_tag": tag, "source_sha_from_build_receipts": source_sha,
            "archives": inventory,
        }, indent=2) + "\n", encoding="utf-8")
        notes_text = notes.read_text(encoding="utf-8").rstrip()
        (staging / "release-notes.md").write_text(
            f"{notes_text}\n\n## Artifact verification\n\n"
            f"Build source: `{source_sha}`. Use `SHA256SUMS` to verify the three archives.\n",
            encoding="utf-8",
        )
        output.mkdir(mode=0o700)
        try:
            (staging / "release-notes.md").rename(output / "release-notes.md")
            evidence.rename(output / evidence.name)
            assets.rename(output / "assets")
        except OSError:
            shutil.rmtree(output)
            raise


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for rid in ARCHIVES:
        parser.add_argument(f"--{rid}", dest=rid, type=Path, required=True)
        parser.add_argument(f"--{rid}-manifest", dest=f"{rid}_manifest", type=Path, required=True,
                            help=f"desktop build manifest for the selected {rid} archive")
    parser.add_argument("--pins", type=Path, required=True, help="independently recorded release-layout SHA256SUMS")
    parser.add_argument("--source-sha", required=True, help="full binary build commit from the build receipts")
    parser.add_argument("--tag", required=True, help="proposed release tag")
    parser.add_argument("--notes", type=Path, required=True, help="reviewed draft release notes")
    parser.add_argument("--output", type=Path, required=True, help="new directory for the draft")
    args = parser.parse_args()
    if not re.fullmatch(r"[0-9a-fA-F]{40}", args.source_sha):
        parser.error("--source-sha requires a full 40-digit commit SHA")
    if not re.fullmatch(r"[0-9A-Za-z][0-9A-Za-z._-]*", args.tag):
        parser.error("--tag must be a simple release tag")
    try:
        prepare({rid: vars(args)[rid] for rid in ARCHIVES},
                {rid: vars(args)[f"{rid}_manifest"] for rid in ARCHIVES},
                read_pins(args.pins), args.source_sha.lower(), args.tag, args.notes, args.output.absolute())
    except (OSError, ValueError) as error:
        parser.error(str(error))
    print(f"Draft prepared at {args.output}")


if __name__ == "__main__":
    main()
