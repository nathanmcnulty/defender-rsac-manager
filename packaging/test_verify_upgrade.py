from contextlib import redirect_stdout
from io import StringIO
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from textwrap import dedent
import unittest
from unittest.mock import patch
from zipfile import ZipFile

from desktop import PRODUCT_CHECKS, sha256, tree_fingerprint, verify_lifecycle
from verify_upgrade import main, verify_artifact

RID = "win-x64"
ENTRY = Path("DeviceControl.Desktop", "DeviceControl.Desktop.exe")
PROJECT = "offline-smoke.dcproject"
LOCK = f"{PROJECT}.lock"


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

    def artifact(self, name, commit, *, rid=RID, entry=ENTRY):
        directory = self.root / name
        directory.mkdir()
        archive = directory / f"DeviceControl.Desktop-{rid}.zip"
        with ZipFile(archive, "w") as package:
            package.writestr(entry.as_posix(), name)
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

    def run_cli(self, *options):
        earlier_dir, earlier_pin = self.earlier
        later_dir, later_pin = self.later
        pins = self.root / "pins.json"
        pins.write_text(json.dumps({"earlier": earlier_pin, "later": later_pin}), encoding="utf-8")
        stdout = StringIO()
        with (
            patch("verify_upgrade.PINS", pins),
            patch("verify_upgrade.sys.argv", ["verify_upgrade.py", RID, str(earlier_dir), str(later_dir), *options]),
            patch("verify_upgrade.sys.platform", "win32"),
            patch("verify_upgrade.platform.machine", return_value="AMD64"),
            redirect_stdout(stdout),
        ):
            main()
        return json.loads(stdout.getvalue())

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
            self.assertIsNone(self.run_cli("--verify-only")["lifecycle"])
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
            from zipfile import ZipFile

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
