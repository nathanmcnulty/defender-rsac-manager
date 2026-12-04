"""Exercise the comparator CLI against complete and partial three-OS reports."""
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

from compare import CLIENTS, INTERACTIONS, SYSTEMS
from report import PLATFORM_SYSTEMS, SCHEMA_VERSION


class ComparisonTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)
        self.reports = {}
        for platform_system, system in PLATFORM_SYSTEMS.items():
            for client in CLIENTS:
                self.reports[system, client] = {
                    "schema_version": SCHEMA_VERSION,
                    "client": client,
                    "os": system,
                    "measurement_mode": "standard",
                    "environment": {"system": platform_system},
                    "source_sha": "a" * 40,
                    "package_sha256": f"{len(self.reports) + 1:064x}",
                    "packaged_bytes": 100 if client == "avalonia" else 10,
                    "requested_runs": 7,
                    "runs": [
                        {"startup_ms": 100 if client == "avalonia" else 200,
                         "interaction_ms": dict.fromkeys(INTERACTIONS, 20)}
                        for _ in range(7)
                    ],
                    "errors": [],
                }

    def summarize(self, *options, status=0):
        for (system, client), report in self.reports.items():
            (self.directory / f"{system}-{client}.json").write_text(json.dumps(report), encoding="utf-8")
        result = subprocess.run(
            [sys.executable, str(Path(__file__).with_name("compare.py")), str(self.directory), *options],
            capture_output=True, text=True, encoding="utf-8",
        )
        self.assertEqual(result.returncode, status, result.stdout + result.stderr)
        return result.stdout

    def test_smaller_packages_qualify_with_slower_startup(self):
        summary = self.summarize()
        self.assertIn("**Decision: Tauri**", summary)
        self.assertIn("### Startup concerns", summary)
        self.assertIn("linux Tauri startup was 200.00 ms", summary)
        self.assertNotIn("### Decision gates not met", summary)

    def test_startup_advantage_can_qualify_when_sizes_tie(self):
        for system in SYSTEMS:
            tauri = self.reports[system, "tauri"]
            tauri["packaged_bytes"] = 100
            for run in tauri["runs"]:
                run["startup_ms"] = 90
        self.assertIn("**Decision: Tauri**", self.summarize())

    def test_missing_advantage_on_one_os_blocks_selection(self):
        self.reports["linux", "tauri"]["packaged_bytes"] = 100
        summary = self.summarize()
        self.assertIn("linux has no measured Tauri size or startup advantage", summary)
        self.assertIn("**Decision: Avalonia**", summary)

    def test_any_slower_interaction_blocks_selection_without_tolerance(self):
        for run in self.reports["macos", "tauri"]["runs"]:
            run["interaction_ms"]["next"] = 20.01
        summary = self.summarize()
        self.assertIn("macos Tauri was slower for next", summary)
        self.assertIn("**Decision: Avalonia**", summary)

    def test_incomplete_runs_block_selection(self):
        self.reports["windows", "tauri"]["runs"].pop()
        summary = self.summarize(status=1)
        self.assertIn("windows tauri has 6 verified runs of 7 reported attempts", summary)
        self.assertIn("**Decision: Avalonia**", summary)

    def test_unavailable_metrics_are_reported_separately(self):
        for run in self.reports["linux", "tauri"]["runs"]:
            run.pop("startup_ms")
        summary = self.summarize()
        self.assertIn("### Unavailable metrics", summary)
        self.assertIn("linux tauri startup (ms)", summary)
        self.assertIn("**Decision: Tauri**", summary)

    def test_empty_directory_fails(self):
        self.reports.clear()
        summary = self.summarize("--report-only", status=1)
        self.assertEqual(summary.count("**Missing**"), 6)
        self.assertNotIn("**Decision:", summary)

    def test_missing_partial_and_malformed_preserve_other_measurements(self):
        del self.reports["linux", "avalonia"]
        del self.reports["windows", "avalonia"]
        del self.reports["macos", "avalonia"]
        (self.directory / "windows-avalonia.bytes").write_text("123\n", encoding="utf-8-sig")
        (self.directory / "macos-avalonia.json").write_text("{", encoding="utf-8")
        (self.directory / "macos-avalonia.bytes").write_text("456\n", encoding="utf-8")
        self.reports["linux", "tauri"]["runs"].pop()
        summary = self.summarize("--report-only", status=1)
        for expected in (
            "linux avalonia — **Missing**",
            "linux tauri — **Partial**",
            "Verified completions: 6 of 7",
            "windows avalonia — **Partial** (package size only)",
            "macos avalonia — **Malformed**",
            "| windows | packaged ZIP (B) | 123.00 | 10.00 |",
            "| macos | packaged ZIP (B) | 456.00 | 10.00 |",
            "| linux | startup (ms) | Unavailable | 200.00 |",
        ):
            self.assertIn(expected, summary)

    def test_swapped_os_reports_do_not_count(self):
        linux, windows = ("linux", "tauri"), ("windows", "tauri")
        self.reports[linux], self.reports[windows] = self.reports[windows], self.reports[linux]
        summary = self.summarize(status=1)
        self.assertEqual(summary.count("OS, client, or session attribution mismatch"), 2)
        self.assertIn("| linux | startup (ms) | 100.00 | Unavailable |", summary)
        self.assertIn("linux tauri has 0 verified runs", summary)
        self.assertIn("**Decision: Avalonia**", summary)

    def test_duplicate_client_does_not_count(self):
        self.reports["linux", "tauri"] = self.reports["linux", "avalonia"].copy()
        summary = self.summarize("--report-only", status=1)
        self.assertIn("linux avalonia — **Complete**", summary)
        self.assertIn("linux tauri — **Malformed**", summary)
        self.assertIn("| linux | startup (ms) | 100.00 | Unavailable |", summary)

    def test_relabelled_duplicate_digest_does_not_count(self):
        self.reports["linux", "tauri"]["package_sha256"] = self.reports["linux", "avalonia"]["package_sha256"]
        summary = self.summarize("--report-only", status=1)
        self.assertEqual(summary.count("package digest reused across OS/client slots"), 2)

    def test_wrong_source_and_nonfinite_measurement_do_not_count(self):
        self.reports["linux", "avalonia"]["source_sha"] = "b" * 40
        self.reports["linux", "tauri"]["runs"][0]["startup_ms"] = float("nan")
        summary = self.summarize("--source-sha", "a" * 40, status=1)
        self.assertIn("source SHA mismatch", summary)
        self.assertIn("invalid run measurement", summary)
        self.assertEqual(summary.count("0 verified runs"), 2)

    def test_wrong_source_is_hidden_regardless_of_size_sidecar(self):
        report = self.reports["linux", "avalonia"]
        report["source_sha"] = "b" * 40
        report["packaged_bytes"] = 98765
        for run in report["runs"]:
            run["startup_ms"] = 54321
        sidecar = self.directory / "linux-avalonia.bytes"
        for contents in (None, "invalid size"):
            with self.subTest(sidecar=contents):
                if contents is not None:
                    sidecar.write_text(contents, encoding="utf-8")
                summary = self.summarize("--report-only", "--source-sha", "a" * 40, status=1)
                self.assertIn("linux avalonia — **Malformed** (source SHA mismatch)", summary)
                self.assertIn("| linux | packaged ZIP (B) | Unavailable | 10.00 |", summary)
                self.assertIn("| linux | startup (ms) | Unavailable | 200.00 |", summary)
                self.assertIn("| windows | startup (ms) | 100.00 | 200.00 |", summary)
                self.assertNotIn("54,321", summary)
                self.assertNotIn("98,765", summary)

    def test_valid_source_remains_descriptive_with_malformed_size(self):
        (self.directory / "linux-avalonia.bytes").write_text("invalid size", encoding="utf-8")
        summary = self.summarize("--report-only", "--source-sha", "a" * 40, status=1)
        self.assertIn("linux avalonia — **Malformed** (invalid package size file)", summary)
        self.assertIn("| linux | startup (ms) | 100.00 | 200.00 |", summary)

    def test_legacy_reports_are_descriptive(self):
        report = self.reports["linux", "tauri"]
        for key in ("schema_version", "client", "os", "measurement_mode", "source_sha", "package_sha256"):
            del report[key]
        summary = self.summarize("--report-only", status=1)
        self.assertIn("**Legacy** (descriptive measurements only). Verified completions: 0 of 7", summary)
        self.assertIn("| linux | startup (ms) | 100.00 | 200.00 |", summary)
        self.assertNotIn("**Decision:", summary)

    def test_isolated_linux_reuses_its_client_package(self):
        for client in CLIENTS:
            report = dict(self.reports["linux", client], measurement_mode="isolated-dbus",
                          environment={"system": "Linux", "session_dbus": True})
            (self.directory / f"linux-dbus-{client}.json").write_text(json.dumps(report), encoding="utf-8")
        summary = self.summarize("--report-only", "--expect-linux-dbus", "--source-sha", "a" * 40)
        self.assertEqual(summary.count("Verified completions: 7 of 7"), 8)
        self.assertNotIn("**Decision:", summary)

    def test_standard_linux_report_with_session_bus_cannot_fill_isolated_slot(self):
        for client in CLIENTS:
            report = self.reports["linux", client]
            report["environment"]["session_dbus"] = True
            (self.directory / f"linux-dbus-{client}.json").write_text(json.dumps(report), encoding="utf-8")
        summary = self.summarize("--report-only", "--expect-linux-dbus", "--source-sha", "a" * 40, status=1)
        self.assertIn("linux tauri — **Complete**", summary)
        self.assertIn("linux-dbus tauri — **Malformed**", summary)
        self.assertIn("linux-dbus avalonia — **Malformed**", summary)
        self.assertIn("| linux-dbus | startup (ms) | Unavailable | Unavailable |", summary)


if __name__ == "__main__":
    unittest.main()
