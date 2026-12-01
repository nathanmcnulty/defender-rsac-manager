#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

use std::{env, fs, io::Write, path::PathBuf};

#[tauri::command]
fn read_devices() -> Result<String, String> {
    let executable = env::current_exe().map_err(|error| error.to_string())?;
    fs::read_to_string(executable.with_file_name("devices.tsv")).map_err(|error| error.to_string())
}

fn event_path() -> Option<PathBuf> {
    env::var_os("DESKTOP_BENCH_EVENTS").map(PathBuf::from)
}

#[tauri::command]
fn benchmark_enabled() -> bool {
    event_path().is_some()
}

#[tauri::command]
fn write_event(line: String) -> Result<(), String> {
    let path = event_path().ok_or("Benchmark mode is disabled")?;
    if line.contains('\n') || line.contains('\r') {
        return Err("Expected a single event line".into());
    }
    let mut file = fs::OpenOptions::new()
        .create(true)
        .append(true)
        .open(path)
        .map_err(|error| error.to_string())?;
    writeln!(file, "{line}").map_err(|error| error.to_string())
}

fn main() {
    tauri::Builder::default()
        .invoke_handler(tauri::generate_handler![read_devices, benchmark_enabled, write_event])
        .run(tauri::generate_context!())
        .expect("could not start the desktop benchmark");
}
