import json
from pathlib import Path
import subprocess
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from desktop import sha256
from macos_candidate import ARCHIVE, CONTENTS, ENTRY, accept_submission, finish, verify_changes
from prepare_preview import verify_receipt

SUBMISSION_ID = "bfd1fe0a-415c-4236-8ae9-3856a13827b0"


class MacosCandidateTests(unittest.TestCase):
    def test_signing_and_stapling_preserve_resources(self):
        native = [ENTRY, ENTRY.parent / "libhostfxr.dylib"]
        resource = (CONTENTS / "Resources" / "DeviceControl.Desktop.dll").as_posix()
        before = {**{path.as_posix(): "unsigned" for path in native}, resource: "original"}
        signed = {**before, **{path.as_posix(): "signed" for path in native},
                  (CONTENTS / "_CodeSignature" / "CodeResources").as_posix(): "seal"}
        ticket = (CONTENTS / "CodeResources").as_posix()
        verify_changes(before, signed, native)
        verify_changes(before, {**signed, ticket: "ticket"}, native, stapled=True)
        for altered in ({**signed, resource: "changed"}, {**signed, "unexpected": "new"},
                        {**signed, ENTRY.as_posix(): "unsigned"}):
            with self.subTest(altered=altered), self.assertRaisesRegex(RuntimeError, "outside"):
                verify_changes(before, altered, native)
        with self.assertRaisesRegex(RuntimeError, "outside"):
            verify_changes(before, signed, native, stapled=True)

    def test_rejected_submission_can_resume_without_another_upload(self):
        with tempfile.TemporaryDirectory() as temporary:
            work = Path(temporary)
            archive = work / "submission.zip"

            def submit(_command, *, stdout, check):
                self.assertTrue(check)
                stdout.write(json.dumps({"id": SUBMISSION_ID}).encode())

            def download_log(*command):
                command[-1].write_text("{}", encoding="utf-8")

            with (
                patch("macos_candidate.subprocess.run", side_effect=submit) as upload,
                patch("macos_candidate.subprocess.check_output", return_value=json.dumps(
                    {"id": SUBMISSION_ID, "status": "In Progress"}
                ).encode()) as wait,
                patch("macos_candidate.run", side_effect=download_log),
            ):
                with self.assertRaisesRegex(RuntimeError, "has not accepted"):
                    accept_submission(work, archive, "test-keychain-profile")
                wait.return_value = json.dumps({"id": SUBMISSION_ID, "status": "Accepted"}).encode()
                self.assertEqual(accept_submission(work, archive, "test-keychain-profile"), SUBMISSION_ID)
            upload.assert_called_once()
            self.assertEqual(json.loads((work / "notary-log.json").read_bytes()), {})

    def test_release_manifest_is_only_published_after_final_zip_checks(self):
        for lifecycle_failure in (True, False):
            with self.subTest(lifecycle_failure=lifecycle_failure), tempfile.TemporaryDirectory() as temporary:
                work = Path(temporary)
                output = work / "candidate"
                submission = work / "submission.zip"
                submission.write_bytes(b"signed submission")
                signed = {ENTRY.as_posix(): "signed"}
                links = {"link": "target"}
                unsigned = {
                    "archive": ARCHIVE, "kind": "product", "rid": "osx-arm64", "configuration": "Release",
                    "source_sha": "a" * 40, "self_contained": True, "sha256": "b" * 64,
                    "distribution": "portable-archive", "product_smoke": "passed",
                    "installed_payload_file_sha256": {ENTRY.as_posix(): "unsigned"},
                    "installed_payload_symlinks": links,
                }
                (work / "staged.json").write_text(json.dumps({
                    "unsigned_manifest": unsigned, "signed_files": signed,
                    "team_id": "TEAM012345", "native": [ENTRY.as_posix()],
                    "submission_sha256": sha256(submission),
                }), encoding="utf-8")

                def external_tool(*args):
                    if args[0] == "ditto":
                        args[-1].write_bytes(b"notarized final")
                    elif args[0] == "syspolicy_check":
                        self.assertFalse(output.exists())

                with (
                    patch("macos_candidate.extract"),
                    patch("macos_candidate.signing_files", return_value=[ENTRY]),
                    patch("macos_candidate.tree_fingerprint", return_value=signed),
                    patch("macos_candidate.verify_changes"),
                    patch("macos_candidate.verify_signature") as signatures,
                    patch("macos_candidate.inspect_payload") as inspect,
                    patch("macos_candidate.accept_submission", return_value=SUBMISSION_ID),
                    patch("macos_candidate.run", side_effect=external_tool) as tool,
                    patch("macos_candidate.verify_lifecycle") as lifecycle,
                ):
                    args = SimpleNamespace(work=work, output=output, notary_profile="local-profile")
                    if lifecycle_failure:
                        lifecycle.side_effect = RuntimeError("native smoke failed")
                        with self.assertRaisesRegex(RuntimeError, "native smoke failed"):
                            finish(args)
                        self.assertFalse(output.exists())
                        continue
                    lifecycle.return_value = {"portable_removal_preserved_project": True}
                    finish(args)
                digest = sha256(output / ARCHIVE)
                verify_receipt(output / "manifest.json", "osx-arm64", ARCHIVE,
                               unsigned["source_sha"], digest, (output / ARCHIVE).stat().st_size)
                recorded = json.loads((output / "manifest.json").read_bytes())
                self.assertEqual(recorded["installed_payload_symlinks"], links)
                self.assertEqual(recorded["signing"]["notarization_submission_id"], SUBMISSION_ID)
                self.assertEqual(recorded["signing"]["unsigned_archive_sha256"], unsigned["sha256"])
                self.assertEqual(recorded["signing"]["submission_archive_sha256"], sha256(submission))
                self.assertEqual(signatures.call_count, 2)
                self.assertEqual(inspect.call_args.kwargs["links"], links)
                self.assertEqual(lifecycle.call_args.kwargs["links"], links)
                self.assertTrue(any(call.args[:3] == ("xcrun", "stapler", "validate") for call in tool.call_args_list))

    def test_uncertain_upload_never_submits_twice(self):
        with tempfile.TemporaryDirectory() as temporary:
            work = Path(temporary)
            archive = work / "submission.zip"
            with patch("macos_candidate.subprocess.run", side_effect=subprocess.CalledProcessError(
                1, "xcrun"
            )) as upload:
                with self.assertRaises(subprocess.CalledProcessError):
                    accept_submission(work, archive, "test-keychain-profile")
                with self.assertRaises(ValueError):
                    accept_submission(work, archive, "test-keychain-profile")
            upload.assert_called_once()
