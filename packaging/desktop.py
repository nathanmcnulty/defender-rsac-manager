"""Publish and verify a host-native desktop package."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import plistlib
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
PRODUCT = ROOT / "app/DeviceControl.Desktop/DeviceControl.Desktop.csproj"
FIXTURE = ROOT / "packaging/SmokeFixture/SmokeFixture.csproj"
PLATFORMS = {"linux-x64": "linux", "win-x64": "win32", "osx-arm64": "darwin"}


def run(*args):
    return subprocess.run(args, cwd=ROOT, check=True)


def archive_payload(publish, temp, output, app, rid):
    executable = app + (".exe" if rid == "win-x64" else "")
    if not (publish / executable).is_file():
        raise RuntimeError(f"Publish output is missing the apphost {executable}")
    if rid == "osx-arm64":
        identifier = ("com.nathanmcnulty.devicecontrol" if app == PRODUCT.stem
                      else "com.nathanmcnulty.devicecontrol.packagingfixture")
        bundle = temp / f"{app}.app"
        contents = bundle / "Contents"
        contents.mkdir(parents=True)
        publish.rename(contents / "MacOS")
        with (contents / "Info.plist").open("wb") as stream:
            plistlib.dump({
                "CFBundleExecutable": executable,
                "CFBundleIdentifier": identifier,
                "CFBundleName": app,
                "CFBundlePackageType": "APPL",
                "CFBundleShortVersionString": "1.0.0",
                "CFBundleVersion": "1",
                "NSHighResolutionCapable": True,
            }, stream)
        archive = output / f"{app}-{rid}.zip"
        run("ditto", "-c", "-k", "--keepParent", bundle, archive)
        return archive, Path(bundle.name) / "Contents" / "MacOS" / executable

    archive_type = "zip" if rid == "win-x64" else "gztar"
    archive = shutil.make_archive(
        str(output / f"{app}-{rid}"), archive_type, root_dir=temp, base_dir=publish.name
    )
    return Path(archive), Path(publish.name) / executable


def check_smoke(executable, directory, product):
    directory.mkdir()
    env = os.environ.copy()
    for key in ("HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA",
                "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME"):
        profile = directory / key
        profile.mkdir()
        env[key] = str(profile)

    result = subprocess.run(
        [str(executable), "--smoke"], cwd=directory, env=env, timeout=90,
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding="utf-8", errors="replace",
    )
    # Prefix application output so it cannot be interpreted as a workflow command.
    for line in result.stdout.splitlines():
        print(f"smoke | {line}")
    result.check_returncode()

    lines = result.stdout.splitlines()
    required = ("Groups", "Policies", "Hunting") if product else ("FixtureWindow",)
    optional = ("CSV", "ProjectReopen") if product else ()
    checks = {}
    for name in (*required, *optional):
        passed = lines.count(f"SMOKE PASS {name}")
        skipped = lines.count(f"SMOKE SKIP {name}")
        if passed == 1 and skipped == 0:
            checks[name] = "passed"
        elif name in optional and passed == 0 and skipped == 1:
            checks[name] = "unavailable"
        else:
            raise RuntimeError(f"Missing or conflicting smoke result for {name}")
    return checks


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("rid", choices=PLATFORMS)
    parser.add_argument("output", type=Path)
    parser.add_argument("--product-smoke", action="store_true")
    args = parser.parse_args()
    if sys.platform != PLATFORMS[args.rid]:
        parser.error("Smoke requires the target OS")

    product = PRODUCT.is_file() and args.product_smoke
    kind = "product" if product else "fixture"
    project = PRODUCT if product else FIXTURE
    if not PRODUCT.is_file():
        product_status = "unavailable (desktop project absent at this commit)"
    elif not product:
        product_status = "unavailable (offline product smoke not selected)"
    else:
        product_status = "running"

    print(f"Checking {kind} package. Product status: {product_status}", flush=True)
    revision = subprocess.check_output(
        ["git", "rev-parse", "HEAD"], cwd=ROOT, text=True
    ).strip()
    output = args.output.resolve()
    output.mkdir(parents=True)
    if any(output.iterdir()):
        parser.error("Output directory must be empty")

    with tempfile.TemporaryDirectory(prefix="desktop-package-") as workspace:
        temp = Path(workspace)
        publish = temp / project.stem
        run("dotnet", "publish", project, "-c", "Release", "-r", args.rid,
            "--self-contained", "true", "-p:ContinuousIntegrationBuild=true", "-o", publish)
        archive, entry = archive_payload(publish, temp, output, project.stem, args.rid)
        digest = sha256(archive)
        extracted = temp / "extracted"
        if args.rid == "osx-arm64":
            run("ditto", "-x", "-k", archive, extracted)
            run("plutil", "-lint", extracted / entry.parents[1] / "Info.plist")
        else:
            options = {"filter": "data"} if args.rid == "linux-x64" else {}
            shutil.unpack_archive(archive, extracted, **options)
        checks = check_smoke(extracted / entry, temp / "smoke-workdir", product)

    if product:
        product_status = "partial" if "unavailable" in checks.values() else "passed"
    manifest = {
        "source_sha": revision,
        "kind": kind,
        "product_smoke": product_status,
        "runner_os": os.environ.get("RUNNER_OS", sys.platform),
        "runner_image": os.environ.get("ImageOS"),
        "runner_image_version": os.environ.get("ImageVersion"),
        "rid": args.rid,
        "configuration": "Release",
        "self_contained": True,
        "archive": archive.name,
        "archive_size_bytes": archive.stat().st_size,
        "sha256": digest,
        "entrypoint": entry.as_posix(),
        "smoke_checks": checks,
    }
    evidence = json.dumps(manifest, indent=2) + "\n"
    (output / "manifest.json").write_text(evidence, encoding="utf-8")
    (output / "SHA256SUMS").write_text(f"{digest}  {archive.name}\n", encoding="ascii")
    print(evidence)
    if summary := os.environ.get("GITHUB_STEP_SUMMARY"):
        with Path(summary).open("a", encoding="utf-8") as stream:
            stream.write(f"### Desktop package ({args.rid})\n\n"
                         f"Product smoke: **{product_status}**\n\n"
                         f"```json\n{evidence}```\n")
    if outputs := os.environ.get("GITHUB_OUTPUT"):
        with Path(outputs).open("a", encoding="utf-8") as stream:
            stream.write(f"kind={kind}\n")


if __name__ == "__main__":
    main()
