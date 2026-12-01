import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

from desktop import PRODUCT_CHECKS, sha256, verify_lifecycle
from verify_upgrade import verify_artifact

RID = "win-x64"
ENTRY = Path("DeviceControl.Desktop", "DeviceControl.Desktop.exe")
PROJECT = "offline-smoke.dcproject"
LOCK = f"{PROJECT}.lock"


class UpgradeTests(unittest.TestCase):
    def setUp(self):
        workspace = tempfile.TemporaryDirectory()
        self.addCleanup(workspace.cleanup)
        self.root = Path(workspace.name)
        self.earlier = self.artifact("earlier", "a" * 40)
        self.later = self.artifact("later", "b" * 40)

    def artifact(self, name, commit):
        directory = self.root / name
        directory.mkdir()
        archive = directory / f"DeviceControl.Desktop-{RID}.zip"
        with ZipFile(archive, "w") as package:
            package.writestr(ENTRY.as_posix(), name)
        digest = sha256(archive)
        payload_file = directory / "payload"
        payload_file.write_text(name, encoding="ascii")
        manifest = {
            "source_sha": commit,
            "kind": "product",
            "product_smoke": "passed",
            "distribution": "portable-archive",
            "rid": RID,
            "archive": archive.name,
            "archive_size_bytes": archive.stat().st_size,
            "entrypoint": ENTRY.as_posix(),
            "sha256": digest,
            "reproducibility": {
                "payload_file_sha256": {ENTRY.name: sha256(payload_file)}
            },
        }
        (directory / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
        (directory / "SHA256SUMS").write_text(f"{digest}  {archive.name}\n", encoding="ascii")
        return directory, {"source_sha": commit, "sha256": {RID: digest}}

    def test_same_archive_cannot_substitute_for_later_artifact(self):
        with self.assertRaisesRegex(RuntimeError, "manifest source_sha"):
            verify_artifact(self.earlier[0], self.later[1], RID)

    def test_modified_archive_is_rejected(self):
        directory, pin = self.later
        (directory / f"DeviceControl.Desktop-{RID}.zip").write_bytes(b"modified")
        with self.assertRaisesRegex(RuntimeError, "digest or size mismatch"):
            verify_artifact(directory, pin, RID)

    def lifecycle(self, smoke):
        earlier, digest, entry, payload = verify_artifact(*self.earlier, RID)
        later, later_digest, _, later_payload = verify_artifact(*self.later, RID)
        temp = self.root / "work"
        temp.mkdir()
        with patch("desktop.check_smoke", side_effect=smoke) as mock:
            receipt = verify_lifecycle(
                earlier, digest, temp, RID, entry, True, payload,
                replacement=(later, later_digest, later_payload),
            )
        self.assertEqual(mock.call_count, 2)
        self.assertFalse((temp / "installed").exists())
        return receipt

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
