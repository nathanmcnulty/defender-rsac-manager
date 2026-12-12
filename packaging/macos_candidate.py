"""Sign and notarize a pinned desktop candidate on an Apple Silicon release Mac."""
import argparse
import json
from pathlib import Path
import platform
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile
from uuid import UUID

from desktop import MACH_O_MAGIC, PRODUCT, extract, run, sha256, tree_fingerprint, verify_lifecycle
from prepare_preview import verify_receipt
from verify_upgrade import inspect_payload

APP = PRODUCT.stem
RID = "osx-arm64"
ARCHIVE = f"{APP}-{RID}.zip"
BUNDLE = Path(f"{APP}.app")
CONTENTS = BUNDLE / "Contents"
ENTRY = CONTENTS / "MacOS" / APP
BUNDLE_ID = "com.nathanmcnulty.devicecontrol"
ENTITLEMENTS = {"com.apple.security.cs.allow-jit": True}


def write_json(path, value):
    path.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8")


def capture(*args):
    return subprocess.check_output(args, stderr=subprocess.STDOUT, text=True)


def signing_files(root, files):
    plist = plistlib.loads((root / CONTENTS / "Info.plist").read_bytes())
    if plist.get("CFBundleIdentifier") != BUNDLE_ID or plist.get("CFBundleExecutable") != APP:
        raise RuntimeError("Unexpected app bundle identity")
    native = []
    for name in sorted(files):
        path = Path(name)
        if path.parent != ENTRY.parent:
            continue
        with (root / path).open("rb") as stream:
            if stream.read(4) not in MACH_O_MAGIC:
                raise RuntimeError(f"Expected Mach-O code in Contents/MacOS: {path.name}")
        native.append(path)
    if ENTRY not in native:
        raise RuntimeError("Apphost is missing from the signing inventory")
    return native


def verify_signature(root, files, team):
    app = root / BUNDLE
    run("codesign", "--verify", "--deep", "--strict", app)
    for target in (app, *(root / path for path in files if path != ENTRY)):
        details = capture("codesign", "--display", "--verbose=4", target).splitlines()
        if (f"TeamIdentifier={team}" not in details
                or not any(line.startswith("Authority=Developer ID Application:") for line in details)
                or not any(line.startswith("Timestamp=") for line in details)
                or not any(re.search(r"\bflags=0x[0-9a-f]+\([^)]*\bruntime\b", line) for line in details)):
            raise RuntimeError(f"Expected timestamped Developer ID hardened signature: {target.name}")
        if target == app and f"Identifier={BUNDLE_ID}" not in details:
            raise RuntimeError("Unexpected signed bundle identifier")
    entitlements = subprocess.check_output(
        ["codesign", "--display", "--xml", "--entitlements", "-", app]
    )
    if plistlib.loads(entitlements) != ENTITLEMENTS:
        raise RuntimeError("The signed app has unexpected entitlements")


def verify_changes(before, after, native, *, stapled=False):
    code_resources = (CONTENTS / "_CodeSignature" / "CodeResources").as_posix()
    additions = {code_resources}
    if stapled:
        additions.add((CONTENTS / "CodeResources").as_posix())
    modified = {path.as_posix() for path in native}
    if (after.keys() - before.keys() != additions or before.keys() - after.keys()
            or {name for name in before if before[name] != after[name]} != modified):
        raise RuntimeError("Signing changed files outside the native code and signature inventory")


def stage(args):
    identities = capture("security", "find-identity", "-v", "-p", "codesigning")
    identity = re.compile(r"^\s*\d+\) " + args.identity + r' "Developer ID Application:[^"\n]+ \('
                          + args.team_id + r'\)"\s*$', re.M)
    if not identity.search(identities):
        raise RuntimeError("The specified Developer ID Application identity is unavailable")
    args.work.mkdir(mode=0o700)
    archive = args.work / ARCHIVE
    shutil.copyfile(args.unsigned / ARCHIVE, archive)
    digest = sha256(archive)
    if digest != args.unsigned_sha256:
        raise RuntimeError("Unsigned archive does not match its independent SHA-256 pin")
    manifest = args.work / "unsigned-manifest.json"
    shutil.copyfile(args.unsigned / "manifest.json", manifest)
    verify_receipt(manifest, RID, ARCHIVE, args.source_sha, digest, archive.stat().st_size)
    receipt = json.loads(manifest.read_bytes())
    before = receipt["installed_payload_file_sha256"]
    links = receipt.get("installed_payload_symlinks")
    if receipt.get("entrypoint") != ENTRY.as_posix() or not links or "signing" in receipt:
        raise RuntimeError("Expected an unsigned artifact with the macOS bundle layout")
    inspect_payload(archive, RID, ENTRY, before, full_payload=True, links=links)
    root = args.work / "staged"
    extract(archive, digest, root, RID, ENTRY)
    if tree_fingerprint(root, links=links) != before:
        raise RuntimeError("Extracted unsigned bundle differs from the manifest")

    native = signing_files(root, before)
    entitlements = args.work / "entitlements.plist"
    entitlements.write_bytes(plistlib.dumps(ENTITLEMENTS))
    options = ("--force", "--sign", args.identity, "--options", "runtime", "--timestamp")
    for path in native:
        if path != ENTRY:
            run("codesign", *options, root / path)
    run("codesign", *options, "--entitlements", entitlements, root / BUNDLE)
    verify_signature(root, native, args.team_id)
    signed = tree_fingerprint(root, links=links)
    verify_changes(before, signed, native)
    submission = args.work / "submission.zip"
    run("ditto", "-c", "-k", "--keepParent", root / BUNDLE, submission)
    submission_sha = sha256(submission)
    inspect_payload(submission, RID, ENTRY, signed, full_payload=True, links=links)
    write_json(args.work / "staged.json", {
        "unsigned_manifest": receipt,
        "team_id": args.team_id,
        "native": [path.as_posix() for path in native],
        "signed_files": signed,
        "submission_sha256": submission_sha,
    })


def accept_submission(work, submission, profile):
    # A confirmed ID can be waited on again. If a connection drops during
    # submission, preserve the journal and avoid automatically submitting twice.
    command = ("xcrun", "notarytool")
    options = ("--keychain-profile", profile, "--output-format", "json")
    response = work / "notary-submission.json"
    if not response.exists():
        with (work / "notary-submit-started").open("x"):
            pass
        # Keep the response in the private work directory even on tool failure.
        with response.open("xb") as output:
            subprocess.run([*command, "submit", submission, *options], stdout=output, check=True)
    submitted = json.loads(response.read_bytes())
    submission_id = str(UUID(submitted["id"]))
    wait = json.loads(subprocess.check_output(
        [*command, "wait", submission_id, "--timeout", "30m", *options]
    ))
    if wait.get("id") != submission_id:
        raise RuntimeError("Apple returned an unexpected notarization submission ID")
    if wait.get("status") in {"Accepted", "Invalid", "Rejected"}:
        with tempfile.TemporaryDirectory(prefix="notary-log-", dir=work) as temporary:
            log = Path(temporary) / "log.json"
            run(*command, "log", submission_id, "--keychain-profile", profile, log)
            log.replace(work / "notary-log.json")
    if wait.get("status") != "Accepted":
        raise RuntimeError(f"Apple has not accepted submission {submission_id}")
    return submission_id


def finish(args):
    if args.output.exists() or args.output.is_symlink():
        raise FileExistsError("The candidate output directory already exists")
    stage_receipt = json.loads((args.work / "staged.json").read_bytes())
    receipt = stage_receipt["unsigned_manifest"]
    native = list(map(Path, stage_receipt["native"]))
    links = receipt["installed_payload_symlinks"]
    submission_sha = stage_receipt["submission_sha256"]
    submission = args.work / "submission.zip"
    if sha256(submission) != submission_sha:
        raise RuntimeError("Submission archive changed after signing")
    team = stage_receipt["team_id"]
    with tempfile.TemporaryDirectory(prefix="notary-", dir=args.work) as temporary:
        temp = Path(temporary)
        extracted = temp / "signed"
        extract(submission, submission_sha, extracted, RID, ENTRY)
        if tree_fingerprint(extracted, links=links) != stage_receipt["signed_files"]:
            raise RuntimeError("Submission payload differs from the signed inventory")
        if signing_files(extracted, stage_receipt["signed_files"]) != native:
            raise RuntimeError("Submission native files differ from the signing inventory")
        verify_signature(extracted, native, team)
        submission_id = accept_submission(args.work, submission, args.notary_profile)
        app = extracted / BUNDLE
        run("xcrun", "stapler", "staple", app)
        files = tree_fingerprint(extracted, links=links)
        verify_changes(receipt["installed_payload_file_sha256"], files, native, stapled=True)
        final = temp / ARCHIVE
        run("ditto", "-c", "-k", "--keepParent", app, final)
        digest = sha256(final)
        inspect_payload(final, RID, ENTRY, files, full_payload=True, links=links)
        reopened = temp / "reopened"
        extract(final, digest, reopened, RID, ENTRY)
        verify_signature(reopened, native, team)
        run("xcrun", "stapler", "validate", reopened / BUNDLE)
        run("syspolicy_check", "distribution", reopened / BUNDLE)
        lifecycle = temp / "lifecycle"
        lifecycle.mkdir()
        receipt["lifecycle"] = verify_lifecycle(
            final, digest, lifecycle, RID, ENTRY, True, files, full_payload=True, links=links,
        )
        receipt["signing"] = {
            "unsigned_archive_sha256": receipt["sha256"],
            "submission_archive_sha256": submission_sha,
            "team_id": team,
            "timestamped_hardened_macho": [name.as_posix() for name in native],
            "notarization_submission_id": submission_id,
            "notarization": "Accepted",
            "stapled_ticket": "verified",
            "local_distribution_assessment": "passed",
        }
        receipt.update(sha256=digest, archive_size_bytes=final.stat().st_size,
                       installed_payload_file_sha256=files)
        args.output.mkdir(mode=0o700)
        try:
            shutil.copyfile(final, args.output / ARCHIVE)
            if sha256(args.output / ARCHIVE) != digest:
                raise RuntimeError("Candidate archive changed during publication")
            (args.output / "SHA256SUMS").write_text(f"{digest}  {ARCHIVE}\n", encoding="ascii")
            write_json(args.output / "manifest.json", receipt)
        except (OSError, RuntimeError):
            shutil.rmtree(args.output)
            raise
    print(f"Notarized candidate SHA256 {digest}  {ARCHIVE}")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    phases = parser.add_subparsers(dest="phase", required=True)
    staging = phases.add_parser("stage", help="Verify and sign the unsigned candidate locally")
    staging.add_argument("--unsigned", type=Path, required=True)
    staging.add_argument("--work", type=Path, required=True)
    staging.add_argument("--source-sha", required=True)
    staging.add_argument("--unsigned-sha256", required=True)
    staging.add_argument("--identity", required=True, help="The Keychain Developer ID Application fingerprint")
    staging.add_argument("--team-id", required=True)
    finishing = phases.add_parser("finish", help="Submit to Apple and qualify the final ZIP")
    finishing.add_argument("--work", type=Path, required=True)
    finishing.add_argument("--output", type=Path, required=True)
    finishing.add_argument("--notary-profile", required=True, help="The local notarytool Keychain profile name")
    args = parser.parse_args(argv)
    args.work = args.work.absolute()
    if sys.platform != "darwin" or platform.machine().lower() not in {"arm64", "aarch64"}:
        parser.error("macOS signing and smoke require an Apple Silicon Mac")
    if args.phase == "stage":
        args.unsigned = args.unsigned.absolute()
        args.source_sha = args.source_sha.lower()
        args.unsigned_sha256 = args.unsigned_sha256.lower()
        args.identity = args.identity.upper()
        if not (re.fullmatch(r"[0-9a-f]{40}", args.source_sha)
                and re.fullmatch(r"[0-9a-f]{64}", args.unsigned_sha256)
                and re.fullmatch(r"[0-9A-F]{40}", args.identity)
                and re.fullmatch(r"[0-9A-Z]{10}", args.team_id)):
            parser.error("Expected a full source SHA, archive SHA-256, Keychain fingerprint and Apple Team ID")
        try:
            stage(args)
        except (KeyError, ValueError, OSError, RuntimeError, subprocess.CalledProcessError) as error:
            parser.exit(1, f"Signing failed: {error}\n")
    else:
        import fcntl

        args.output = args.output.absolute()
        try:
            with (args.work / ".finish-lock").open("a") as lock:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                finish(args)
        except (KeyError, ValueError, OSError, RuntimeError, subprocess.CalledProcessError) as error:
            # CalledProcessError can include command arguments. Keep the
            # Keychain profile name out of the final diagnostic.
            detail = str(error)
            if isinstance(error, subprocess.CalledProcessError):
                detail = f"external command failed with exit code {error.returncode}"
            parser.exit(1, f"Notarization failed: {detail}\n")


if __name__ == "__main__":
    main()
