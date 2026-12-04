"""Shared identifiers for attributed benchmark reports."""
import re

SCHEMA_VERSION = 2
PLATFORM_SYSTEMS = {"Linux": "linux", "Windows": "windows", "Darwin": "macos"}
SYSTEMS = tuple(PLATFORM_SYSTEMS.values())
CLIENTS = ("avalonia", "tauri")
STANDARD = "standard"
ISOLATED_DBUS = "isolated-dbus"
MEASUREMENT_MODES = (STANDARD, ISOLATED_DBUS)
SOURCE_SHA = re.compile(r"[0-9a-f]{40}")
PACKAGE_SHA256 = re.compile(r"[0-9a-f]{64}")


def executable_member(system, client):
    filename = {"avalonia": "DesktopBenchmark", "tauri": "tauri-desktop-benchmark"}[client]
    if system == "windows":
        return f"{filename}.exe"
    if system == "macos":
        return f"Device Benchmark.app/Contents/MacOS/{filename}"
    return filename
