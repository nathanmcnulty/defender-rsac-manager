import hashlib
import json
from pathlib import Path
import tempfile
import unittest

from verify_policy_handoff import FORMATS, verify


class VerifyPolicyHandoffTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)

    def create(self, platform="Windows", policy_format="WindowsXmlPair"):
        entries = []
        for name in sorted(FORMATS[platform, policy_format] | {"Review.md"}):
            payload = f"Synthetic file {name}".encode()
            (self.root / name).write_bytes(payload)
            entries.append({"name": name, "sha256": hashlib.sha256(payload).hexdigest()})
        manifest = {
            "schema": 1, "platform": platform, "format": policy_format, "appVersion": "1.0.0",
            "policyRevision": "a" * 64, "baselineRevision": None, "files": entries,
        }
        self.write(manifest)
        return manifest

    def write(self, manifest):
        (self.root / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")

    def test_each_supported_format_and_optional_manifest_pin(self):
        for platform, policy_format in FORMATS:
            with self.subTest(policy_format=policy_format):
                expected = self.create(platform, policy_format)
                (self.root / ".DS_Store").touch()
                observed, digest = verify(self.root)
                self.assertEqual(expected, observed)
                self.assertEqual(verify(self.root, digest.upper()), (expected, digest))
                with self.assertRaisesRegex(ValueError, "supplied SHA-256"):
                    verify(self.root, "0" * 64)

    def test_rejects_changed_or_missing_payloads(self):
        self.create()
        report = self.root / "Review.md"
        report.write_text("changed", encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "Review.md does not match"):
            verify(self.root)
        report.unlink()
        with self.assertRaisesRegex(ValueError, "Review.md is missing"):
            verify(self.root)

    def test_rejects_ambiguous_incomplete_and_unsafe_manifest_entries(self):
        for name, mode in (("../Groups.xml", "escape"), ("PolicyRules.xml", "duplicate"), ("Groups.xml", "omit")):
            with self.subTest(mode=mode):
                manifest = self.create()
                if mode == "omit":
                    manifest["files"].pop(0)
                else:
                    manifest["files"][0]["name"] = name
                self.write(manifest)
                with self.assertRaisesRegex(ValueError, "file entry|missing an expected"):
                    verify(self.root)
        path = self.root / "manifest.json"
        path.write_text('{"schema": 1, "schema": 2}', encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "repeated JSON keys"):
            verify(self.root)

    def test_does_not_follow_replacement_symlinks(self):
        self.create()
        report = self.root / "Review.md"
        target = self.root / "other-review.txt"
        report.rename(target)
        try:
            report.symlink_to(target)
        except (OSError, NotImplementedError):
            self.skipTest("Cannot create symlinks in this test environment")
        with self.assertRaisesRegex(ValueError, "regular file"):
            verify(self.root)
