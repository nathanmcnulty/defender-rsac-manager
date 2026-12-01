# Desktop framework decision

Use Avalonia for the Device Control Manager product. Its median resident memory was lower than Tauri's in the comparable Linux and Windows runs, and the Avalonia shell, Hunting editor and policy service can reuse the merged .NET libraries directly. Keep the Tauri benchmark as a comparator.

The focused run investigated Linux session-bus startup and detached macOS WebKit services. The final comparison completed seven validated attempts per client on Linux, Windows and macOS. Both clients used the same 10,000 synthetic records and checked the resulting rows through import, filtering and paging. [Focused Linux and macOS run](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46616353500) · [Final three-OS comparison](https://github.com/nathanmcnulty/defender-rsac-manager/actions/runs/46618571716)

| Host | Avalonia logical payload (MB) | Tauri logical payload (MB) | Avalonia median idle / sampled peak RSS (MiB) | Tauri median idle / sampled peak RSS (MiB) |
| --- | ---: | ---: | ---: | ---: |
| Linux, isolated session bus | 93.8 | 11.9 | 164.6 / 182.9 | 455.0 / 482.4 |
| Windows | 98.9 | 9.3 | 105.0 / 137.4 | 291.2 / 322.8 |
| macOS | 107.2 | 10.7 | Measured process tree | Total unknown |

Logical payload is the sum of extracted regular-file lengths, including the packaged input fixture. It excludes external webview/runtime prerequisites and generated user data. RSS sums observable processes and can count shared pages multiple times. Every macOS Tauri run observed detached WebKit services outside the measured tree, so the total remains unknown. A comparable macOS memory measurement needs accounting for those services.

Median Linux Tauri startup fell from 30.964 s under the original hosted launch to 0.931 s with an isolated session bus. The exact startup call responsible remains unverified.

This records the framework choice for the offline milestone. Release-candidate artifact smoke on all three OSes, native policy validation and enforcement, Graph authentication and live Hunting, Intune write/read-back and recovery, and private publication still require their own evidence. The product exposes embedded Hunting fixtures and local review drafts. See [private release gates](release-gates.md).
