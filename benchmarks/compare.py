"""Summarize paired run reports and apply the framework decision rule."""
import argparse
import json
from pathlib import Path
from statistics import median

from fixture import expectations

SYSTEMS = ("linux", "windows", "macos")
CLIENTS = ("avalonia", "tauri")
INTERACTIONS = tuple(name for name, *_ in expectations())
METRICS = {
    "packaged ZIP (B)": "packaged_bytes",
    "startup (ms)": "startup_ms",
    "idle process-tree RSS (B)": "idle_tree_rss_bytes",
    "sampled peak workload process-tree RSS (B)": "sampled_workload_peak_tree_rss_bytes",
    **{f"{name} (ms)": name for name in INTERACTIONS},
}


def metric(report, key):
    if key == "packaged_bytes":
        return report.get(key)
    runs = report.get("runs", [])
    values = [run["interaction_ms"][key] if key in INTERACTIONS else run.get(key) for run in runs]
    return median(values) if values and all(value is not None for value in values) else None


def complete(report):
    return (report.get("requested_runs", 0) >= 7
            and len(report.get("runs", [])) == report["requested_runs"]
            and not report.get("errors")
            and all(metric(report, key) is not None for key in ("packaged_bytes", "startup_ms", *INTERACTIONS)))


def report_for(directory, system, client):
    name = f"{system}-{client}"
    report_path = directory / f"{name}.json"
    size_path = directory / f"{name}.bytes"
    if report_path.is_file():
        return json.loads(report_path.read_text(encoding="utf-8"))
    if size_path.is_file():
        return {"packaged_bytes": int(size_path.read_text(encoding="utf-8-sig").strip())}
    return {}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    args = parser.parse_args()
    unavailable = []
    failures = []
    reasons = []
    print("| OS | Metric | Avalonia | Tauri |")
    print("| --- | --- | ---: | ---: |")
    for system in SYSTEMS:
        a, t = (report_for(args.directory, system, client) for client in CLIENTS)
        for client, report in zip(CLIENTS, (a, t), strict=True):
            if not complete(report):
                failures.append(f"- {system} {client} has {len(report.get('runs', []))} verified runs "
                                f"of {report.get('requested_runs', 0)} reported attempts.")
        for title, key in METRICS.items():
            values = [metric(report, key) for report in (a, t)]
            for client, value in zip(CLIENTS, values, strict=True):
                if value is None:
                    unavailable.append(f"- {system} {client} {title}")
            formatted = [f"{value:,.2f}" if value is not None else "Unavailable" for value in values]
            print(f"| {system} | {title} | {' | '.join(formatted)} |")
            if None not in values:
                if key in ("packaged_bytes", "startup_ms") and values[1] >= values[0]:
                    reasons.append(f"- {system} Tauri had no {title} advantage.")
                if key in INTERACTIONS and values[1] > values[0]:
                    reasons.append(f"- {system} Tauri was slower for {title}.")

    if unavailable:
        print("\n### Unavailable metrics\n\n" + "\n".join(unavailable))
    if failures or reasons:
        print("\n### Decision gates not met\n\n" + "\n".join(failures + reasons))
    print(f"\n**Decision: {'Avalonia' if failures or reasons else 'Tauri'}**")


if __name__ == "__main__":
    main()
