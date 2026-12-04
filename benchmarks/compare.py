"""Summarize paired run reports and apply the framework decision rule."""
import argparse
import json
from pathlib import Path
from statistics import median

from fixture import expectations
from report import (CLIENTS, ISOLATED_DBUS, PACKAGE_SHA256, PLATFORM_SYSTEMS,
                    SCHEMA_VERSION, SOURCE_SHA, STANDARD, SYSTEMS)

INTERACTIONS = tuple(name for name, *_ in expectations())
METRICS = {
    "packaged ZIP (B)": "packaged_bytes",
    "extracted payload (B)": "payload_bytes",
    "startup (ms)": "startup_ms",
    "idle process-tree RSS (B)": "idle_tree_rss_bytes",
    "sampled peak workload process-tree RSS (B)": "sampled_workload_peak_tree_rss_bytes",
    **{f"{name} (ms)": name for name in INTERACTIONS},
}


def metric(report, key):
    if key in ("packaged_bytes", "payload_bytes"):
        return report.get(key)
    runs = report.get("runs", [])
    values = [run.get("interaction_ms", {}).get(key) if key in INTERACTIONS else run.get(key) for run in runs]
    return median(values) if values and all(value is not None for value in values) else None


def complete(report):
    return (report.get("requested_runs", 0) >= 7
            and len(report.get("runs", [])) == report["requested_runs"]
            and not report.get("errors")
            and all(metric(report, key) is not None for key in INTERACTIONS))


def strictly_lower(values):
    avalonia, tauri = values
    return avalonia is not None and tauri is not None and tauri < avalonia


def valid_number(value):
    return type(value) in (int, float) and 0 <= value <= 2**63 - 1


def validate_report(report, system, client):
    if not isinstance(report, dict) or type(report.get("schema_version", 1)) is not int:
        raise ValueError("invalid report schema")
    version = report.get("schema_version", 1)
    if version == SCHEMA_VERSION:
        os_name = system.removesuffix("-dbus")
        mode = ISOLATED_DBUS if system == "linux-dbus" else STANDARD
        environment = report.get("environment")
        if (report.get("os") != os_name or report.get("client") != client
                or not isinstance(environment, dict)
                or PLATFORM_SYSTEMS.get(str(environment.get("system"))) != os_name
                or report.get("measurement_mode") != mode):
            raise ValueError("OS, client, or session attribution mismatch")
        for field, pattern in (("source_sha", SOURCE_SHA), ("package_sha256", PACKAGE_SHA256)):
            if not isinstance(report.get(field), str) or not pattern.fullmatch(report[field]):
                raise ValueError(f"invalid {field}")
    elif version != 1 or any(key in report for key in ("client", "os", "source_sha", "package_sha256")):
        raise ValueError("unsupported report schema")

    requested = report.get("requested_runs")
    runs = report.get("runs")
    errors = report.get("errors")
    if (type(requested) is not int or requested < 1
            or not isinstance(runs, list) or not isinstance(errors, list)
            or len(runs) + len(errors) > requested):
        raise ValueError("invalid run counts or lists")
    if type(report.get("packaged_bytes")) is not int or not valid_number(report["packaged_bytes"]) or not report["packaged_bytes"]:
        raise ValueError("invalid packaged size")
    if "payload_bytes" in report and (type(report["payload_bytes"]) is not int or not valid_number(report["payload_bytes"])):
        raise ValueError("invalid payload size")
    for run in runs:
        if not isinstance(run, dict) or not isinstance(run.get("interaction_ms", {}), dict):
            raise ValueError("invalid run structure")
        values = [run.get(key) for key in ("startup_ms", "idle_tree_rss_bytes",
                                          "sampled_workload_peak_tree_rss_bytes")]
        values.extend(run.get("interaction_ms", {}).values())
        if any(value is not None and not valid_number(value) for value in values):
            raise ValueError("invalid run measurement")
    return version


def report_for(directory, system, client):
    name = f"{system}-{client}"
    report_path = directory / f"{name}.json"
    size_path = directory / f"{name}.bytes"
    report, status, detail = {}, "Missing", "no measurement or package size"
    try:
        if size_path.exists():
            size = int(size_path.read_text(encoding="utf-8-sig").strip())
            if not valid_number(size) or size == 0:
                raise ValueError("invalid package size")
            report["packaged_bytes"] = size
            status, detail = "Partial", "package size only"
    except (OSError, ValueError):
        status, detail = "Malformed", "invalid package size file"
    if report_path.exists():
        try:
            measured = json.loads(report_path.read_text(encoding="utf-8"))
            version = validate_report(measured, system, client)
            if report and measured["packaged_bytes"] != report["packaged_bytes"]:
                raise ValueError("package size disagrees with size file")
        except (OSError, ValueError, RecursionError) as error:
            return report, "Malformed", str(error)
        if status == "Malformed":
            return measured, status, detail
        if version == 1:
            return measured, "Legacy", "descriptive measurements only"
        if not complete(measured):
            return measured, "Partial", "run completion requirements unmet"
        return measured, "Complete", ""
    return report, status, detail


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--report-only", action="store_true", help="Report measurements without selecting a framework")
    parser.add_argument("--source-sha", help="Expected full Git commit SHA")
    parser.add_argument("--expect-linux-dbus", action="store_true", help="Require isolated Linux reports in report-only mode")
    args = parser.parse_args()
    if args.source_sha is not None and not SOURCE_SHA.fullmatch(args.source_sha):
        parser.error("source SHA must be a full lowercase Git commit SHA")
    unavailable = []
    failures = []
    reasons = []
    startup_concerns = []
    reliability = []
    print("| OS | Metric | Avalonia | Tauri |")
    print("| --- | --- | ---: | ---: |")
    systems = SYSTEMS
    if args.report_only and (args.expect_linux_dbus or any(
            (args.directory / f"linux-dbus-{client}.json").exists() for client in CLIENTS)):
        systems = (*systems, "linux-dbus")
    inputs = {(system, client): report_for(args.directory, system, client)
              for system in systems for client in CLIENTS}
    # A malformed size sidecar can leave a parsed JSON report available for display.
    # Check attribution for every such report before using any of its measurements.
    sources = {report["source_sha"] for report, _, _ in inputs.values() if "source_sha" in report}
    packages = {}
    for (system, client), (report, _, _) in inputs.items():
        if ("package_sha256" in report
                and (args.source_sha is None or report["source_sha"] == args.source_sha)):
            slot = (system.removesuffix("-dbus"), client)
            packages.setdefault(report["package_sha256"], set()).add(slot)
    input_failure = False
    for system in systems:
        display = []
        eligible = []
        for client in CLIENTS:
            report, status, detail = inputs[system, client]
            if "source_sha" in report:
                if (args.source_sha is not None and report["source_sha"] != args.source_sha
                        or args.source_sha is None and len(sources) > 1):
                    report, status, detail = {}, "Malformed", "source SHA mismatch"
                elif len(packages[report["package_sha256"]]) > 1:
                    report, status, detail = {}, "Malformed", "package digest reused across OS/client slots"
                elif system == "linux-dbus":
                    base, _, _ = inputs["linux", client]
                    if ("package_sha256" in base
                            and base["source_sha"] == report["source_sha"]
                            and report["package_sha256"] != base["package_sha256"]):
                        report, status, detail = {}, "Malformed", "package digest differs from the standard Linux run"
            verified = status in ("Complete", "Partial") and "source_sha" in report
            completed = sum(all(run.get("interaction_ms", {}).get(key) is not None for key in INTERACTIONS)
                            for run in report.get("runs", [])) if verified else 0
            attempts = report.get("requested_runs", 0)
            if status != "Complete":
                input_failure = True
                failures.append(f"- {system} {client} has {completed} verified runs of {attempts} reported attempts.")
            suffix = f" ({detail})" if detail else ""
            reliability.append(f"- {system} {client} — **{status}**{suffix}. "
                               f"Verified completions: {completed} of {attempts}.")
            display.append(report)
            eligible.append(report if status == "Complete" else {})
        a, t = display
        measurements = {key: (metric(a, key), metric(t, key)) for key in METRICS.values()}
        decision_metrics = {key: tuple(metric(report, key) for report in eligible) for key in METRICS.values()}
        size = decision_metrics["packaged_bytes"]
        startup = measurements["startup_ms"]
        if not (strictly_lower(size) or strictly_lower(decision_metrics["startup_ms"])):
            reasons.append(f"- {system} has no measured Tauri size or startup advantage.")
        if None not in startup and startup[1] > startup[0]:
            startup_concerns.append(
                f"- {system} Tauri startup was {startup[1]:,.2f} ms versus Avalonia at {startup[0]:,.2f} ms."
            )
        for title, key in METRICS.items():
            values = measurements[key]
            for client, value in zip(CLIENTS, values, strict=True):
                if value is None:
                    unavailable.append(f"- {system} {client} {title}")
            formatted = [f"{value:,.2f}" if value is not None else "Unavailable" for value in values]
            print(f"| {system} | {title} | {' | '.join(formatted)} |")
            decision_values = decision_metrics[key]
            if key in INTERACTIONS and None not in decision_values and decision_values[1] > decision_values[0]:
                reasons.append(f"- {system} Tauri was slower for {title}.")

    print("\n### Reliability\n\n" + "\n".join(reliability))
    if unavailable:
        print("\n### Unavailable metrics\n\n" + "\n".join(unavailable))
    if startup_concerns:
        print("\n### Startup concerns\n\n" + "\n".join(startup_concerns))
    if args.report_only:
        return int(input_failure)
    if failures or reasons:
        print("\n### Decision gates not met\n\n" + "\n".join(failures + reasons))
    print(f"\n**Decision: {'Avalonia' if failures or reasons else 'Tauri'}**")
    return int(input_failure)


if __name__ == "__main__":
    raise SystemExit(main())
