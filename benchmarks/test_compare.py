"""Exercise the comparator CLI against complete and partial three-OS reports."""
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

from compare import CLIENTS, INTERACTIONS, SYSTEMS


class ComparisonTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)
        self.reports = {}
        for system in SYSTEMS:
            for client in CLIENTS:
                self.reports[system, client] = {
                    "packaged_bytes": 100 if client == "avalonia" else 10,
                    "requested_runs": 7,
                    "runs": [
                        {"startup_ms": 100 if client == "avalonia" else 200,
                         "interaction_ms": dict.fromkeys(INTERACTIONS, 20)}
                        for _ in range(7)
                    ],
                    "errors": [],
                }

    def summarize(self):
        for (system, client), report in self.reports.items():
            (self.directory / f"{system}-{client}.json").write_text(json.dumps(report), encoding="utf-8")
        return subprocess.check_output(
            [sys.executable, str(Path(__file__).with_name("compare.py")), str(self.directory)],
            text=True,
            encoding="utf-8",
        )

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
        summary = self.summarize()
        self.assertIn("windows tauri has 6 verified runs of 7 reported attempts", summary)
        self.assertIn("**Decision: Avalonia**", summary)

    def test_unavailable_metrics_are_reported_separately(self):
        for run in self.reports["linux", "tauri"]["runs"]:
            run.pop("startup_ms")
        summary = self.summarize()
        self.assertIn("### Unavailable metrics", summary)
        self.assertIn("linux tauri startup (ms)", summary)
        self.assertIn("**Decision: Tauri**", summary)


if __name__ == "__main__":
    unittest.main()
