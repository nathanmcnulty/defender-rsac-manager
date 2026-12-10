import json
from pathlib import Path
import tempfile
import unittest

from windows_candidate import APP, OWNED_ASSEMBLIES, SIGNING_FILES, require_signing_changes, signing_paths


class WindowsCandidateTests(unittest.TestCase):
    def test_explicit_pe_paths_and_project_provenance(self):
        with tempfile.TemporaryDirectory() as temp:
            stage = Path(temp)
            payload = stage / APP
            payload.mkdir()
            for name in SIGNING_FILES:
                (stage / name).write_bytes(b"MZ" + bytes(58) + b"\x40\0\0\0PE\0\0")
            libraries = {f"{name}/1.0.0": {"type": "project"} for name in OWNED_ASSEMBLIES}
            assets = {f"{name}/1.0.0": {"runtime": {f"{name}.dll": {}}}
                      for name in OWNED_ASSEMBLIES}
            libraries["External/1.0.0"] = {"type": "package"}
            assets["External/1.0.0"] = {"runtime": {"External.dll": {}}}
            deps = payload / f"{APP}.deps.json"

            def write_deps():
                deps.write_text(json.dumps({
                    "runtimeTarget": {"name": "win"},
                    "targets": {"win": assets},
                    "libraries": libraries,
                }), encoding="utf-8")

            write_deps()
            self.assertEqual(signing_paths(stage), [stage / name for name in SIGNING_FILES])
            libraries["External/1.0.0"]["type"] = "project"
            write_deps()
            with self.assertRaisesRegex(RuntimeError, "allowlist"):
                signing_paths(stage)
            libraries["External/1.0.0"]["type"] = "package"
            write_deps()
            (stage / SIGNING_FILES[0]).write_bytes(b"MZ-invalid")
            with self.assertRaisesRegex(RuntimeError, "PE header"):
                signing_paths(stage)

    def test_only_and_all_allowlisted_files_may_change(self):
        names = [path.as_posix() for path in SIGNING_FILES]
        before = dict.fromkeys([*names, f"{APP}/External.dll"], "unsigned")
        signed = before | dict.fromkeys(names, "signed")
        require_signing_changes(before, signed)

        for invalid in (
            signed | {names[0]: "unsigned"},
            signed | {f"{APP}/External.dll": "modified"},
            signed | {f"{APP}/extra.dll": "added"},
            {name: digest for name, digest in signed.items() if name != names[0]},
        ):
            with self.subTest(invalid=invalid), self.assertRaisesRegex(RuntimeError, "exactly"):
                require_signing_changes(before, invalid)


if __name__ == "__main__":
    unittest.main()
