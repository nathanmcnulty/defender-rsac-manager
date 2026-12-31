from contextlib import redirect_stderr, redirect_stdout
from io import StringIO
import hashlib
import json
import os
from pathlib import Path
import plistlib
import re
import stat
import subprocess
import sys
import tempfile
from textwrap import dedent
import unittest
from unittest.mock import patch
from zipfile import ZipFile, ZipInfo

import desktop
from desktop import (PRODUCT, PRODUCT_CHECKS, archive_payload, check_smoke, parse_args,
                     sha256, tree_fingerprint, verify_lifecycle)
from verify_upgrade import inspect_payload, main, verify_artifact

RID = "win-x64"
ENTRY = Path("DeviceControl.Desktop", "DeviceControl.Desktop.exe")
PROJECT = "offline-smoke.dcproject"
LOCK = f"{PROJECT}.lock"


class MacBundleTests(unittest.TestCase):
    base = ["output", "--kind", "product", "--source-sha", "a" * 40]

    def test_bundle_versions_and_inventory(self):
        for flags, version, build in (
            ([], "1.0.0", "1"),
            (["--macos-version", "0.1.0", "--macos-build", "23"], "0.1.0", "23"),
        ):
            with self.subTest(flags=flags), tempfile.TemporaryDirectory() as directory, \
                 patch("desktop.run"):
                args = parse_args(desktop.argument_parser(), ["osx-arm64", *self.base, *flags])
                root = Path(directory)
                publish = root / PRODUCT.stem
                publish.mkdir()
                (publish / PRODUCT.stem).write_bytes(bytes.fromhex("cffaedfe"))
                _, entry, files, links = archive_payload(
                    publish, root, root, PRODUCT.stem, args.rid,
                    macos_version=args.macos_version, macos_build=args.macos_build,
                )
                self.assertEqual(links, {})
                plist = entry.parents[1] / "Info.plist"
                metadata = plistlib.loads((root / plist).read_bytes())
                self.assertEqual(metadata["CFBundleShortVersionString"], version)
                self.assertEqual(metadata["CFBundleVersion"], build)
                self.assertEqual(files[plist.as_posix()], sha256(root / plist))

    @unittest.skipIf(sys.platform == "win32", "The packager creates links on macOS")
    def test_macos_layout_keeps_exact_aliases_in_both_directions(self):
        with tempfile.TemporaryDirectory() as directory, patch("desktop.run"):
            root = Path(directory)
            publish = root / PRODUCT.stem
            publish.mkdir()
            (publish / PRODUCT.stem).write_bytes(bytes.fromhex("cffaedfe"))
            (publish / "runtime.dylib").write_bytes(bytes.fromhex("cffaedfe"))
            (publish / "managed.dll").write_bytes(b"MZ")
            _, entry, files, links = archive_payload(publish, root, root, PRODUCT.stem, "osx-arm64")
            bundle = entry.parents[1]
            managed_alias = bundle / "MacOS/managed.dll"
            native_alias = bundle / "Resources/runtime.dylib"
            self.assertEqual(links, {
                managed_alias.as_posix(): "../Resources/managed.dll",
                native_alias.as_posix(): "../MacOS/runtime.dylib",
            })
            self.assertEqual((root / managed_alias).read_bytes(), b"MZ")
            self.assertEqual((root / native_alias).read_bytes(), bytes.fromhex("cffaedfe"))
            self.assertNotIn(managed_alias.as_posix(), files)
            self.assertNotIn(native_alias.as_posix(), files)
            self.assertEqual(tree_fingerprint(root, links=links), files)
            with self.assertRaisesRegex(RuntimeError, "Unexpected symlink"):
                tree_fingerprint(root)
            (root / managed_alias).unlink()
            (root / managed_alias).symlink_to("../../outside.dll")
            with self.assertRaisesRegex(RuntimeError, "differ from the recorded inventory"):
                tree_fingerprint(root, links=links)

    def test_macos_zip_link_targets_validate_without_native_extraction(self):
        entry = Path("App.app/Contents/MacOS/App")
        native = entry.parent / "runtime.dylib"
        resource_alias = entry.parents[1] / "Resources/runtime.dylib"
        plist = entry.parents[1] / "Info.plist"
        expected_link = "../MacOS/runtime.dylib"
        for target, manifest_link, error in (
            (expected_link, expected_link, None),
            ("../MacOS/Other.dylib", expected_link, "differ from the recorded inventory"),
            ("../../outside.dylib", "../../outside.dylib", "Invalid macOS bundle symlink"),
            ("../MacOS/Other.dylib", "../MacOS/Other.dylib", "Invalid macOS bundle symlink"),
            (expected_link, None, "differ from the recorded inventory"),
        ):
            with self.subTest(target=target, manifest_link=manifest_link), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                for name in (entry, native, plist):
                    file = root / name
                    file.parent.mkdir(parents=True, exist_ok=True)
                    file.write_bytes(b"sample")
                inventory = tree_fingerprint(root)
                archive = root / "candidate.zip"
                with ZipFile(archive, "w") as package:
                    for name in inventory:
                        package.write(root / name, name)
                    alias = ZipInfo(resource_alias.as_posix())
                    alias.create_system = 3
                    alias.external_attr = (stat.S_IFLNK | 0o777) << 16
                    package.writestr(alias, target)
                links = {resource_alias.as_posix(): manifest_link} if manifest_link else {}
                if error:
                    with self.assertRaisesRegex(RuntimeError, error):
                        inspect_payload(archive, "osx-arm64", entry, inventory, full_payload=True, links=links)
                else:
                    self.assertEqual(
                        inspect_payload(archive, "osx-arm64", entry, inventory, full_payload=True, links=links),
                        inventory,
                    )

    def test_invalid_options_fail_during_argument_parsing(self):
        version = ["--macos-version", "0.1.0"]
        build = ["--macos-build", "2"]
        for rid, flags in (
            ("osx-arm64", version),
            ("osx-arm64", build),
            ("osx-arm64", ["--macos-version", "0.1.0-preview", *build]),
            ("osx-arm64", [*version, "--macos-build", "0"]),
            ("osx-arm64", [*version, "--macos-build", "02"]),
            ("win-x64", version + build),
        ):
            with self.subTest(rid=rid, flags=flags), redirect_stderr(StringIO()), \
                 self.assertRaises(SystemExit) as error:
                parse_args(desktop.argument_parser(), [rid, *self.base, *flags])
            self.assertEqual(error.exception.code, 2)


class PackagingCommandTests(unittest.TestCase):
    def test_preflight_errors_use_argparse_diagnostics(self):
        expected_sha = "a" * 40
        for host, revision, status, has_project, occupied, diagnostic in (
            ("win32", expected_sha, "", True, False, "Smoke requires the target OS and architecture"),
            ("linux", "b" * 40, "", True, False, "Expected source SHA"),
            ("linux", expected_sha, " M README.md", True, False, "requires a clean source checkout"),
            ("linux", expected_sha, "", False, False, "product project is missing"),
            ("linux", expected_sha, "", True, True, "Output directory must be empty"),
        ):
            with self.subTest(diagnostic=diagnostic), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                project = root / "project.csproj"
                if has_project:
                    project.touch()
                output = root / "output"
                if occupied:
                    output.mkdir()
                    (output / "occupied").touch()

                stderr = StringIO()
                with (patch("desktop.ROOT", root), patch("desktop.PRODUCT", project),
                      patch("desktop.sys.platform", host),
                      patch("desktop.platform.machine", return_value="x86_64"),
                      patch("desktop.subprocess.check_output", side_effect=[revision, status]),
                      redirect_stderr(stderr), self.assertRaises(SystemExit) as error):
                    desktop.main(["linux-x64", str(output), "--kind", "product", "--source-sha", expected_sha])

                self.assertEqual(error.exception.code, 2)
                self.assertIn(diagnostic, stderr.getvalue())


class SmokeDiagnosticsTests(unittest.TestCase):
    def test_timeout_keeps_partial_markers_and_stderr(self):
        timeout = subprocess.TimeoutExpired(
            ["desktop", "--smoke"], 90,
            output=b"DESKTOP_SMOKE_OK Groups\n",
            stderr=b"startup diagnostic\xff\n",
        )
        output = StringIO()
        with tempfile.TemporaryDirectory() as temporary, \
             patch("desktop.subprocess.run", side_effect=timeout), redirect_stdout(output):
            root = Path(temporary)
            with self.assertRaises(subprocess.TimeoutExpired):
                check_smoke(root / "desktop", root / "profile-updated", root / "projects", True)

        self.assertIn("Smoke timed out after 90 seconds (profile-updated).", output.getvalue())
        self.assertIn("smoke stdout | DESKTOP_SMOKE_OK Groups", output.getvalue())
        self.assertIn("smoke stderr | startup diagnostic\N{REPLACEMENT CHARACTER}", output.getvalue())


class ReleaseEvidenceTests(unittest.TestCase):
    def test_historical_candidate_matches_upgrade_pins(self):
        packaging = Path(__file__).resolve().parent
        earlier = json.loads((packaging / "upgrade-pins.json").read_text(encoding="utf-8"))["earlier"]
        guide = (packaging.parent / "docs" / "release-gates.md").read_text(encoding="utf-8")
        _, heading, remainder = guide.partition("## Hosted portable candidate\n")
        self.assertTrue(heading, "historical candidate section is missing")
        candidate = remainder.split("\n## ", 1)[0]
        run_url = (
            "https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/"
            f"{earlier['run_id']}"
        )
        self.assertIn(f"]({run_url})", candidate, "historical candidate run ID")
        source = re.search(r"product jobs built\s+`([0-9a-f]{40})`", candidate)
        self.assertIsNotNone(source, "historical candidate source SHA is missing")
        self.assertEqual(source[1], earlier["source_sha"], "historical candidate source SHA")

        rows = re.findall(
            r"^\| \[([\w-]+) job\]\(([^)]+)\) \| [^|]+ \| "
            r"\[`([^`]+)`\]\(([^)]+)\) \| `([0-9a-f]{64})` \|$",
            candidate,
            re.MULTILINE,
        )
        self.assertCountEqual([rid for rid, *_ in rows], earlier["sha256"], "historical candidate runtimes")
        for rid, job_url, archive, artifact_url, digest in rows:
            with self.subTest(rid=rid):
                self.assertTrue(job_url.startswith(f"{run_url}/job/"), "job run ID")
                self.assertTrue(artifact_url.startswith(f"{run_url}/artifacts/"), "artifact run ID")
                self.assertIn(archive, (f"DeviceControl.Desktop-{rid}.zip", f"DeviceControl.Desktop-{rid}.tar.gz"))
                self.assertEqual(digest, earlier["sha256"][rid], "archive SHA-256")


class UpgradeTests(unittest.TestCase):
    def setUp(self):
        workspace = tempfile.TemporaryDirectory()
        self.addCleanup(workspace.cleanup)
        self.root = Path(workspace.name)
        self.earlier = self.artifact("earlier", "a" * 40)
        self.later = self.artifact("later", "b" * 40)

    def artifact(self, name, commit, *, rid=RID, entry=ENTRY, bundle=False):
        directory = self.root / name
        directory.mkdir()
        archive = directory / f"DeviceControl.Desktop-{rid}.zip"
        with ZipFile(archive, "w") as package:
            package.writestr(entry.as_posix(), name)
            if bundle:
                package.writestr((entry.parents[1] / "Info.plist").as_posix(), "<plist/>")
        extracted = directory / "extracted"
        with ZipFile(archive) as package:
            package.extractall(extracted)
        digest = sha256(archive)
        payload_file = directory / "payload"
        payload_file.write_text(name, encoding="ascii")
        manifest = {
            "source_sha": commit,
            "kind": "product",
            "product_smoke": "passed",
            "distribution": "portable-archive",
            "rid": rid,
            "archive": archive.name,
            "archive_size_bytes": archive.stat().st_size,
            "entrypoint": entry.as_posix(),
            "sha256": digest,
            "installed_payload_file_sha256": tree_fingerprint(extracted),
            "reproducibility": {
                "payload_file_sha256": {entry.name: sha256(payload_file)}
            },
        }
        (directory / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
        (directory / "SHA256SUMS").write_text(f"{digest}  {archive.name}\n", encoding="ascii")
        return directory, {"source_sha": commit, "run_id": name, "sha256": {rid: digest}}

    def test_same_archive_cannot_substitute_for_later_artifact(self):
        with self.assertRaisesRegex(RuntimeError, "manifest source_sha"):
            verify_artifact(self.earlier[0], self.later[1], RID, self.root / "snapshot")

    def test_modified_archive_is_rejected(self):
        directory, _ = self.later
        (directory / f"DeviceControl.Desktop-{RID}.zip").write_bytes(b"modified")
        with (
            patch("verify_upgrade.sha256", wraps=sha256) as hash_archive,
            patch("desktop.extract") as extract,
            self.assertRaisesRegex(RuntimeError, "digest or size mismatch"),
        ):
            self.run_cli()
        extract.assert_not_called()
        self.assertEqual(hash_archive.call_count, 2)
        snapshot = hash_archive.call_args.args[0]
        self.assertFalse(snapshot.parent.parent.exists())

    def lifecycle(self, smoke):
        temp = self.root / "work"
        temp.mkdir()
        earlier, digest, entry, payload = verify_artifact(*self.earlier, RID, temp / "earlier-archive")
        later, later_digest, _, later_payload = verify_artifact(*self.later, RID, temp / "later-archive")
        with patch("desktop.check_smoke", side_effect=smoke) as mock:
            receipt = verify_lifecycle(
                earlier, digest, temp, RID, entry, True, payload,
                replacement=(later, later_digest, later_payload),
            )
        self.assertEqual(mock.call_count, 2)
        self.assertFalse((temp / "installed").exists())
        return receipt

    def run_cli(self, *options, rid=RID, directories=None, host="win32", machine="AMD64"):
        earlier_dir, earlier_pin = self.earlier
        later_dir, later_pin = self.later
        pins = self.root / "pins.json"
        pins.write_text(json.dumps({"earlier": earlier_pin, "later": later_pin}), encoding="utf-8")
        stdout = StringIO()
        with (
            patch("verify_upgrade.PINS", pins),
            patch("verify_upgrade.sys.argv", [
                "verify_upgrade.py", rid, *map(str, directories or (earlier_dir, later_dir)), *options
            ]),
            patch("verify_upgrade.sys.platform", host),
            patch("verify_upgrade.platform.machine", return_value=machine),
            redirect_stdout(stdout),
        ):
            main()
        return json.loads(stdout.getvalue())

    def run_candidate(self, *options, candidate_options=None, **kwargs):
        directory, pin = self.candidate
        if candidate_options is None:
            candidate_options = [
                "--candidate-source-sha", pin["source_sha"], "--candidate-sha256", pin["sha256"][kwargs.get("rid", RID)]
            ]
        return self.run_cli(*candidate_options, *options, directories=(self.later[0], directory), **kwargs)

    def test_candidate_requires_independent_full_pins(self):
        self.candidate = self.artifact("candidate", "c" * 40)
        sha = "--candidate-source-sha"
        digest = "--candidate-sha256"
        baseline = self.later[1]
        candidate_digest = self.candidate[1]["sha256"][RID]
        for options in (
            [sha, "c" * 40], [digest, candidate_digest],
            [sha, "c" * 39, digest, candidate_digest],
            [sha, "c" * 40, digest, "z" * 64],
            [sha, baseline["source_sha"], digest, candidate_digest],
            [sha, "c" * 40, digest, baseline["sha256"][RID]],
        ):
            with self.subTest(options=options), redirect_stderr(StringIO()), self.assertRaises(SystemExit):
                self.run_candidate("--verify-only", candidate_options=options)
        for options, error in (
            ([sha, "d" * 40, digest, candidate_digest], "manifest source_sha"),
            ([sha, "c" * 40, digest, "e" * 64], "manifest sha256"),
        ):
            with self.subTest(options=options), self.assertRaisesRegex(RuntimeError, error):
                self.run_candidate("--verify-only", candidate_options=options)

    def test_windows_preview_2_baseline_uses_the_independent_release_pin(self):
        directory, pin = self.later
        archive = self.earlier[0] / "DeviceControl.Desktop-win-x64.zip"
        baseline = {"tag": "v0.1.0-preview.2", "source_sha": "a" * 40,
                    "sha256": {RID: sha256(archive)}}
        options = ["--windows-preview-2", "--verify-only",
                   "--candidate-source-sha", pin["source_sha"],
                   "--candidate-sha256", pin["sha256"][RID]]
        with patch("verify_upgrade.WINDOWS_PREVIEW_2", baseline), patch("verify_upgrade.verify_lifecycle") as launch:
            receipt = self.run_cli(*options, directories=(archive, directory))
            self.assertIsNone(receipt["lifecycle"])
            self.assertEqual(receipt["artifacts"]["baseline"], {
                "release_tag": "v0.1.0-preview.2", "source_sha": "a" * 40,
                "sha256": baseline["sha256"][RID],
            })
            launch.assert_not_called()
            archive.write_bytes(b"substituted archive")
            with patch("verify_upgrade.inspect_payload") as inspect:
                with self.assertRaisesRegex(RuntimeError, "Published Preview 2 baseline SHA-256 mismatch"):
                    self.run_cli(*options, directories=(archive, directory))
            inspect.assert_not_called()

    def test_retained_baseline_requires_its_own_pins_and_candidate_pins(self):
        self.candidate = self.artifact("candidate", "c" * 40)
        digest = self.later[1]["sha256"][RID]
        pin_options = ["--baseline-source-sha", "b" * 40, "--baseline-sha256", digest]
        for options in (pin_options[:2], pin_options[2:],
                        ["--baseline-source-sha", "c" * 40, *pin_options[2:]],
                        ["--baseline-source-sha", "b" * 40, "--baseline-sha256", self.candidate[1]["sha256"][RID]],
                        [*pin_options, "--windows-preview-2"]):
            with self.subTest(options=options), redirect_stderr(StringIO()), self.assertRaises(SystemExit):
                self.run_candidate("--verify-only", *options)
        with redirect_stderr(StringIO()), self.assertRaises(SystemExit):
            self.run_cli("--verify-only", *pin_options)

    def test_retained_windows_baseline_uses_installed_inventory(self):
        self.candidate = self.artifact("candidate", "c" * 40)
        directory, pin = self.later
        options = ["--baseline-source-sha", pin["source_sha"], "--baseline-sha256", pin["sha256"][RID]]
        manifest_path = directory / "manifest.json"
        manifest = json.loads(manifest_path.read_text())
        # Signing changes the installed bytes without rewriting the reproducibility inventory.
        manifest["reproducibility"]["payload_file_sha256"][ENTRY.name] = "0" * 64
        manifest_path.write_text(json.dumps(manifest))
        receipt = self.run_candidate("--verify-only", *options)
        self.assertEqual(receipt["artifacts"]["baseline"], {
            "source_sha": pin["source_sha"], "sha256": pin["sha256"][RID],
        })
        manifest["installed_payload_file_sha256"].clear()
        manifest_path.write_text(json.dumps(manifest))
        with self.assertRaisesRegex(RuntimeError, "baseline extraction-root inventory"):
            self.run_candidate("--verify-only", *options)

    def test_retained_macos_baseline_verifies_links_and_passes_them_to_native_lifecycle(self):
        rid = "osx-arm64"
        entry = Path("DeviceControl.Desktop.app", "Contents", "MacOS", "DeviceControl.Desktop")
        self.later = self.artifact("mac-baseline", "b" * 40, rid=rid, entry=entry, bundle=True)
        self.candidate = self.artifact("mac-candidate", "c" * 40, rid=rid, entry=entry, bundle=True)
        directory, pin = self.later
        manifest_path = directory / "manifest.json"
        manifest = json.loads(manifest_path.read_text())
        archive = directory / manifest["archive"]
        alias = ZipInfo((entry.parents[1] / "Resources/runtime.dylib").as_posix())
        alias.create_system = 3
        alias.external_attr = (stat.S_IFLNK | 0o777) << 16
        target = "../MacOS/runtime.dylib"
        runtime = entry.with_name("runtime.dylib").as_posix()
        native_bytes = b"runtime"
        with ZipFile(archive, "a") as package:
            package.writestr(runtime, native_bytes)
            package.writestr(alias, target)
        digest = sha256(archive)
        manifest["installed_payload_file_sha256"][runtime] = hashlib.sha256(native_bytes).hexdigest()
        manifest["installed_payload_symlinks"] = {alias.filename: target}
        manifest.update(sha256=digest, archive_size_bytes=archive.stat().st_size)
        manifest_path.write_text(json.dumps(manifest))
        (directory / "SHA256SUMS").write_text(f"{digest}  {archive.name}\n", encoding="ascii")
        options = ["--baseline-source-sha", pin["source_sha"], "--baseline-sha256", digest]
        with patch("verify_upgrade.verify_lifecycle", return_value={}) as lifecycle:
            self.run_candidate(*options, rid=rid, host="darwin", machine="arm64")
            self.assertEqual(lifecycle.call_args.kwargs["links"], {alias.filename: target})
            self.assertIn(runtime, lifecycle.call_args.args[6])
        del manifest["installed_payload_symlinks"]
        manifest_path.write_text(json.dumps(manifest))
        with self.assertRaisesRegex(RuntimeError, "Bundle symlinks differ"):
            self.run_candidate("--verify-only", *options, rid=rid, host="linux")

    def test_candidate_verify_only_checks_macos_inventories_on_another_host(self):
        rid = "osx-arm64"
        entry = Path("DeviceControl.Desktop.app", "Contents", "MacOS", "DeviceControl.Desktop")
        self.later = self.artifact("mac-baseline", "b" * 40, rid=rid, entry=entry, bundle=True)
        self.candidate = self.artifact("mac-candidate", "c" * 40, rid=rid, entry=entry, bundle=True)
        with patch("desktop.run") as native, patch("verify_upgrade.verify_lifecycle") as lifecycle:
            receipt = self.run_candidate("--verify-only", rid=rid, host="linux")
        self.assertIsNone(receipt["lifecycle"])
        self.assertEqual(receipt["artifacts"]["baseline"]["run_id"], "mac-baseline")
        native.assert_not_called()
        lifecycle.assert_not_called()
        for artifact, key, error in (
            (self.candidate, "installed_payload_file_sha256", "candidate extraction-root"),
            (self.later, "reproducibility", "historical executable-root"),
        ):
            path = artifact[0] / "manifest.json"
            manifest = json.loads(path.read_text())
            if key == "reproducibility":
                manifest[key]["payload_file_sha256"].clear()
            else:
                del manifest[key][(entry.parents[1] / "Info.plist").as_posix()]
            path.write_text(json.dumps(manifest))
            with self.subTest(key=key), self.assertRaisesRegex(RuntimeError, error):
                self.run_candidate("--verify-only", rid=rid, host="linux")
            if key == "installed_payload_file_sha256":
                manifest[key] = tree_fingerprint(artifact[0] / "extracted")
                path.write_text(json.dumps(manifest))

    def test_candidate_staging_is_verified_before_first_smoke(self):
        rid = "osx-arm64"
        entry = Path("DeviceControl.Desktop.app", "Contents", "MacOS", "DeviceControl.Desktop")
        self.later = self.artifact("mac-baseline", "b" * 40, rid=rid, entry=entry, bundle=True)
        self.candidate = self.artifact("mac-candidate", "c" * 40, rid=rid, entry=entry, bundle=True)
        for altered, error in (("installed", "Extracted files differ"), ("staged", "Replacement files differ")):
            def extract(archive, _digest, destination, _rid, _entry, **_kwargs):
                with ZipFile(archive) as package:
                    package.extractall(destination)
                if destination.name == altered:
                    (destination / entry.parents[1] / "Info.plist").write_text("changed")

            with (
                self.subTest(altered=altered),
                patch("desktop.extract", side_effect=extract),
                patch("desktop.check_smoke") as smoke,
                self.assertRaisesRegex(RuntimeError, error),
            ):
                self.run_candidate(rid=rid, host="darwin", machine="arm64")
            smoke.assert_not_called()

    def test_candidate_smoke_preserves_external_project_and_lock(self):
        self.candidate = self.artifact("candidate", "c" * 40)
        executables = []

        def smoke(executable, _profile, projects, product):
            self.assertTrue(product)
            executables.append(executable)
            if len(executables) == 1:
                self.assertEqual(executable.read_text(), "later")
                self.assertEqual((executable.parents[2] / "staged" / ENTRY).read_text(), "candidate")
                (projects / PROJECT).write_bytes(b"project")
                (projects / LOCK).touch()
            else:
                self.assertEqual(executable.read_text(), "candidate")
                self.assertEqual((projects / PROJECT).read_bytes(), b"project")
                self.assertEqual((projects / LOCK).read_bytes(), b"")
            return list(PRODUCT_CHECKS)

        with patch("desktop.check_smoke", side_effect=smoke):
            receipt = self.run_candidate()
        self.assertEqual(executables, [executables[0]] * 2)
        self.assertTrue(receipt["lifecycle"]["portable_removal_preserved_project"])
        self.assertEqual(receipt["lifecycle"]["project_file_sha256"].keys(), {PROJECT, LOCK})

    def test_caller_paths_can_change_after_snapshot_verification(self):
        snapshots = []
        archive_name = f"DeviceControl.Desktop-{RID}.zip"
        callers = [directory / archive_name for directory, _ in (self.earlier, self.later)]

        def replace_caller_after_hash(path):
            digest = sha256(path)
            caller = callers[len(snapshots)]
            self.assertEqual(path.name, caller.name)
            self.assertNotEqual(path, caller)
            if os.name == "posix":
                self.assertEqual(path.parent.parent.stat().st_mode & 0o077, 0)
            replacement = caller.with_suffix(".replacement")
            replacement.write_bytes(b"changed caller bytes")
            replacement.replace(caller)
            snapshots.append(path)
            return digest

        with (
            patch("verify_upgrade.sha256", side_effect=replace_caller_after_hash),
            patch("desktop.check_smoke", side_effect=self.smoke) as smoke,
        ):
            receipt = self.run_cli()
        self.assertEqual(smoke.call_count, 2)
        self.assertTrue(receipt["lifecycle"]["portable_removal_preserved_project"])
        self.assertNotEqual(snapshots[0].parent, snapshots[1].parent)
        for snapshot in snapshots:
            self.assertFalse(snapshot.parent.parent.exists())

    def test_verify_only_checks_snapshots_and_cleans_up(self):
        snapshots = []

        def record_hash(path):
            snapshots.append(path)
            return sha256(path)

        with (
            patch("verify_upgrade.sha256", side_effect=record_hash),
            patch("verify_upgrade.verify_lifecycle") as lifecycle,
        ):
            receipt = self.run_cli("--verify-only")
        self.assertEqual(receipt, {
            "rid": RID,
            "artifacts": {
                name: {"source_sha": pin["source_sha"], "run_id": pin["run_id"], "sha256": pin["sha256"][RID]}
                for name, (_, pin) in (("earlier", self.earlier), ("later", self.later))
            },
            "lifecycle": None,
        })
        lifecycle.assert_not_called()
        self.assertEqual(len(snapshots), 2)
        for snapshot in snapshots:
            self.assertFalse(snapshot.parent.parent.exists())

    def smoke(self, executable, _profile, projects, _product):
        project = projects / PROJECT
        lock = projects / LOCK
        if executable.read_text(encoding="ascii") == "earlier":
            self.assertEqual(list(projects.iterdir()), [])
            project.write_bytes(b"prior project")
            lock.write_bytes(b"")
        else:
            self.assertEqual(executable.read_text(encoding="ascii"), "later")
            self.assertEqual(project.read_bytes(), b"prior project")
            self.assertEqual(lock.read_bytes(), b"")
        return list(PRODUCT_CHECKS)

    def test_replacement_uses_prior_project_and_lock_at_the_same_path(self):
        receipt = self.lifecycle(self.smoke)
        self.assertEqual(receipt["cross_version_replacement_and_smoke"], list(PRODUCT_CHECKS))
        self.assertEqual(receipt["project_file_sha256"].keys(), {PROJECT, LOCK})
        self.assertTrue(receipt["portable_removal_preserved_project"])

    def test_replacement_that_changes_lock_bytes_fails(self):
        def smoke(executable, profile, projects, product):
            checks = self.smoke(executable, profile, projects, product)
            if executable.read_text(encoding="ascii") == "later":
                (projects / LOCK).write_bytes(b"changed")
            return checks

        with self.assertRaisesRegex(RuntimeError, "Replacement smoke changed"):
            self.lifecycle(smoke)
        installed = self.root / "work" / "installed" / ENTRY
        self.assertEqual(installed.read_text(encoding="ascii"), "earlier")

    def test_same_archive_product_requires_sibling_lock_before_replacement(self):
        temp = self.root / "work"
        temp.mkdir()
        archive, digest, entry, payload = verify_artifact(
            *self.earlier, RID, temp / "archive"
        )

        def smoke(_executable, _profile, projects, _product):
            (projects / PROJECT).write_bytes(b"project")
            nested = projects / "nested"
            nested.mkdir(exist_ok=True)
            (nested / LOCK).write_bytes(b"")
            return list(PRODUCT_CHECKS)

        with patch("desktop.check_smoke", side_effect=smoke) as launch:
            with self.assertRaisesRegex(RuntimeError, "external project lock"):
                verify_lifecycle(archive, digest, temp, RID, entry, True, payload)
        launch.assert_called_once()
        self.assertFalse((temp / "staged").exists())

    def test_macos_tool_subprocess_output_stays_out_of_upgrade_receipt(self):
        rid = "osx-arm64"
        entry = Path("DeviceControl.Desktop.app", "Contents", "MacOS", "DeviceControl.Desktop")
        earlier, earlier_pin = self.artifact("mac-earlier", "a" * 40, rid=rid, entry=entry)
        later, later_pin = self.artifact("mac-later", "b" * 40, rid=rid, entry=entry)
        pins = self.root / "pins.json"
        pins.write_text(json.dumps({"earlier": earlier_pin, "later": later_pin}), encoding="utf-8")

        # Use a child interpreter to capture OS stderr independently of StringIO.
        cli = dedent("""
            from contextlib import redirect_stderr
            from io import StringIO
            from pathlib import Path
            import subprocess
            import sys
            from unittest.mock import patch

            import desktop
            import verify_upgrade

            mode = sys.argv.pop(1)
            run = desktop.run
            stub = '''
            import sys
            from zipfile import ZipFile, ZipInfo

            tool = sys.argv[1]
            if tool == "ditto":
                with ZipFile(sys.argv[-2]) as archive:
                    archive.extractall(sys.argv[-1])
            print(f"{tool} stdout")
            print(f"{tool} stderr", file=sys.stderr)
            if sys.argv[2] == "fail" and tool == "plutil":
                sys.exit(23)
            '''

            def native_command(tool, *args, **kwargs):
                return run(sys.executable, "-c", stub, tool, mode, *args, **kwargs)

            def smoke(_executable, _profile, projects, _product):
                (projects / "offline-smoke.dcproject").write_bytes(b"project")
                (projects / "offline-smoke.dcproject.lock").write_bytes(b"")
                return list(desktop.PRODUCT_CHECKS)

            verify_upgrade.PINS = Path(sys.argv.pop(1))
            with (
                patch("verify_upgrade.sys.platform", "darwin"),
                patch("verify_upgrade.platform.machine", return_value="arm64"),
                patch("desktop.run", side_effect=native_command),
                patch("desktop.check_smoke", side_effect=smoke),
            ):
                if mode == "cli":
                    verify_upgrade.main()
                else:
                    with redirect_stderr(StringIO()):
                        try:
                            verify_upgrade.main()
                        except subprocess.CalledProcessError as error:
                            sys.exit(error.returncode)
        """)
        for mode in ("cli", "embedded", "fail"):
            with self.subTest(mode=mode):
                result = subprocess.run(
                    [sys.executable, "-c", cli, mode, str(pins), rid, str(earlier), str(later)],
                    cwd=Path(__file__).resolve().parent, capture_output=True, text=True, timeout=30,
                )
                if mode == "fail":
                    self.assertEqual(result.returncode, 23, result.stderr)
                    self.assertEqual(result.stdout, "")
                else:
                    self.assertEqual(result.returncode, 0, result.stderr)
                    receipt = json.loads(result.stdout)
                    self.assertEqual(receipt["rid"], rid)
                    self.assertEqual(receipt["lifecycle"]["cross_version_replacement_and_smoke"],
                                     list(PRODUCT_CHECKS))
                expected_logs = [
                    f"{tool} {stream}"
                    for tool in ("ditto", "plutil")
                    for stream in ("stdout", "stderr")
                ]
                self.assertCountEqual(
                    result.stderr.splitlines(), expected_logs * (1 if mode == "fail" else 2)
                )

    def test_bundle_resource_checked_on_both_extractions(self):
        source = self.root / "source"
        contents = Path("Fixture.app", "Contents")
        entry = contents / "MacOS" / "Fixture"
        resource = contents / "Resources" / "fixture.txt"
        for path in (entry, contents / "Info.plist", resource):
            file = source / path
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_text(path.name, encoding="ascii")
        archive = self.root / "bundle.zip"
        with ZipFile(archive, "w") as package:
            for name in tree_fingerprint(source):
                package.write(source / name, name)
        digest = sha256(archive)

        def smoke(_executable, _profile, projects, _product):
            (projects / "fixture-project.txt").write_bytes(b"project")
            return ["FixtureWindow"]

        for name, altered, full_payload, error, smoke_calls in (
            ("unmodified", None, True, None, 2),
            ("legacy", "installed", False, None, 2),
            ("fresh", "installed", True, "Extracted files differ", 0),
            ("staged", "staged", True, "Replacement files differ", 1),
        ):
            with self.subTest(name=name):
                temp = self.root / name
                temp.mkdir()

                def native_command(*args, stdout):
                    self.assertIsNone(stdout)
                    if args[0] == "ditto":
                        destination = args[-1]
                        with ZipFile(args[-2]) as package:
                            package.extractall(destination)
                        if destination.name == altered:
                            (destination / resource).write_bytes(b"changed resource")
                    else:
                        self.assertEqual(args[0], "plutil")

                expected = tree_fingerprint(source if full_payload else source / entry.parent)
                with (
                    patch("desktop.run", side_effect=native_command),
                    patch("desktop.check_smoke", side_effect=smoke) as launch,
                ):
                    args = (archive, digest, temp, "osx-arm64", entry, False, expected)
                    if error:
                        with self.assertRaisesRegex(RuntimeError, error):
                            verify_lifecycle(*args, full_payload=full_payload)
                    else:
                        verify_lifecycle(*args, full_payload=full_payload)
                    self.assertEqual(launch.call_count, smoke_calls)
