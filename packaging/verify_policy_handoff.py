"""Verify a Device Control policy handoff folder using its exported manifest."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat

FORMATS = {
    ("Windows", "WindowsXmlPair"): {"Groups.xml", "PolicyRules.xml"},
    ("MacOS", "MacJson"): {"DeviceControl.json"},
    ("MacOS", "MacMobileConfig"): {"DeviceControl.mobileconfig"},
}
DIGEST = re.compile(r"[a-fA-F0-9]{64}")


def valid_digest(value):
    return isinstance(value, str) and DIGEST.fullmatch(value) is not None


def regular_file(path):
    original = path.lstat()
    if not stat.S_ISREG(original.st_mode):
        raise ValueError(f"{path.name} must be a regular file in the handoff folder")
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0)
    flags |= getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)
    stream = os.fdopen(os.open(path, flags), "rb")
    current = os.fstat(stream.fileno())
    if not stat.S_ISREG(current.st_mode) or not os.path.samestat(original, current):
        stream.close()
        raise ValueError(f"{path.name} changed while opening it")
    return stream


def unique_json_keys(items):
    result = dict(items)
    if len(result) != len(items):
        raise ValueError("manifest.json contains repeated JSON keys")
    return result


def verify(folder, pinned_manifest=None):
    with regular_file(folder / "manifest.json") as stream:
        manifest_bytes = stream.read()
    manifest_digest = hashlib.sha256(manifest_bytes).hexdigest()
    if pinned_manifest is not None and manifest_digest != pinned_manifest.lower():
        raise ValueError("manifest.json does not match the supplied SHA-256")

    manifest = json.loads(manifest_bytes, object_pairs_hook=unique_json_keys)
    if not isinstance(manifest, dict) or type(manifest.get("schema")) is not int or manifest["schema"] != 1:
        raise ValueError("manifest.json must use handoff schema 1")
    platform, policy_format = manifest.get("platform"), manifest.get("format")
    if not isinstance(platform, str) or not isinstance(policy_format, str):
        raise ValueError("manifest.json is missing platform or format")
    expected = FORMATS.get((platform, policy_format))
    if expected is None:
        raise ValueError("manifest.json has an unsupported platform and format")
    expected = expected | {"Review.md"}
    revision = manifest.get("policyRevision")
    baseline = manifest.get("baselineRevision")
    if not valid_digest(revision) or (baseline is not None and not valid_digest(baseline)):
        raise ValueError("manifest.json has an invalid policy or baseline revision")
    version = manifest.get("appVersion")
    if not isinstance(version, str) or not version.strip():
        raise ValueError("manifest.json is missing the application version")

    entries = manifest.get("files")
    if not isinstance(entries, list):
        raise ValueError("manifest.json is missing the file inventory")
    inventory = {}
    for entry in entries:
        if not isinstance(entry, dict):
            raise ValueError("manifest.json has an invalid file entry")
        name, digest = entry.get("name"), entry.get("sha256")
        if not isinstance(name, str) or name not in expected or name in inventory or not valid_digest(digest):
            raise ValueError("manifest.json has an unexpected, repeated, or invalid file entry")
        inventory[name] = digest.lower()
    if inventory.keys() != expected:
        raise ValueError("manifest.json is missing an expected policy file or Review.md")

    for name, digest in sorted(inventory.items()):
        try:
            actual = hashlib.sha256()
            with regular_file(folder / name) as stream:
                for block in iter(lambda: stream.read(1024 * 1024), b""):
                    actual.update(block)
        except FileNotFoundError as error:
            raise ValueError(f"{name} is missing from the handoff") from error
        if actual.hexdigest() != digest:
            raise ValueError(f"{name} does not match its manifest SHA-256")

    return manifest, manifest_digest


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path, help="the exported Policy-handoff folder")
    parser.add_argument("--manifest-sha256", help="manifest digest supplied separately by the sender")
    args = parser.parse_args(argv)
    if args.manifest_sha256 is not None and not valid_digest(args.manifest_sha256):
        parser.error("--manifest-sha256 must be a 64-digit SHA-256")
    try:
        manifest, digest = verify(args.folder, args.manifest_sha256)
    except (OSError, ValueError) as error:
        parser.exit(1, f"Handoff verification failed: {str(error).encode('unicode_escape').decode('ascii')}\n")
    print(f"Verified {len(manifest['files'])} files for {manifest['platform']} ({manifest['format']}).")
    print(f"Manifest SHA-256: {digest}")
    print(f"Policy revision: {manifest['policyRevision']}")
    if manifest.get("baselineRevision"):
        print(f"Baseline revision: {manifest['baselineRevision']}")


if __name__ == "__main__":
    main()
