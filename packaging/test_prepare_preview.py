from io import StringIO
import json
from pathlib import Path
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from unittest.mock import patch

from desktop import sha256
from prepare_preview import ARCHIVES, main


class PreparePreviewTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.output = self.root / "draft"
        self.pins = self.root / "independent-checksums"
        self.notes = self.root / "notes.md"
        self.notes.write_text("# Offline preview\n", encoding="utf-8")
        self.argv = ["prepare_preview.py", "--source-sha", "a" * 40, "--tag", "v0.1.0-preview.1",
                     "--pins", str(self.pins), "--notes", str(self.notes), "--output", str(self.output)]
        lines = []
        for rid, name in ARCHIVES.items():
            path = self.root / name
            path.write_bytes(rid.encode("ascii"))
            self.argv.extend((f"--{rid}", str(path)))
            digest = sha256(path)
            lines.append(f"{digest}  {name}\n")
            receipt = self.root / f"{rid}.json"
            receipt.write_text(json.dumps({
                "source_sha": "a" * 40, "rid": rid, "archive": name, "sha256": digest,
                "archive_size_bytes": path.stat().st_size,
                "kind": "product", "configuration": "Release", "product_smoke": "passed",
                "distribution": "portable-archive", "self_contained": True,
            }), encoding="utf-8")
            self.argv.extend((f"--{rid}-manifest", str(receipt)))
        self.pins.write_text("".join(lines), encoding="ascii")

    def test_stages_only_chosen_bytes_and_release_metadata(self):
        with patch("sys.argv", self.argv), redirect_stdout(StringIO()):
            main()
        assets = self.output / "assets"
        self.assertEqual({path.name for path in assets.iterdir()},
                         {*ARCHIVES.values(), "SHA256SUMS", "artifact-inventory.json"})
        self.assertEqual((assets / "SHA256SUMS").read_bytes(), self.pins.read_bytes())
        index = json.loads((assets / "artifact-inventory.json").read_text(encoding="utf-8"))
        self.assertEqual(index["source_sha_from_build_receipts"], "a" * 40)
        self.assertEqual(index["proposed_tag"], "v0.1.0-preview.1")
        for archive in index["archives"]:
            staged = assets / archive["archive"]
            self.assertEqual(staged.read_bytes(), (self.root / staged.name).read_bytes())
            self.assertEqual(archive["sha256"], sha256(staged))
            evidence = self.output / "upgrade-evidence" / archive["rid"]
            manifest = evidence / "manifest.json"
            self.assertEqual({path.name for path in evidence.iterdir()}, {"manifest.json", "SHA256SUMS"})
            self.assertEqual(manifest.read_bytes(), (self.root / f"{archive['rid']}.json").read_bytes())
            self.assertEqual(archive["build_manifest_sha256"], sha256(manifest))
            self.assertEqual((evidence / "SHA256SUMS").read_text(encoding="ascii"),
                             f"{archive['sha256']}  {staged.name}\n")
        self.assertIn("## Artifact verification",
                      (self.output / "release-notes.md").read_text(encoding="utf-8"))

    def test_mismatched_archive_leaves_no_output(self):
        (self.root / ARCHIVES["win-x64"]).write_bytes(b"different Windows payload")
        self.assertIn("does not match its independent SHA-256 pin", self.run_invalid())
        self.assertFalse(self.output.exists())

    def test_wrong_build_manifest_leaves_no_output(self):
        path = self.root / "win-x64.json"
        original = json.loads(path.read_text(encoding="utf-8"))
        for field, value in (("source_sha", "b" * 40), ("rid", "linux-x64"),
                             ("sha256", "0" * 64), ("archive_size_bytes", 0),
                             ("product_smoke", "not-run"), ("self_contained", False)):
            with self.subTest(field=field):
                path.write_text(json.dumps({**original, field: value}), encoding="utf-8")
                self.assertIn(f"manifest {field}" if field != "self_contained" else "self-contained",
                              self.run_invalid())
                self.assertFalse(self.output.exists())

    def test_duplicate_pin_leaves_no_output(self):
        original = self.pins.read_text(encoding="ascii")
        self.pins.write_text(original + original.splitlines()[0] + "\n", encoding="ascii")
        self.assertIn("Expected one SHA-256 pin per platform archive", self.run_invalid())
        self.assertFalse(self.output.exists())

    def test_existing_output_is_preserved(self):
        self.output.mkdir()
        sentinel = self.output / "keep.txt"
        sentinel.write_bytes(b"existing evidence")
        self.run_invalid()
        self.assertEqual(list(self.output.iterdir()), [sentinel])
        self.assertEqual(sentinel.read_bytes(), b"existing evidence")

    def test_failed_asset_move_removes_partial_draft(self):
        rename = Path.rename

        def fail_assets(source, target):
            if target == self.output / "assets":
                self.assertTrue((self.output / "release-notes.md").is_file())
                self.assertTrue((self.output / "upgrade-evidence" / "win-x64" / "manifest.json").is_file())
                raise OSError("Asset move failed")
            return rename(source, target)

        with patch.object(Path, "rename", autospec=True, side_effect=fail_assets):
            self.assertIn("Asset move failed", self.run_invalid())
        self.assertFalse(self.output.exists())
        self.assertEqual(list(self.root.glob(".preview-staging-*")), [])

    def run_invalid(self):
        diagnostics = StringIO()
        with patch("sys.argv", self.argv), redirect_stderr(diagnostics):
            with self.assertRaises(SystemExit) as raised:
                main()
        self.assertEqual(raised.exception.code, 2)
        return diagnostics.getvalue()
