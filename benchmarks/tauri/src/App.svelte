<script lang="ts">
  import { invoke } from "@tauri-apps/api/core";
  import { onMount } from "svelte";

  const pageSize = 25;
  let devices: string[][] = [];
  let matches = $state<string[][]>([]);
  let page = $state(1);
  let imported = $state(false);
  let busy = $state(false);
  let query = $state("");
  let error = $state("");
  let pageCount = $derived(Math.max(1, Math.ceil(matches.length / pageSize)));
  let rows = $derived(matches.slice((page - 1) * pageSize, page * pageSize));
  let status = $derived(error || (imported
    ? `${matches.length} devices · Page ${page} of ${pageCount}`
    : "Import devices to begin"));

  let filterInput: HTMLInputElement;
  let nextButton: HTMLButtonElement;
  let tableBody: HTMLTableSectionElement;
  let statusElement: HTMLParagraphElement;

  async function importDevices() {
    busy = true;
    try {
      const text = await invoke<string>("read_devices");
      const parsed = text.trimEnd().split(/\r?\n/).slice(1).map(line => line.split("\t"));
      if (parsed.some(row => row.length !== 4)) throw new Error("Expected four columns per device.");
      devices = parsed;
      imported = true;
      applyFilter(query);
    } catch (failure) {
      error = `Import failed: ${failure}`;
    } finally {
      busy = false;
    }
  }

  function applyFilter(value: string) {
    query = value;
    error = "";
    const needle = value.toLowerCase();
    matches = devices.filter(row => row.some(cell => cell.toLowerCase().includes(needle)));
    page = 1;
  }

  function afterFrames() {
    return new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve())));
  }

  async function emit(event: object) {
    await invoke("write_event", { line: JSON.stringify(event) });
  }

  async function measure(name: string, action: () => void | Promise<void>) {
    const start = performance.now();
    await action();
    await afterFrames();
    const elapsed_ms = performance.now() - start;
    const visibleRows = Array.from(tableBody.rows, row => Array.from(row.cells, cell => cell.textContent));
    await emit({ name, elapsed_ms, status: statusElement.textContent, rows: visibleRows });
  }

  onMount(() => {
    void runBenchmark();
  });

  async function runBenchmark() {
    if (!await invoke<boolean>("benchmark_enabled")) return;

    await afterFrames();
    await emit({ name: "ready", unix_ms: Date.now() });
    await new Promise(resolve => setTimeout(resolve, 1500));
    await measure("import", importDevices);
    for (const value of ["engineering", "blocked", "device-099"]) {
      await measure(`filter:${value}`, () => {
        filterInput.value = value;
        filterInput.dispatchEvent(new Event("input", { bubbles: true }));
      });
    }
    await measure("next", () => nextButton.click());
    await emit({ name: "done" });
  }
</script>

<main>
  <div class="toolbar">
    <button onclick={importDevices} disabled={busy}>Import devices</button>
    <input bind:this={filterInput} value={query} oninput={event => applyFilter(event.currentTarget.value)}
      placeholder="Filter devices" aria-label="Filter devices" disabled={!imported} />
    <button onclick={() => page--} disabled={page <= 1}>Previous</button>
    <button bind:this={nextButton} onclick={() => page++} disabled={page >= pageCount}>Next</button>
  </div>
  <p bind:this={statusElement}>{status}</p>
  <table>
    <thead><tr><th>Device</th><th>Platform</th><th>Team</th><th>Status</th></tr></thead>
    <tbody bind:this={tableBody}>
      {#each rows as row}
        <tr>{#each row as cell}<td>{cell}</td>{/each}</tr>
      {/each}
    </tbody>
  </table>
</main>

<style>
  :global(body) { margin: 0; font: 14px system-ui, sans-serif; }
  main { margin: 20px; }
  .toolbar { display: flex; gap: 8px; }
  input { width: 260px; }
  input, button { font: inherit; padding: 5px 8px; }
  p { margin: 8px 0; }
  table { width: 100%; table-layout: fixed; border-collapse: collapse; }
  th, td { height: 24px; padding: 0; text-align: left; }
</style>
