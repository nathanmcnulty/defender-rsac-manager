# Desktop framework benchmark

Avalonia and Tauri 2 with Rust, Svelte and TypeScript show the same four-column device table. Open either package, select **Import devices**, type a case-insensitive substring in **Filter devices**, and use **Previous** and **Next** to page through 25 rows at a time. Import reads the packaged TSV on demand. Filtering searches all cells across the full dataset, preserves source order, and resets to page one. The fixture has 10,000 synthetic devices and no external data dependencies.

## Run locally on Linux x64

Use .NET 10, Node 22, stable Rust, Python 3.10 or newer, and the operating-system dependencies listed in the workflow. Run from this directory. Use an existing desktop session or prefix the measurement commands with `xvfb-run -a`. Windows and macOS build commands, runner images, and executable paths are in the workflow.

```sh
python3 -m venv out/venv
. out/venv/bin/activate
python -m pip install -r requirements.txt

dotnet publish avalonia -c Release -r linux-x64 --self-contained true -o out/avalonia
avalonia_entry=$(python package.py avalonia linux out/avalonia out/avalonia.zip)

export CARGO_TARGET_DIR="$PWD/out/rust"
(cd tauri && npm ci && npm run check && npm run tauri -- build --no-bundle -- --locked)
tauri_entry=$(python package.py tauri linux out/rust/release/tauri-desktop-benchmark out/tauri.zip)

source_sha=$(git rev-parse HEAD)
python run.py out/avalonia.zip "$avalonia_entry" out/results/linux-avalonia.json --client avalonia --measurement-mode standard --source-sha "$source_sha"
python run.py out/tauri.zip "$tauri_entry" out/results/linux-tauri.json --client tauri --measurement-mode standard --source-sha "$source_sha"
python compare.py out/results --report-only --source-sha "$source_sha"
```

Generate the fixture separately with `python fixture.py devices.tsv`. The package CLI prints the canonical ZIP entry. Linux uses `DesktopBenchmark` and `tauri-desktop-benchmark` at the ZIP root. Windows adds `.exe` to those names. macOS puts the Linux filenames under `Device Benchmark.app/Contents/MacOS/`. The runner requires the exact entry for the selected client and OS. ZIPs contain all published Avalonia runtime files or the Tauri executable with embedded frontend, plus the identical TSV. On macOS both use an app bundle inside the ZIP. Tauri uses the runner's system webview. Sizes describe these unsigned benchmark distributions and exclude OS prerequisites such as WebView2 and WebKitGTK.

## Measurement contract

Set `DESKTOP_BENCH_EVENTS` to an absolute path to enable automated Open → Import → Filter → Next. The executable appends UTF-8 JSON Lines. Version 1 emits `ready` with `unix_ms`, then `import`, `filter:engineering`, `filter:blocked`, `filter:device-099` and `next` events with `elapsed_ms`, `status` and the visible `rows`, followed by `done`. The runner checks every row and the status string for every action. The timers cover the same application handlers used by the visible controls, with completion after two framework animation callbacks. These callbacks allow rendering to advance but do not measure physical display presentation or OS input dispatch.

- **Packaged size.** ZIP bytes using the same compression settings for both clients.
- **Extracted footprint.** Sum of the extracted regular files' logical byte lengths, including the fixture. This excludes filesystem allocation overhead, host runtimes such as WebView2, and per-user data created later.
- **Cold startup.** Launch of a fresh process to the first ready table window, timed using local wall clock. The runner reuses the extracted payload across seven launches, leaves filesystem caches in their natural state, and uses a fresh WebView2 profile directory per launch.
- **Process-tree memory.** Sum of RSS for the app and observable descendants, sampled every 20 ms. Idle is the median from 400–1000 ms after ready. Workload peak is the highest sample from 1500 ms after ready through completion. Summed RSS can count shared pages more than once and excludes OS-managed processes outside the descendant tree, including detached WebKit services.
- **Interaction.** Monotonic milliseconds for import, each individual filter edit, and page advance. Import includes the file read, parsing, first page construction, and render wait. Filters include both table computation and render wait.

The runner writes a versioned JSON report containing the client, measured OS, measurement mode, source commit, SHA-256 of the ZIP it extracted, packaged bytes, requested attempts, validated runs, and errors. Missing memory samples are JSON `null`. GitHub Actions runs the synthetic benchmark tests on public and private repositories. Hosted measurement and report uploads require a private repository. There, the workflow pairs both clients on each runner and retains available results after a measurement failure. The comparison lists missing, partial, malformed, and legacy inputs alongside available measurements and exits with status 1 if any required input is incomplete or unattributed. A Linux-only local comparison therefore reports the Linux measurements and exits with status 1 for missing OS pairs. Legacy reports remain descriptive. Hosted timing varies with VM load. Desktop launch or rendering may be unavailable in a runner session, and this appears as a run failure.

## Focused measurements

The hosted report uses `--report-only` for this historical comparator. See the [desktop framework decision](../docs/desktop-framework.md) for the selection of Avalonia. It keeps the original Linux Xvfb launch conditions and reports a separate pair of Linux results from `dbus-run-session -- xvfb-run` on the same runner. The workflow declares `standard` for the regular launches and `isolated-dbus` for the Linux launches wrapped in `dbus-run-session`. The comparison checks the declared mode against the result slot. JSON also records whether a session bus address was present, plus timestamps for entry into Rust main, Tauri setup, first frontend IPC, and benchmark readiness. The first three timestamps appear in the Tauri startup stage map. Compare the paired Linux environments before attributing the delay to a normal desktop session.

The harness stores the per-process RSS rows for the observed sample closest to the idle median and for the exact sampled workload peak. Each sample sums the root and recursive descendants visible to psutil. On Windows, RSS is the working set. On Linux and macOS, it is resident memory. Shared pages can contribute to multiple rows. The macOS reports separately list newly observed WebKit services outside the tree as unattributed candidates. Host services and private/shared partitioning differ across OSes, so memory totals are comparable within an OS under the same conditions.

## Historical decision rule

Select Tauri only if both clients complete every planned attempt, with at least seven verified attempts each, on Linux, Windows, and macOS. On each OS, Tauri must have a strictly smaller ZIP or lower median startup, and its median must be no slower for every measured table interaction. Apply the comparison at full report precision with no tolerance. Otherwise select Avalonia. Slower startup is reported as a concern and does not affect reliability when the runs complete. Missing metrics are listed separately. Memory does not enter the decision, and available medians from incomplete results are descriptive only.

Run the comparator tests with `python -m unittest discover -s .` from this directory.

## Recorded decision

[Hosted run 46613137118](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46613137118) at `fdae9cdc1a361453d6b6358e92457d60690e42e7` completed seven verified attempts per client on all three OSes. All requested hosted metrics were available.

The original comparator required a smaller ZIP **and** faster median startup on each OS. The corrected comparator accepts either measured advantage on each OS and still requires reliable completion and no slower median table action. Applied to the same six reports, both rules select **Avalonia**. Tauri's smaller ZIP qualified on every OS under the corrected rule. Its 30,827.40 ms median Linux startup versus Avalonia's 641.45 ms is a concern specific to the hosted Xvfb setup. All seven runs completed.

The macOS Next page samples independently veto Tauri. Avalonia took 16.03–25.69 ms and Tauri took 30.00–34.00 ms, with medians of 17.25 ms and 33.00 ms. The ranges do not overlap. The raw JSON reports preserve each sample at measurement precision. The corrected comparison also flags Linux import at 36.00 ms for Tauri and 35.59 ms for Avalonia.
