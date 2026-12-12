"""Stage and repackage the Windows Artifact Signing candidate on the CI runner."""
import argparse
import json
import os
from pathlib import Path

from desktop import PRODUCT, archive_payload, extract, sha256, tree_fingerprint, verify_lifecycle

APP = PRODUCT.stem
RID = "win-x64"
ENTRY = Path(APP) / f"{APP}.exe"
ARCHIVE = f"{APP}-{RID}.zip"
OWNED_ASSEMBLIES = (
    "DeviceControl.Desktop",
    "DeviceControl.Desktop.FilePublication",
    "DeviceControl.Desktop.Hunting",
    "DeviceControl.Desktop.Policies",
    "DeviceControl.Formats",
    "DeviceControl.Graph",
    "DeviceControl.Hunting",
    "DeviceControl.Intune",
    "DeviceControl.Intune.Adapters",
    "DeviceControl.Intune.Bridge",
    "DeviceControl.Projects",
)
SIGNING_FILES = (ENTRY, *(Path(APP) / f"{name}.dll" for name in OWNED_ASSEMBLIES))


def unsigned_receipt(unsigned, revision):
    receipt = json.loads((unsigned / "manifest.json").read_text(encoding="utf-8"))
    if (receipt["source_sha"], receipt["kind"], receipt["rid"], receipt["archive"],
            receipt["entrypoint"], receipt["product_smoke"]) != (
                revision, "product", RID, ARCHIVE, ENTRY.as_posix(), "passed"):
        raise RuntimeError("Unexpected unsigned package identity")
    reproducibility = receipt["reproducibility"]
    expected = {f"{APP}/{name}": digest
                for name, digest in reproducibility["payload_file_sha256"].items()}
    if (reproducibility["independent_same_sha_publishes_match_file_contents"] is not True
            or expected != receipt["installed_payload_file_sha256"]):
        raise RuntimeError("Unsigned reproducibility evidence does not match the payload")
    return receipt


def signing_paths(stage):
    deps = json.loads((stage / APP / f"{APP}.deps.json").read_text(encoding="utf-8"))
    target = deps["targets"][deps["runtimeTarget"]["name"]]
    owned_runtime = {
        name
        for library, assets in target.items()
        if deps["libraries"][library]["type"] == "project"
        for name in assets.get("runtime", {})
    }
    if owned_runtime != {f"{name}.dll" for name in OWNED_ASSEMBLIES}:
        raise RuntimeError("Published project assemblies differ from the signing allowlist")

    paths = [stage / entry for entry in SIGNING_FILES]
    for path in paths:
        if any(char in str(path) for char in ",\r\n"):
            raise RuntimeError("Signing path contains an action list delimiter")
        with path.open("rb") as stream:
            if stream.read(2) != b"MZ":
                raise RuntimeError(f"Expected a Windows PE file: {path.name}")
            stream.seek(0x3c)
            stream.seek(int.from_bytes(stream.read(4), "little"))
            if stream.read(4) != b"PE\0\0":
                raise RuntimeError(f"Expected a Windows PE header: {path.name}")
    return paths


def require_signing_changes(before, after):
    changes = {name for name in before.keys() | after.keys()
               if before.get(name) != after.get(name)}
    if before.keys() != after.keys() or changes != {p.as_posix() for p in SIGNING_FILES}:
        raise RuntimeError("Signing must change exactly the allowlisted files")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("phase", choices=("stage", "repack"))
    phase = parser.parse_args().phase
    root = Path(os.environ["RUNNER_TEMP"]) / "rsac-signing"
    unsigned = root / "unsigned"
    stage = root / "staged-payload"
    receipt = unsigned_receipt(unsigned, os.environ["APPROVED_SOURCE_SHA"])
    before = receipt["installed_payload_file_sha256"]

    if phase == "stage":
        extract(unsigned / ARCHIVE, receipt["sha256"], stage, RID, ENTRY)
        if tree_fingerprint(stage) != before:
            raise RuntimeError("Extracted payload differs from the unsigned receipt")
        with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as output:
            output.write("files=" + ",".join(map(str, signing_paths(stage))) + "\n")
        return

    signed = tree_fingerprint(stage)
    require_signing_changes(before, signed)
    output = root / "signed-candidate"
    output.mkdir()
    archive, entry, inventory, _ = archive_payload(stage / APP, stage, output, APP, RID)
    if inventory != signed or entry != ENTRY:
        raise RuntimeError("Staged signed payload changed before repackaging")
    digest = sha256(archive)
    smoke = root / "signed-lifecycle"
    smoke.mkdir()
    receipt["lifecycle"] = verify_lifecycle(
        archive, digest, smoke, RID, entry, True, inventory, full_payload=True,
    )
    receipt["signing"] = {
        "unsigned_archive_sha256": receipt["sha256"],
        "publisher_subject": os.environ["RSAC_SIGNING_SUBJECT"],
        "profile_eku": os.environ["RSAC_SIGNING_PROFILE_EKU"],
        "verified_timestamped_authenticode_files": [p.as_posix() for p in SIGNING_FILES],
    }
    receipt.update(sha256=digest, archive_size_bytes=archive.stat().st_size,
                   installed_payload_file_sha256=inventory)
    (output / "manifest.json").write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
    (output / "SHA256SUMS").write_text(f"{digest}  {archive.name}\n", encoding="ascii")
    print(f"Signed candidate SHA256 {digest}  {archive.name}")


if __name__ == "__main__":
    main()
