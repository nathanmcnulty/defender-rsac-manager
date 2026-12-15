# Device Control Manager

Review and edit Microsoft Defender removable-storage policies on Windows, macOS,
and Linux. Keep an inventory, inspect policy groups and rules, and export policy
files for validation and handoff.

## Download Preview 2

| Desktop | Download | Package trust |
| --- | --- | --- |
| Windows x64 | [ZIP][windows] | App and first-party assemblies signed with timestamped Authenticode |
| macOS arm64 | [ZIP][macos] | Unsigned and unnotarized. macOS may block the downloaded app. |
| Linux x64 | [tar.gz][linux] | Portable archive with published checksums |

Download [SHA256SUMS][checksums] from the same [release][release], then follow the
[verification and launch steps](docs/admin-guide.md#verify-and-install-a-portable-package).

[windows]: https://github.com/nathanmcnulty/defender-rsac-manager/releases/download/v0.1.0-preview.2/DeviceControl.Desktop-win-x64.zip
[macos]: https://github.com/nathanmcnulty/defender-rsac-manager/releases/download/v0.1.0-preview.2/DeviceControl.Desktop-osx-arm64.zip
[linux]: https://github.com/nathanmcnulty/defender-rsac-manager/releases/download/v0.1.0-preview.2/DeviceControl.Desktop-linux-x64.tar.gz
[checksums]: https://github.com/nathanmcnulty/defender-rsac-manager/releases/download/v0.1.0-preview.2/SHA256SUMS
[release]: https://github.com/nathanmcnulty/defender-rsac-manager/releases/tag/v0.1.0-preview.2
[preview-sample]: https://github.com/nathanmcnulty/defender-rsac-manager/blob/v0.1.0-preview.2/docs/admin-guide.md#try-the-offline-workflow

## Try it offline

Use the [Preview 2 offline sample instructions][preview-sample] with the
download above. The five-step reviewed exception walkthrough requires a
current-source build containing **Propose exception**. Live Graph, Intune deployment, and
endpoint enforcement have separate [qualification requirements](docs/release-gates.md).

[Reviewed exception walkthrough for current-source builds](docs/admin-guide.md#try-the-offline-workflow) ·
[Roadmap](docs/roadmap.md) ·
[Report an issue](https://github.com/nathanmcnulty/defender-rsac-manager/issues/new/choose)

![The Preview 2 Groups workspace with a Windows practice group and two synthetic devices](docs/screenshots/preview-2-inventory.png)

[Policy inspector](docs/screenshots/preview-2-policies.png) ·
[Offline Hunting](docs/screenshots/preview-2-hunting.png)

## License

Project code is released under [The Unlicense](LICENSE). Bundled Microsoft schemas retain their [original license](core/dotnet/DeviceControl.Formats/Schemas/Microsoft.LICENSE). The desktop app includes [Source Sans 3](https://github.com/adobe-fonts/source-sans/tree/3.052R) under the [SIL Open Font License](app/DeviceControl.Desktop/Assets/Fonts/SOURCE-SANS-LICENSE.txt).
