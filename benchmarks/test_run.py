"""Exercise runner validation and report writing without launching a desktop."""
from contextlib import redirect_stderr, redirect_stdout
from hashlib import sha256
from io import StringIO
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile
from types import ModuleType
import unittest
from unittest.mock import patch
from zipfile import ZipFile, ZipInfo

# These tests replace launch and never call process sampling.
with patch.dict(sys.modules, {"psutil": ModuleType("psutil")}):
    import run


class RunnerTests(unittest.TestCase):
    def command(self, package, entry, report, client="tauri", mode="standard"):
        return ["run.py", str(package), entry, str(report), "--client", client,
                "--measurement-mode", mode, "--source-sha", "a" * 40, "--runs", "1"]

    def test_invalid_timeout_fails_before_package_open(self):
        for timeout in ("nan", "inf", "-inf", "0", "-1"):
            with self.subTest(timeout=timeout), patch.object(Path, "open") as open_package:
                args = self.command("missing.zip", "DesktopBenchmark", "report.json", client="avalonia")
                args.append(f"--timeout={timeout}")
                stderr = StringIO()
                with patch.object(sys, "argv", args), redirect_stderr(stderr), self.assertRaises(SystemExit) as error:
                    run.main()
                self.assertEqual(error.exception.code, 2)
                self.assertIn("timeout must be finite and positive", stderr.getvalue())
                open_package.assert_not_called()

    def test_report_attributes_package_and_preserves_successful_attempt(self):
        with tempfile.TemporaryDirectory() as directory:
            package = Path(directory) / "client.zip"
            report_path = Path(directory) / "report.json"
            with ZipFile(package, "w") as archive:
                archive.writestr("tauri-desktop-benchmark", "fixture")
            args = self.command(package, "tauri-desktop-benchmark", report_path)
            args[-1] = "2"
            sample = {"startup_ms": 12}
            with (patch.object(sys, "argv", args), patch.object(run.platform, "system", return_value="Linux"),
                  patch.object(run, "launch", side_effect=[sample, RuntimeError("fixture failure")]),
                  patch.dict(os.environ, {"DBUS_SESSION_BUS_ADDRESS": "synthetic"}),
                  redirect_stdout(StringIO())):
                self.assertEqual(run.main(), 1)
            report = json.loads(report_path.read_text(encoding="utf-8"))
            self.assertEqual(report["schema_version"], 2)
            self.assertEqual(report["client"], "tauri")
            self.assertEqual(report["os"], "linux")
            self.assertEqual(report["measurement_mode"], "standard")
            self.assertTrue(report["environment"]["session_dbus"])
            self.assertEqual(report["source_sha"], "a" * 40)
            self.assertEqual(report["package_sha256"], sha256(package.read_bytes()).hexdigest())
            self.assertEqual(report["packaged_bytes"], package.stat().st_size)
            self.assertEqual(report["runs"], [sample])
            self.assertEqual(report["errors"], [{"run": 2, "error": "fixture failure"}])

    @unittest.skipUnless(shutil.which("bash"), "Bash is required for workflow entry extraction")
    def test_packager_file_and_bash_preserve_canonical_entries(self):
        packager = Path(__file__).resolve().with_name("package.py")
        entries = (
            ("Linux", "linux", "", ""),
            ("Windows", "windows", "", ".exe"),
            ("Darwin", "macos", "Device Benchmark.app/Contents/MacOS/", ""),
        )
        for platform_system, system, prefix, suffix in entries:
            for client, filename in (("avalonia", "DesktopBenchmark"), ("tauri", "tauri-desktop-benchmark")):
                with self.subTest(system=system, client=client), tempfile.TemporaryDirectory() as directory:
                    root = Path(directory)
                    source = root / "publish"
                    source.mkdir()
                    binary = source / f"{filename}{suffix}"
                    binary.write_text("synthetic executable", encoding="utf-8")
                    package = root / "client.zip"
                    entry_file = root / "client.entry"
                    with entry_file.open("wb") as handoff:
                        subprocess.run(
                            [sys.executable, "-c",
                             # Emulate Windows stdout newline translation on every test host.
                             "import runpy, sys; sys.stdout.reconfigure(newline='\\r\\n'); "
                             "runpy.run_path(sys.argv.pop(1), run_name='__main__')",
                             str(packager), client, system,
                             str(source if client == "avalonia" else binary), str(package)],
                            cwd=packager.parent, stdout=handoff, check=True,
                        )
                    extracted = subprocess.check_output(
                        ["bash", "-c", 'printf "%s" "$(cat client.entry)"'], cwd=root,
                    )
                    entry = extracted.decode("utf-8")
                    self.assertEqual(entry, f"{prefix}{filename}{suffix}")
                    self.assertEqual(entry_file.read_bytes(), extracted + b"\n")
                    mode = "isolated-dbus" if system == "linux" else "standard"
                    output = root / "report.json"
                    args = self.command(package, entry, output, client, mode)

                    def check_launch(executable, scratch, timeout):
                        self.assertEqual(executable.read_text(encoding="utf-8"), "synthetic executable")
                        self.assertEqual(executable.relative_to(scratch.parent / "package").as_posix(), entry)
                        self.assertEqual(timeout, 60)
                        return {}

                    with (patch.object(sys, "argv", args), patch.object(run.platform, "system", return_value=platform_system),
                          patch.object(run, "launch", side_effect=check_launch) as launch):
                        self.assertEqual(run.main(), 0)
                        launch.assert_called_once()
                    self.assertEqual(json.loads(output.read_text(encoding="utf-8"))["measurement_mode"], mode)

    def test_invalid_requested_entry_fails_before_opening_package(self):
        for entry in ("DesktopBenchmark", "/tauri-desktop-benchmark", "../tauri-desktop-benchmark",
                      "./tauri-desktop-benchmark", "tauri-desktop-benchmark.exe",
                      "tauri-desktop-benchmark\r", r"C:\tauri-desktop-benchmark"):
            with (self.subTest(entry=entry), patch.object(Path, "open") as open_package,
                  patch.object(run.platform, "system", return_value="Linux"),
                  patch.object(Path, "chmod") as chmod, patch.object(run, "launch") as launch,
                  patch.object(sys, "argv", self.command("missing.zip", entry, "report.json")),
                  redirect_stderr(StringIO())):
                with self.assertRaises(SystemExit) as error:
                    run.main()
                self.assertEqual(error.exception.code, 2)
                open_package.assert_not_called()
                chmod.assert_not_called()
                launch.assert_not_called()

    def test_archive_requires_exact_regular_member(self):
        entry = "tauri-desktop-benchmark"
        symlink = ZipInfo(entry)
        symlink.create_system = 3
        symlink.external_attr = (stat.S_IFLNK | 0o777) << 16
        for archived in ("DesktopBenchmark", f"../{entry}", f"/{entry}", f"{entry}/", symlink):
            with self.subTest(archived=archived), tempfile.TemporaryDirectory() as directory:
                package = Path(directory) / "client.zip"
                output = Path(directory) / "report.json"
                with ZipFile(package, "w") as archive:
                    archive.writestr(archived, "synthetic")
                with (patch.object(sys, "argv", self.command(package, entry, output)),
                      patch.object(run.platform, "system", return_value="Linux"),
                      patch.object(Path, "chmod") as chmod, patch.object(run, "launch") as launch,
                      redirect_stderr(StringIO()), self.assertRaises(SystemExit) as error):
                    run.main()
                self.assertEqual(error.exception.code, 2)
                chmod.assert_not_called()
                launch.assert_not_called()
                self.assertFalse(output.exists())
