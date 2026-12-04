"""Create the same ZIP distribution format for each benchmark client."""
import argparse
import plistlib
import shutil
import sys
import tempfile
from pathlib import Path, PurePosixPath
from zipfile import ZIP_DEFLATED, ZipFile

from fixture import write_fixture
from report import CLIENTS, SYSTEMS, executable_member


def package(client, system, source, output):
    member = PurePosixPath(executable_member(system, client))
    filename = member.name
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        payload = root / member.parent
        if system == "macos":
            payload.mkdir(parents=True)
            with (payload.parent / "Info.plist").open("wb") as plist:
                plistlib.dump({
                    "CFBundleExecutable": filename,
                    "CFBundleIdentifier": f"com.rsac.benchmark.{client}",
                    "CFBundleName": "Device Benchmark",
                    "CFBundlePackageType": "APPL",
                    "CFBundleShortVersionString": "0.1.0",
                    "CFBundleVersion": "1",
                    "NSHighResolutionCapable": True,
                }, plist)
        if client == "avalonia":
            shutil.copytree(source, payload, dirs_exist_ok=True)
        else:
            shutil.copy2(source, payload / filename)
        executable = payload / filename
        executable.chmod(executable.stat().st_mode | 0o111)
        write_fixture(payload / "devices.tsv")
        output.parent.mkdir(parents=True, exist_ok=True)
        with ZipFile(output, "w", compression=ZIP_DEFLATED, compresslevel=9) as archive:
            for path in sorted(root.rglob("*")):
                if path.is_file():
                    archive.write(path, path.relative_to(root))
    return member.as_posix()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("client", choices=CLIENTS)
    parser.add_argument("system", choices=SYSTEMS)
    parser.add_argument("source", type=Path, help="Avalonia publish directory or Tauri release executable")
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    entry = package(args.client, args.system, args.source, args.output)
    # Bash command substitution removes LF but retains CR from Windows text output.
    sys.stdout.buffer.write(entry.encode("utf-8") + b"\n")
