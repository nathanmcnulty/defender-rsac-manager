"""Launch a packaged client repeatedly and verify its version 1 JSONL events."""
import argparse
import hashlib
import json
import math
import os
import platform
import stat
import statistics
import subprocess
import tempfile
import time
from pathlib import Path
from zipfile import ZipFile

import psutil

from fixture import PAGE_SIZE, expectations
from report import (CLIENTS, ISOLATED_DBUS, MEASUREMENT_MODES, PLATFORM_SYSTEMS,
                    SCHEMA_VERSION, SOURCE_SHA, executable_member)


def memory(root, seen, names):
    """Sample summed RSS and retain handles for cleanup if a child is reparented."""
    try:
        processes = [root, *root.children(recursive=True)]
    except psutil.NoSuchProcess:
        return None
    except psutil.AccessDenied:
        return None
    sample = []
    for process in processes:
        seen.add(process)
        try:
            rss = process.memory_info().rss
            if process not in names:
                names[process] = process.name()
            sample.append({"pid": process.pid, "name": names[process], "rss_bytes": rss})
        except psutil.NoSuchProcess:
            if process == root:
                return None
        except psutil.AccessDenied:
            return None
    return sample


def total_rss(rows):
    return sum(row["rss_bytes"] for row in rows)


def webkit_services():
    """Observe newly started macOS WebKit XPC services separately from the tree."""
    if platform.system() != "Darwin":
        return {}
    return {
        (proc.pid, proc.info["create_time"]): proc.info
        for proc in psutil.process_iter(("pid", "create_time", "name", "ppid", "memory_info"))
        if (proc.info["name"] or "").startswith("com.apple.WebKit.")
    }


def stop(seen, process):
    for child in seen:
        try:
            child.terminate()
        except psutil.NoSuchProcess:
            pass
    _, alive = psutil.wait_procs(seen, timeout=2)
    for child in alive:
        try:
            child.kill()
        except psutil.NoSuchProcess:
            pass
    process.wait(timeout=5)


def launch(executable, scratch, timeout):
    events_path = scratch / "events.jsonl"
    log_path = scratch / "app.log"
    stages_path = scratch / "stages.tsv"
    env = dict(os.environ, DESKTOP_BENCH_EVENTS=str(events_path),
               DESKTOP_BENCH_STAGES=str(stages_path),
               WEBVIEW2_USER_DATA_FOLDER=str(scratch / "webview2"))
    services_before = webkit_services()
    with log_path.open("wb") as log:
        started_ms = time.time_ns() / 1_000_000
        process = subprocess.Popen([str(executable)], cwd=executable.parent,
                                   stdout=log, stderr=subprocess.STDOUT, env=env)
        seen = set()
        try:
            root = psutil.Process(process.pid)
            seen.add(root)
            result = observe(root, process, events_path, started_ms, seen, timeout, services_before)
            if stages_path.is_file():
                stages = (line.split("\t") for line in stages_path.read_text().splitlines())
                result["startup_stages_ms"] = {name: int(timestamp) - started_ms for name, timestamp in stages}
            return result
        except Exception as error:
            raise RuntimeError(f"{error}\n{log_path.read_text(errors='replace')[-4000:]}") from error
        finally:
            stop(seen, process)


def observe(root, process, path, started_ms, seen, timeout, services_before):
    deadline = time.monotonic() + timeout
    events = []
    idle_samples = []
    workload_samples = []
    ready_ms = None
    process_names = {}
    services_after = None
    while time.monotonic() < deadline:
        sample = memory(root, seen, process_names)
        if path.exists():
            # A writer may be appending the final line while we read.
            lines = path.read_bytes().split(b"\n")[:-1]
            events = [json.loads(line) for line in lines]
        if events:
            if events[0]["name"] != "ready":
                raise ValueError("Expected a ready event first")
            ready_ms = events[0]["unix_ms"]
        age_ms = time.time_ns() / 1_000_000 - ready_ms if ready_ms is not None else -1
        if sample is not None:
            if 400 <= age_ms < 1000:
                idle_samples.append(sample)
                if services_after is None:
                    services_after = webkit_services()
            if age_ms >= 1500:
                workload_samples.append(sample)
        if events and events[-1]["name"] == "done":
            break
        if process.poll() is not None:
            raise RuntimeError(f"Client exited early with code {process.returncode}")
        time.sleep(0.02)
    else:
        names = [event.get("name") for event in events]
        raise TimeoutError(f"Events observed before timeout: {names}")

    startup_ms = ready_ms - started_ms
    if not math.isfinite(startup_ms) or startup_ms < 0:
        raise ValueError(f"Invalid startup duration: {startup_ms}")
    timings = {}
    expected = list(expectations())
    if len(events[1:-1]) != len(expected):
        raise ValueError("Unexpected number of interaction events")
    for event, (name, count, page, rows) in zip(events[1:-1], expected, strict=True):
        pages = max(1, math.ceil(count / PAGE_SIZE))
        expected_status = f"{count} devices · Page {page} of {pages}"
        if (event["name"] != name or event["status"] != expected_status
                or event["rows"] != [list(row) for row in rows]):
            raise ValueError(f"Incorrect table state after {name}: {event}")
        elapsed = event["elapsed_ms"]
        if not math.isfinite(elapsed) or elapsed < 0:
            raise ValueError(f"Invalid interaction duration for {name}: {elapsed}")
        timings[name] = elapsed

    idle_rss = statistics.median(map(total_rss, idle_samples)) if idle_samples else None
    idle_tree = min(idle_samples, key=lambda rows: abs(total_rss(rows) - idle_rss)) if idle_samples else []
    peak_tree = max(workload_samples, key=total_rss) if workload_samples else []
    observed_pids = {proc.pid for proc in seen}
    candidates = [
        {"pid": info["pid"], "parent_pid": info["ppid"], "name": info["name"],
         "rss_bytes": info["memory_info"].rss if info["memory_info"] else None}
        for identity, info in (services_after or {}).items()
        if identity not in services_before and info["pid"] not in observed_pids
    ]
    return {
        "startup_ms": startup_ms,
        "idle_tree_rss_bytes": idle_rss,
        "sampled_workload_peak_tree_rss_bytes": total_rss(peak_tree) if peak_tree else None,
        "idle_tree_sample": idle_tree,
        "peak_workload_tree_sample": peak_tree,
        "idle_samples": len(idle_samples),
        "workload_samples": len(workload_samples),
        "new_unattributed_webkit_services": candidates,
        "interaction_ms": timings,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("executable", help="Relative path printed by package.py")
    parser.add_argument("output", type=Path)
    parser.add_argument("--client", required=True, choices=CLIENTS)
    parser.add_argument("--measurement-mode", required=True, choices=MEASUREMENT_MODES)
    parser.add_argument("--source-sha", required=True, help="Full Git commit SHA of the packaged source")
    parser.add_argument("--runs", type=int, default=7)
    parser.add_argument("--timeout", type=float, default=60)
    args = parser.parse_args()
    if args.runs < 1 or not math.isfinite(args.timeout) or args.timeout <= 0:
        parser.error("runs must be positive and timeout must be finite and positive")
    if not SOURCE_SHA.fullmatch(args.source_sha):
        parser.error("source SHA must be a full lowercase Git commit SHA")
    system = platform.system()
    if system not in PLATFORM_SYSTEMS:
        parser.error(f"unsupported operating system: {system}")
    os_name = PLATFORM_SYSTEMS[system]
    if args.measurement_mode == ISOLATED_DBUS and os_name != "linux":
        parser.error("isolated D-Bus measurement mode requires Linux")
    member = executable_member(os_name, args.client)
    if args.executable != member:
        parser.error(f"expected executable archive member: {member}")
    result = {"schema_version": SCHEMA_VERSION, "client": args.client,
              "os": os_name, "source_sha": args.source_sha,
              "measurement_mode": args.measurement_mode,
              "environment": {"system": system, "release": platform.release(),
                              "machine": platform.machine(),
                              "session_dbus": bool(os.environ.get("DBUS_SESSION_BUS_ADDRESS"))},
              "requested_runs": args.runs, "runs": [], "errors": []}
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        extracted = root / "package"
        with args.package.open("rb") as package, tempfile.TemporaryFile() as snapshot:
            digest = hashlib.sha256()
            for chunk in iter(lambda: package.read(1024 * 1024), b""):
                digest.update(chunk)
                snapshot.write(chunk)
            result["packaged_bytes"] = snapshot.tell()
            result["package_sha256"] = digest.hexdigest()
            with ZipFile(snapshot) as archive:
                entries = archive.infolist()
                matches = [entry for entry in entries if entry.orig_filename == member]
                if (len(matches) != 1
                        or stat.S_IFMT(matches[0].external_attr >> 16) not in (0, stat.S_IFREG)):
                    parser.error(f"expected one regular executable archive member: {member}")
                executable_entry = matches[0]
                # Extract the exact entry last so ZIP path normalization cannot overwrite it.
                archive.extractall(extracted, [entry for entry in entries if entry is not executable_entry])
                archive.extract(executable_entry, extracted)
        result["payload_bytes"] = sum(path.stat().st_size for path in extracted.rglob("*") if path.is_file())
        executable = extracted / member
        args.output.parent.mkdir(parents=True, exist_ok=True)
        executable.chmod(executable.stat().st_mode | stat.S_IXUSR)
        for index in range(args.runs):
            scratch = root / f"run-{index}"
            scratch.mkdir()
            try:
                result["runs"].append(launch(executable, scratch, args.timeout))
            except Exception as error:
                result["errors"].append({"run": index + 1, "error": str(error)})
                print(f"Run {index + 1}: {error}", flush=True)
            finally:
                pending = args.output.with_suffix(args.output.suffix + ".tmp")
                pending.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
                pending.replace(args.output)
    return int(bool(result["errors"]))


if __name__ == "__main__":
    raise SystemExit(main())
