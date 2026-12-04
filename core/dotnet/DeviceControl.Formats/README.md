# DeviceControl.Formats

A portable .NET 10 library for offline Microsoft Defender for Endpoint Device Control files. It accepts and returns text, so callers own file I/O. Use UTF-8 when saving the exported text. Windows XML and macOS policies have separate APIs and validation.

| Format | API | Offline validation |
| --- | --- | --- |
| Windows `Groups.xml` and `PolicyRules.xml` | `WindowsPolicy.Import(groupsXml, rulesXml)` | Root and known structure, GUIDs, entry type and numeric fields, group references and dependency cycles. Both `Groups` and `PolicyGroups` roots are supported and retained. |
| macOS Defender v2 JSON | `MacPolicy.Import(json)` | Pinned Microsoft Draft 2019-09 schema, unique group and rule IDs, rule group references and nested group clauses that reference earlier groups. |
| macOS XML `.mobileconfig` | `MacMobileConfig.Import(xml)` | A single direct `com.microsoft.wdav` payload with a string at `deviceControl.policy`, validated as macOS v2 JSON. Signed, binary, wrapped and ambiguous inputs are unsupported. |

## Editing

Call `Validate()` for diagnostics. A parseable document with validation errors can still be inspected. Malformed or unsupported containers throw on import. `Snapshot()` returns detached DOM copies. `Edit` and `EditPolicy` apply an explicit callback to a detached copy and return a new instance after validation. Export also validates and throws `PolicyValidationException` if there are diagnostics.

```csharp
using DeviceControl.Formats.MacOS;
using DeviceControl.Formats.Windows;

var windows = WindowsPolicy.Import(groupsXml, rulesXml);
var changedWindows = windows.Edit((groups, rules) =>
    rules.Root!.Elements("PolicyRule").First().Element("Name")!.Value = "Updated rule");
var (changedGroupsXml, changedRulesXml) = changedWindows.Export();

var profile = MacMobileConfig.Import(mobileconfigXml);
var changedProfile = profile.EditPolicy(policy => policy["rules"]![0]!["name"] = "Updated rule");
var changedMobileconfig = changedProfile.Export();
```

The DOM retains source IDs, reference spelling and list order unless a caller explicitly edits them. Unknown XML data and profile settings stay in their containers. Unknown macOS JSON rejected by the pinned schema stays available in snapshots and blocks validated export or an edit that retains the violation. Output preserves document content at the XML/JSON data level. A changed JSON policy may be reformatted, and XML encoding declarations and lexical serialization may differ.

Use `MacMobileConfig.Create(policy, identifier, displayName)` to wrap a standalone JSON policy in a new unsigned, system-scoped profile. Creation assigns fresh profile and payload UUIDs and sets `dlp.features` to include `{"name":"DC_in_dlp","state":"enabled"}` as documented. Editing an imported profile preserves its existing identifiers and DLP preferences. `profile.Policy` exposes the embedded policy, and exporting it as standalone JSON intentionally extracts only that policy.

## Provenance and native gates

The checked-in files below come from [Microsoft's Device Control samples at commit ae2e00ee7f12e024f931357b6e5a22bf589c4053](https://github.com/microsoft/mdatp-devicecontrol/tree/ae2e00ee7f12e024f931357b6e5a22bf589c4053). They are copied byte-for-byte under the [upstream MIT license](Schemas/Microsoft.LICENSE). Fixture names `Groups.xml` and `PolicyRules.xml` replace the upstream BitLocker filenames.

| Local asset | Pinned upstream source |
| --- | --- |
| macOS schema | [device_control_policy_schema.json](https://github.com/microsoft/mdatp-devicecontrol/blob/ae2e00ee7f12e024f931357b6e5a22bf589c4053/macOS/policy/device_control_policy_schema.json) |
| macOS JSON sample | [deny_removable_media_except_kingston.json](https://github.com/microsoft/mdatp-devicecontrol/blob/ae2e00ee7f12e024f931357b6e5a22bf589c4053/macOS/policy/samples/deny_removable_media_except_kingston.json) |
| macOS profile sample | [demo.mobileconfig](https://github.com/microsoft/mdatp-devicecontrol/blob/ae2e00ee7f12e024f931357b6e5a22bf589c4053/macOS/mobileconfig/demo.mobileconfig) |
| Windows BitLocker pair | [example_1_groups.xml](https://github.com/microsoft/mdatp-devicecontrol/blob/ae2e00ee7f12e024f931357b6e5a22bf589c4053/windows/BitLocker/Group%20Policy/example_1_groups.xml), [example_1_rules.xml](https://github.com/microsoft/mdatp-devicecontrol/blob/ae2e00ee7f12e024f931357b6e5a22bf589c4053/windows/BitLocker/Group%20Policy/example_1_rules.xml) |
| Windows printer pair | [Printer_Groups.xml](https://github.com/microsoft/mdatp-devicecontrol/blob/ae2e00ee7f12e024f931357b6e5a22bf589c4053/windows/printer/Group%20Policy/Printer_Groups.xml), [Printer_Policies.xml](https://github.com/microsoft/mdatp-devicecontrol/blob/ae2e00ee7f12e024f931357b6e5a22bf589c4053/windows/printer/Group%20Policy/Printer_Policies.xml) |

The embedded macOS schema has SHA-256 `a389638ffecf66288185dd3ce73131fbf46ce05e902344a61d68eb368a59ac01`. Its references are local to the embedded document. Windows checks are based on the documented XML fields and Microsoft examples. [Windows policy reference](https://learn.microsoft.com/en-us/defender-endpoint/device-control-policies) · [Windows configuration](https://learn.microsoft.com/en-us/defender-endpoint/device-control-configure) · [macOS configuration and DLP feature setting](https://learn.microsoft.com/en-us/defender-endpoint/mac-device-control-configure)

Run the fixture suite from the repository root with `dotnet test core/dotnet/DeviceControl.Formats/Tests -c Release`. The library has no process, network, GPO management or deployment calls. Before use, validate both exported Windows files with `MpCmdRun -DeviceControl -TestPolicyXml` on a test Windows host. On a test Mac, validate the JSON with `mdatp device-control policy validate` and verify profile application and policy enforcement with a representative device. These live gates are outside the fixture suite.
