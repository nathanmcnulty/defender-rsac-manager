"""Run the native project picker pilot on a disposable Windows runner."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory

from desktop import tree_fingerprint
from verify_upgrade import verify_artifact

PIN = {
    "source_sha": "b71eb2d644dd411e0a529da3407384c820147f29",
    "sha256": {"win-x64": "826753f8d5a72b71f38aa240b23477dc5180c1712f7ef0ecedc0ece66dab3cda"},
}


def check_sample(data):
    document = json.loads(data)
    project = document["project"]
    if document["version"] != 2 or project["name"] != "Offline sample":
        raise ValueError("unexpected project format or name")
    device, = project["inventory"]
    expected = {
        "name": "Practice drive",
        "vendorId": "4321",
        "productId": "DCBA",
        "serialNumber": "DEMO-DRIVE",
    }
    if any(device[key] != value for key, value in expected.items()):
        raise ValueError("unexpected practice device")
    if sorted(group["name"] for group in project["groups"]) != [
        "Windows practice group", "macOS practice group"
    ]:
        raise ValueError("unexpected practice groups")
    if sorted(policy["name"] for policy in project["policies"]) != [
        "Sample Windows policy", "Sample macOS policy"
    ]:
        raise ValueError("unexpected practice policies")


def verify_install(candidate, root):
    snapshot, _, entry, inventory = verify_artifact(
        candidate, PIN, "win-x64", root / "snapshot", full_payload=True
    )
    install = root / "installed"
    shutil.unpack_archive(snapshot, install)
    if entry.as_posix() not in inventory or tree_fingerprint(install) != inventory:
        raise ValueError("installed payload inventory mismatch")
    return install / entry


def main(candidate):
    stage = "installed payload inventory"
    try:
        with TemporaryDirectory(prefix="rsac-picker-", dir=os.environ["RUNNER_TEMP"]) as directory:
            root = Path(directory)
            exe = verify_install(candidate, root)
            print(f"{stage}: passed", flush=True)
            stage = "native project picker pilot"
            project = root / "picker-pilot.dcproject"
            before = root / "saved.dcproject"
            with subprocess.Popen(
                [exe], cwd=exe.parent, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL
            ) as app:
                try:
                    subprocess.run(
                        ["powershell.exe", "-NoProfile", "-NonInteractive", "-MTA",
                         "-File", Path(__file__).with_name("native_picker.ps1").resolve(),
                         "-AppId", str(app.pid), "-ProjectPath", project, "-SavedCopy", before],
                        check=True, timeout=85, stderr=subprocess.DEVNULL,
                    )
                    stage = "synthetic project JSON and byte preservation"
                    saved = before.read_bytes()
                    check_sample(saved)
                    if project.read_bytes() != saved:
                        raise ValueError("project bytes changed on reopen")
                    print(f"{stage}: passed", flush=True)
                finally:
                    if app.poll() is None:
                        app.kill()
                    app.wait(timeout=10)
            stage = "pilot cleanup"
    except Exception:
        print(f"{stage}: failed", flush=True)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(Path(sys.argv[1])))
