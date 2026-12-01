# Desktop framework benchmark

Avalonia and Tauri 2 with Rust, Svelte and TypeScript show the same four-column device table. Open either package, select **Import devices**, type a case-insensitive substring in **Filter devices**, and use **Previous** and **Next** to page through 25 rows at a time. Import reads the packaged TSV on demand. Filtering searches all cells across the full dataset, preserves source order, and resets to page one. The fixture has 10,000 synthetic devices and no external data dependencies.

## Run locally on Linux x64

Use .NET 8, Node 22, stable Rust, Python 3.10 or newer, and the operating-system dependencies listed in the workflow. Run from this directory. Use an existing desktop session or prefix the measurement commands with `xvfb-run -a`. Windows and macOS build commands, runner images, and executable paths are in the workflow.

```sh
python3 -m venv out/venv
. out/venv/bin/activate
python -m pip install -r requirements.txt

dotnet publish avalonia -c Release -r linux-x64 --self-contained true -o out/avalonia
avalonia_entry=$(python package.py avalonia linux out/avalonia out/avalonia.zip)

export CARGO_TARGET_DIR="$PWD/out/rust"
(cd tauri && npm ci && npm run check && npm run tauri -- build --no-bundle -- --locked)
tauri_entry=$(python package.py tauri linux out/rust/release/tauri-desktop-benchmark out/tauri.zip)

python run.py out/avalonia.zip "$avalonia_entry" out/results/linux-avalonia.json
python run.py out/tauri.zip "$tauri_entry" out/results/linux-tauri.json
python compare.py out/results
```

Generate the fixture separately with `python fixture.py devices.tsv`. The package CLI prints the relative executable path. ZIPs contain all published Avalonia runtime files or the Tauri executable with embedded frontend, plus the identical TSV. On macOS both use an app bundle inside the ZIP. Tauri uses the runner's system webview. Sizes describe these unsigned benchmark distributions and exclude OS prerequisites such as WebView2 and WebKitGTK.

## Measurement contract

Set `DESKTOP_BENCH_EVENTS` to an absolute path to enable automated Open → Import → Filter → Next. The executable appends UTF-8 JSON Lines. Version 1 emits `ready` with `unix_ms`, then `import`, `filter:engineering`, `filter:blocked`, `filter:device-099` and `next` events with `elapsed_ms`, `status` and the visible `rows`, followed by `done`. The runner checks every row and the status string for every action. The timers cover the same application handlers used by the visible controls, with completion after two framework animation callbacks. These callbacks allow rendering to advance but do not measure physical display presentation or OS input dispatch.

- **Packaged size.** ZIP bytes using the same compression settings for both clients.
- **Cold startup.** Launch of a fresh process to the first ready table window, timed using local wall clock. The runner reuses the extracted payload across seven launches, leaves filesystem caches in their natural state, and uses a fresh WebView2 profile directory per launch.
- **Process-tree memory.** Sum of RSS for the app and observable descendants, sampled every 20 ms. Idle is the median from 400–1000 ms after ready. Workload peak is the highest sample from 1500 ms after ready through completion. Summed RSS can count shared pages more than once and excludes OS-managed processes outside the descendant tree, including detached WebKit services.
- **Interaction.** Monotonic milliseconds for import, each individual filter edit, and page advance. Import includes the file read, parsing, first page construction, and render wait. Filters include both table computation and render wait.

The runner writes a versioned JSON report containing packaged bytes, requested attempts, validated runs, and errors. Missing memory samples are JSON `null`. The GitHub workflow pairs both clients on each runner, publishes their reports even after a measurement failure, and lists unavailable metrics separately. Hosted timing varies with VM load. Desktop launch or rendering may be unavailable in a runner session, and this appears as a run failure.

## Decision rule

Select Tauri only if both clients complete all seven or more planned attempts with size, startup, and interaction metrics available on Linux, Windows, and macOS. On each OS, Tauri must have a strictly smaller ZIP, lower median startup, and a median no slower for every interaction. Otherwise select Avalonia. Memory is reported separately and does not enter the performance comparison. Available medians from incomplete results are descriptive only.
