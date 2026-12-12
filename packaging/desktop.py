"""Publish and verify a host-native desktop package."""
import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import platform
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
PACKAGING = ROOT / "packaging"
PRODUCT = ROOT / "app/DeviceControl.Desktop/DeviceControl.Desktop.csproj"
FIXTURE = ROOT / "packaging/SmokeFixture/SmokeFixture.csproj"
PLATFORMS = {
    "linux-x64": ("linux", {"x86_64", "amd64"}),
    "win-x64": ("win32", {"x86_64", "amd64"}),
    "osx-arm64": ("darwin", {"arm64", "aarch64"}),
}
PRODUCT_CHECKS = ("Groups", "Policies", "Hunting", "CSV", "ProjectReopen")
PROJECT_DIR_ENV = "DEVICECONTROL_SMOKE_PROJECT_DIR"
DEFAULT_MACOS_VERSION = "1.0.0"
DEFAULT_MACOS_BUILD = "1"
MACH_O_MAGIC = {
    bytes.fromhex(magic) for magic in (
        "feedface", "cefaedfe", "feedfacf", "cffaedfe",
        "cafebabe", "bebafeca", "cafebabf", "bfbafeca",
    )
}
MACOS_LINK_DIRECTORY = {"MacOS": "Resources", "Resources": "MacOS"}


def run(*args, cwd=ROOT, stdout=None):
    return subprocess.run(args, cwd=cwd, check=True, stdout=stdout)


def archive_payload(publish, temp, output, app, rid, *,
                    macos_version=DEFAULT_MACOS_VERSION, macos_build=DEFAULT_MACOS_BUILD):
    executable = app + (".exe" if rid == "win-x64" else "")
    if not (publish / executable).is_file():
        raise RuntimeError(f"Publish output is missing the apphost {executable}")
    if rid == "osx-arm64":
        identifier = ("com.nathanmcnulty.devicecontrol" if app == PRODUCT.stem
                      else "com.nathanmcnulty.devicecontrol.packagingfixture")
        bundle = temp / f"{app}.app"
        contents = bundle / "Contents"
        contents.mkdir(parents=True)
        macos = publish.rename(contents / "MacOS")
        resources = contents / "Resources"
        resources.mkdir()
        links = {}
        for item in sorted(macos.iterdir()):
            if item.is_symlink() or not item.is_file():
                raise RuntimeError(f"Unexpected macOS publish item: {item.name}")
            with item.open("rb") as stream:
                native = stream.read(4) in MACH_O_MAGIC
            if item.name == executable:
                if not native:
                    raise RuntimeError(f"Expected a Mach-O apphost: {item.name}")
                continue
            if native:
                alias, target = resources / item.name, f"../MacOS/{item.name}"
            else:
                item.rename(resources / item.name)
                alias, target = item, f"../Resources/{item.name}"
            alias.symlink_to(target)
            links[alias.relative_to(temp).as_posix()] = target
        with (contents / "Info.plist").open("wb") as stream:
            plistlib.dump({
                "CFBundleExecutable": executable,
                "CFBundleIdentifier": identifier,
                "CFBundleName": app,
                "CFBundlePackageType": "APPL",
                "CFBundleShortVersionString": macos_version,
                "CFBundleVersion": macos_build,
                "NSHighResolutionCapable": True,
            }, stream)
        archive = output / f"{app}-{rid}.zip"
        installed_files = tree_fingerprint(temp, links=links)
        run("ditto", "-c", "-k", "--keepParent", bundle, archive)
        entry = Path(bundle.name) / "Contents" / "MacOS" / executable
        return archive, entry, installed_files, links

    archive_type = "zip" if rid == "win-x64" else "gztar"
    installed_files = tree_fingerprint(temp)
    archive = shutil.make_archive(
        str(output / f"{app}-{rid}"), archive_type, root_dir=temp, base_dir=publish.name
    )
    return Path(archive), Path(publish.name) / executable, installed_files, {}


def check_smoke(executable, directory, project_dir, product):
    env = os.environ.copy()
    env[PROJECT_DIR_ENV] = str(project_dir)
    for key in ("HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA",
                "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME"):
        profile = directory / key
        profile.mkdir(parents=True)
        env[key] = str(profile)

    try:
        result = subprocess.run(
            [str(executable), "--smoke"], cwd=directory, env=env, timeout=90,
            capture_output=True, encoding="utf-8", errors="replace",
        )
    except subprocess.TimeoutExpired as error:
        print(f"Smoke timed out after {error.timeout} seconds ({directory.name}).", flush=True)
        log_smoke_output(error.stdout, error.stderr)
        raise
    log_smoke_output(result.stdout, result.stderr)
    result.check_returncode()

    if product:
        expected = [f"DESKTOP_SMOKE_OK {name}" for name in PRODUCT_CHECKS]
        expected.append("DESKTOP_SMOKE_OK")
        actual = [line for line in result.stdout.splitlines()
                  if line.startswith("DESKTOP_SMOKE_")]
        if actual != expected or "DESKTOP_SMOKE_FAILED" in result.stderr:
            raise RuntimeError("Product did not complete the ordered --smoke contract")
        return list(PRODUCT_CHECKS)
    if result.stdout.splitlines().count("SMOKE PASS FixtureWindow") != 1:
        raise RuntimeError("Fixture window did not pass")
    return ["FixtureWindow"]


def log_smoke_output(stdout, stderr):
    for stream, output in (("stdout", stdout), ("stderr", stderr)):
        # TimeoutExpired can carry bytes even when the child was opened in text mode.
        if isinstance(output, bytes):
            output = output.decode("utf-8", errors="replace")
        for line in (output or "").splitlines():
            print(f"smoke {stream} | {line}", flush=True)


def extract(archive, digest, destination, rid, entry, *, stdout=None):
    if sha256(archive) != digest:
        raise RuntimeError("Archive SHA256 mismatch")
    destination.mkdir()
    if rid == "osx-arm64":
        run("ditto", "-x", "-k", archive, destination, stdout=stdout)
        run("plutil", "-lint", destination / entry.parents[1] / "Info.plist",
            stdout=stdout)
    else:
        options = {"filter": "data"} if rid == "linux-x64" else {}
        shutil.unpack_archive(archive, destination, **options)


def verify_bundle_links(actual, expected, files):
    if actual != expected:
        raise RuntimeError("Bundle symlinks differ from the recorded inventory")
    for name, target in actual.items():
        path = PurePosixPath(name)
        parts = path.parts
        sibling = MACOS_LINK_DIRECTORY.get(path.parent.name)
        if (len(parts) != 4 or not parts[0].endswith(".app")
                or parts[1] != "Contents" or not sibling
                or path.is_absolute() or ".." in parts
                or target != f"../{sibling}/{path.name}"
                or (path.parent.parent / sibling / path.name).as_posix() not in files):
            raise RuntimeError(f"Invalid macOS bundle symlink: {name}")


def tree_fingerprint(directory, *, links=None):
    files = {}
    actual_links = {}
    for path in sorted(directory.rglob("*")):
        name = path.relative_to(directory).as_posix()
        if path.is_symlink():
            if links is None:
                raise RuntimeError(f"Unexpected symlink: {name}")
            actual_links[name] = os.readlink(path)
        elif path.is_file():
            files[name] = sha256(path)
    if links is not None:
        verify_bundle_links(actual_links, links, files)
    return files


def publish_payload(project, workspace, rid):
    workspace.mkdir()
    publish = workspace / project.stem
    run("dotnet", "publish", project, "-c", "Release", "-r", rid,
        "--self-contained", "true", "-p:ContinuousIntegrationBuild=true",
        f"-p:PathMap={workspace}=/_/packaging-build", "-warnaserror",
        "--artifacts-path", workspace / "build", "-o", publish, cwd=PACKAGING)
    return publish


def verify_lifecycle(archive, digest, temp, rid, entry, product, payload_files, *,
                     replacement=None, full_payload=False, extraction_stdout=None,
                     stage_before_smoke=False, links=None, replacement_links=None):
    installed = temp / "installed"
    staged = temp / "staged"
    previous = temp / "previous"
    projects = temp / "user-projects"
    projects.mkdir()

    # Pinned legacy manifests list files relative to the executable directory.
    payload_root = Path(".") if full_payload else entry.parent
    extract(archive, digest, installed, rid, entry, stdout=extraction_stdout)
    if tree_fingerprint(installed / payload_root, links=links) != payload_files:
        raise RuntimeError("Extracted files differ from the recorded payload")

    def check_replacement():
        if tree_fingerprint(staged / payload_root, links=update_links) != update_payload:
            raise RuntimeError("Replacement files differ from the recorded payload")

    update_archive, update_digest, update_payload = replacement or (archive, digest, payload_files)
    update_links = replacement_links if replacement else links
    if stage_before_smoke:
        extract(update_archive, update_digest, staged, rid, entry, stdout=extraction_stdout)
        check_replacement()
    fresh_checks = check_smoke(installed / entry, temp / "profile-fresh", projects, product)
    project_name = "offline-smoke.dcproject" if product else "fixture-project.txt"
    project_files = tree_fingerprint(projects)
    if project_name not in project_files or (projects / project_name).stat().st_size == 0:
        raise RuntimeError("Fresh smoke did not create the expected external project")
    if product and f"{project_name}.lock" not in project_files:
        raise RuntimeError("Fresh smoke did not create the external project lock")

    # Stage a verified replacement before touching the active app directory.
    if not stage_before_smoke:
        extract(update_archive, update_digest, staged, rid, entry, stdout=extraction_stdout)
    check_replacement()
    installed.rename(previous)
    try:
        staged.rename(installed)
        if tree_fingerprint(projects) != project_files:
            raise RuntimeError("Replacement changed the external project before launch")
        update_checks = check_smoke(installed / entry, temp / "profile-updated", projects, product)
        if tree_fingerprint(projects) != project_files:
            raise RuntimeError("Replacement smoke changed the external project")
    except Exception:
        if installed.exists():
            installed.rename(staged)
        previous.rename(installed)
        raise

    shutil.rmtree(previous)
    shutil.rmtree(installed)
    if installed.exists() or tree_fingerprint(projects) != project_files:
        raise RuntimeError("Portable removal did not preserve the external project")
    update_key = ("cross_version_replacement_and_smoke" if replacement is not None
                  else "same_artifact_replacement_and_smoke")
    return {
        "fresh_extraction_and_smoke": fresh_checks,
        update_key: update_checks,
        "portable_removal_preserved_project": True,
        "project_file_sha256": project_files,
    }


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def argument_parser():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("rid", choices=PLATFORMS)
    parser.add_argument("output", type=Path)
    parser.add_argument("--kind", required=True, choices=("fixture", "product"))
    parser.add_argument("--source-sha", required=True)
    parser.add_argument("--macos-version", metavar="X.Y.Z", help="CFBundleShortVersionString")
    parser.add_argument("--macos-build", metavar="N", help="Positive integer CFBundleVersion")
    return parser


def parse_args(parser, argv=None):
    args = parser.parse_args(argv)
    if args.macos_version is not None or args.macos_build is not None:
        if args.rid != "osx-arm64":
            parser.error("--macos-version and --macos-build require osx-arm64")
        if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", args.macos_version or ""):
            parser.error("Specify --macos-version as three numbers separated by dots")
        if not re.fullmatch(r"[1-9][0-9]*", args.macos_build or ""):
            parser.error("Specify --macos-build as a positive integer without leading zeros")
    else:
        args.macos_version, args.macos_build = DEFAULT_MACOS_VERSION, DEFAULT_MACOS_BUILD
    return args


def main(argv=None):
    parser = argument_parser()
    args = parse_args(parser, argv)
    target_os, target_arches = PLATFORMS[args.rid]
    if sys.platform != target_os or platform.machine().lower() not in target_arches:
        parser.error("Smoke requires the target OS and architecture")

    product = args.kind == "product"
    project = PRODUCT if product else FIXTURE
    revision = subprocess.check_output(
        ["git", "rev-parse", "HEAD"], cwd=ROOT, text=True
    ).strip()
    if revision != args.source_sha:
        parser.error(f"Expected source SHA {args.source_sha}, checked out {revision}")
    if subprocess.check_output(
        ["git", "status", "--porcelain", "--untracked-files=all"], cwd=ROOT, text=True
    ).strip():
        parser.error("Packaging requires a clean source checkout")
    if not project.is_file():
        parser.error(f"{args.kind} project is missing at {revision}: {project.relative_to(ROOT)}")

    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    if any(output.iterdir()):
        parser.error("Output directory must be empty")
    sdk = subprocess.check_output(["dotnet", "--version"], cwd=PACKAGING, text=True).strip()

    with tempfile.TemporaryDirectory(prefix="desktop-package-") as workspace:
        temp = Path(workspace)
        build = temp / "publish-work"
        first = temp / "first"
        first.mkdir()
        publish = publish_payload(project, build, args.rid).rename(first / project.stem)
        # Rebuild at the same path so SDK-generated sources have matching paths.
        shutil.rmtree(build)
        repeat = publish_payload(project, build, args.rid)
        payload_files = tree_fingerprint(publish)
        repeated_files = tree_fingerprint(repeat)
        differences = [name for name in sorted(payload_files.keys() | repeated_files.keys())
                       if payload_files.get(name) != repeated_files.get(name)]
        if differences:
            raise RuntimeError(f"Independent publishes differ: {', '.join(differences)}")
        archive, entry, installed_files, links = archive_payload(
            publish, publish.parent, output, project.stem, args.rid,
            macos_version=args.macos_version, macos_build=args.macos_build,
        )
        digest = sha256(archive)
        lifecycle = verify_lifecycle(
            archive, digest, temp, args.rid, entry, product, installed_files,
            full_payload=True, links=links if args.rid == "osx-arm64" else None,
        )

    manifest = {
        "source_sha": revision,
        "kind": args.kind,
        "product_smoke": "passed" if product else "not-run",
        "distribution": "portable-archive",
        "native_installer": "not-tested",
        "cross_version_update": "not-tested",
        "runner_os": os.environ.get("RUNNER_OS", sys.platform),
        "runner_image": os.environ.get("ImageOS"),
        "runner_image_version": os.environ.get("ImageVersion"),
        "rid": args.rid,
        "dotnet_sdk": sdk,
        "configuration": "Release",
        "self_contained": True,
        "archive": archive.name,
        "archive_size_bytes": archive.stat().st_size,
        "sha256": digest,
        "entrypoint": entry.as_posix(),
        "installed_payload_file_sha256": installed_files,
        "reproducibility": {
            "independent_same_sha_publishes_match_file_contents": True,
            "archive_byte_reproducibility": "not-tested",
            "payload_file_sha256": payload_files,
        },
        "lifecycle": lifecycle,
    }
    if links:
        manifest["installed_payload_symlinks"] = links
    evidence = json.dumps(manifest, indent=2) + "\n"
    (output / "manifest.json").write_text(evidence, encoding="utf-8")
    (output / "SHA256SUMS").write_text(f"{digest}  {archive.name}\n", encoding="ascii")
    print(f"{args.kind} portable lifecycle passed for {revision} ({args.rid}).")
    print(f"SHA256 {digest}  {archive.name}")
    if summary := os.environ.get("GITHUB_STEP_SUMMARY"):
        with Path(summary).open("a", encoding="utf-8") as stream:
            stream.write(f"### {args.kind} portable package ({args.rid})\n\n"
                         f"Source commit `{revision}`\n\n"
                         f"Product smoke **{manifest['product_smoke']}**\n\n"
                         f"Same-artifact replacement and portable removal verified. "
                         f"See the artifact manifest for file digests.\n")


if __name__ == "__main__":
    main()
