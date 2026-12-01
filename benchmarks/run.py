"""Launch a packaged client repeatedly and verify its version 1 JSONL events."""
import argparse
import json
import math
import os
import stat
import statistics
import subprocess
import tempfile
import time
from pathlib import Path
from zipfile import ZipFile

import psutil

from fixture import PAGE_SIZE, expectations


def memory(root, seen):
    """Sample summed RSS and retain handles for cleanup if a child is reparented."""
    try:
        processes = [root, *root.children(recursive=True)]
    except psutil.NoSuchProcess:
        return None
    except psutil.AccessDenied:
        return None
    total = 0
    for process in processes:
        seen.add(process)
        try:
            total += process.memory_info().rss
        except psutil.NoSuchProcess:
            if process == root:
                return None
        except psutil.AccessDenied:
            return None
    return total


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
    env = dict(os.environ, DESKTOP_BENCH_EVENTS=str(events_path),
               WEBVIEW2_USER_DATA_FOLDER=str(scratch / "webview2"))
    with log_path.open("wb") as log:
        started_ms = time.time_ns() / 1_000_000
        process = subprocess.Popen([str(executable)], cwd=executable.parent,
                                   stdout=log, stderr=subprocess.STDOUT, env=env)
        seen = set()
        try:
            root = psutil.Process(process.pid)
            seen.add(root)
            return observe(root, process, events_path, started_ms, seen, timeout)
        except Exception as error:
            raise RuntimeError(f"{error}\n{log_path.read_text(errors='replace')[-4000:]}") from error
        finally:
            stop(seen, process)


def observe(root, process, path, started_ms, seen, timeout):
    deadline = time.monotonic() + timeout
    events = []
    idle_samples = []
    workload_samples = []
    ready_ms = None
    while time.monotonic() < deadline:
        rss = memory(root, seen)
        if path.exists():
            # A writer may be appending the final line while we read.
            lines = path.read_bytes().split(b"\n")[:-1]
            events = [json.loads(line) for line in lines]
        if events:
            if events[0]["name"] != "ready":
                raise ValueError("Expected a ready event first")
            ready_ms = events[0]["unix_ms"]
        age_ms = time.time_ns() / 1_000_000 - ready_ms if ready_ms is not None else -1
        if rss is not None:
            if 400 <= age_ms < 1000:
                idle_samples.append(rss)
            if age_ms >= 1500:
                workload_samples.append(rss)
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

    return {
        "startup_ms": startup_ms,
        "idle_tree_rss_bytes": statistics.median(idle_samples) if idle_samples else None,
        "sampled_workload_peak_tree_rss_bytes": max(workload_samples) if workload_samples else None,
        "interaction_ms": timings,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("executable", help="Relative path printed by package.py")
    parser.add_argument("output", type=Path)
    parser.add_argument("--runs", type=int, default=7)
    parser.add_argument("--timeout", type=float, default=60)
    args = parser.parse_args()
    if args.runs < 1 or args.timeout <= 0:
        parser.error("runs and timeout must be positive")
    result = {"schema_version": 1, "packaged_bytes": args.package.stat().st_size,
              "requested_runs": args.runs, "runs": [], "errors": []}
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        extracted = root / "package"
        with ZipFile(args.package) as archive:
            archive.extractall(extracted)
        executable = extracted / args.executable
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
                args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    return int(bool(result["errors"]))


if __name__ == "__main__":
    raise SystemExit(main())
