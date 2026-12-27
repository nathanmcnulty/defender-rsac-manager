from pathlib import Path
import json
import plistlib
import subprocess
import sys
import tempfile
import unittest


class VerifyExportsTests(unittest.TestCase):
    def verify(self, pair=None, change=None, change_profile=False, missing_declaration=None):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            fixtures = root / "fixtures"
            fixtures.mkdir()

            def profile(policy):
                return {
                    "PayloadType": "Configuration",
                    "PayloadContent": [{
                        "PayloadType": "com.microsoft.wdav",
                        "deviceControl": {"policy": policy},
                        "dlp": {"features": [{"name": "DC_in_dlp", "state": "enabled"}]},
                    }],
                }

            def policy(name):
                return {"rules": [{"name": name, "flags": [False, True, None]}], "version": 1}

            original = policy("Original")
            legacy = plistlib.dumps(profile(json.dumps(original))).split(b"\n", 1)[1]
            (fixtures / "demo.mobileconfig").write_bytes(legacy)
            (fixtures / "deny_removable_media_except_kingston.json").write_text(json.dumps(original))

            for name, rule in (("created", "Original"), ("edited", "Synthetic edit <&>")):
                exported = dict(reversed(list(policy(rule).items())))
                if name == pair:
                    change(exported)
                encoded = json.dumps(exported)
                exported_profile = profile(encoded)
                if name == "edited" and change_profile:
                    exported_profile["PayloadDisplayName"] = "Unexpected edit"
                (root / f"{name}.json").write_bytes(encoded.encode())
                data = plistlib.dumps(exported_profile)
                if name == missing_declaration:
                    data = data.split(b"\n", 1)[1]
                    self.assertEqual(plistlib.loads(data, fmt=plistlib.FMT_XML), exported_profile)
                (root / f"{name}.mobileconfig").write_bytes(data)

            verifier = Path(__file__).with_name("verify-exports.py")
            return subprocess.run(
                [sys.executable, str(verifier), str(fixtures), str(root)],
                capture_output=True, text=True,
            )

    def test_reordered_object_members_pass(self):
        result = self.verify()
        self.assertEqual(result.returncode, 0, result.stderr)

    def test_generated_output_requires_xml_declaration(self):
        for name in ("created", "edited"):
            with self.subTest(name=name):
                result = self.verify(missing_declaration=name)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(f"{name}: expected an XML declaration at byte zero", result.stderr)

    def test_created_boolean_cannot_be_replaced_with_integer(self):
        result = self.verify("created", lambda policy: policy["rules"][0]["flags"].__setitem__(0, 0))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Created policy differs", result.stderr)

    def test_edited_version_cannot_be_replaced_with_boolean(self):
        result = self.verify("edited", lambda policy: policy.update(version=True))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Edited policy differs", result.stderr)

    def test_array_order_matters(self):
        result = self.verify("edited", lambda policy: policy["rules"][0]["flags"].reverse())
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Edited policy differs", result.stderr)

    def test_profile_settings_are_still_checked(self):
        result = self.verify(change_profile=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Editing changed profile settings", result.stderr)


if __name__ == "__main__":
    unittest.main()
