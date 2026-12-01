# Private v1 release gates

All gates start open. Close a gate by recording the tested commit, platform and version, observable outcome, and private evidence link. Use disposable lab targets for live checks. Record interrupted or unavailable runs with the reason and leave their gates open.

| Gate | Evidence required | Status |
| --- | --- | --- |
| Desktop framework | Same 10,000-device workflow on packaged Tauri and Avalonia builds on Windows, macOS, and Linux. Record package bytes, cold startup, whole process-tree memory, and import and filter timings. Record unavailable measurements separately. | Avalonia selected. Comparable macOS total memory remains open. [Decision and evidence](desktop-framework.md) |
| Packages and smoke | Launch the release-candidate artifact and exercise Groups, Policies, Hunting, CSV and project reopen on each OS. Verify the external smoke project survives package replacement and uninstall. Record the runner or host and package checksum. | Open |
| Local projects and CSV | Map a CSV, review invalid and duplicate rows, add selected devices to a group in each platform, save, close, and reopen the project. Check that references and unrelated data survive. | Open |
| Windows XML | Import and export the groups and rules with GUIDs and references intact. Capture MpCmdRun validation for both exported files on a disposable Windows lab device. | Open |
| macOS local formats and enforcement | Validate v2 JSON against the Microsoft schema, round trip the mobileconfig and confirm unrelated settings survive, load the profile on the disposable onboarded Mac, and observe one allowed and one denied operation. | Open |
| Graph authentication | Test browser authorization code with PKCE and loopback on all three OSes using the authorized tenant and the default Graph PowerShell client, Microsoft Graph Command Line Tools (14d82eec-204b-4c2f-b7e8-296a70dab67e). Check delegated scopes, MFA and Conditional Access. Record successful `form_post` evidence separately from whether Microsoft’s February 23, 2027 service enforcement was in effect. The announced browser response requirement applies to the default client; customer-owned registrations are excluded. If the direct gate fails, verify the process-scoped PowerShell 7 helper with Microsoft.Graph.Authentication 2.37 or later. | Open |
| Live hunting and exception draft | Execute the Graph v1 hunting presets in the lab, and record a known lab deny event. Require the applicable preset and its exported CSV to contain that event’s device, operation and rule, then convert the same row to a local draft with a target, affected deny rule, operation, specific identifier and wider-match confirmation. | Open |
| Windows Intune | Import native Windows profiles and reusable groups. Preview then create and update disposable, unassigned resources and verify read-back. Check both clone-for-profile and in-place behavior. | Open |
| macOS Intune | Import a custom macOS configuration. Preview then create and update a disposable, unassigned configuration and verify read-back, including unrelated settings and scope tags. | Open |
| Intune failure recovery | Verify shared-use warnings, stale-edit rejection, snapshots, stopping on partial failure, and reconciliation after uncertain create. Interrupt one multi-write run, reconcile which writes landed, exercise the documented recovery, and check resulting resources and references by read-back. Keep live write targets disposable. Read back assignments and require an empty collection before each live update and after each live creation, update, or recovery. Run Windows and macOS assigned-profile fixture updates with nonempty known assignments and assert identical before and after assignments. | Open |
| Private release | Verify repository visibility, main commit, private artifact links and checksums, and publish the admin guide with the release. | Open |

Microsoft references for verification

- [Microsoft Device Control samples](https://github.com/microsoft/mdatp-devicecontrol)
- [Configure Device Control on macOS](https://learn.microsoft.com/en-us/defender-endpoint/mac-device-control-manual)
- [Graph v1 hunting endpoint and delegated permission](https://learn.microsoft.com/en-us/graph/api/security-security-runhuntingquery?view=graph-rest-1.0)
- [Microsoft Graph PowerShell issue 3629](https://github.com/microsoftgraph/msgraph-sdk-powershell/issues/3629)

## Native validation

Run these from an elevated PowerShell session with the current Defender platform's `MpCmdRun.exe` on the disposable Windows device. Retain the exit codes and validation output. [Microsoft Windows XML validation](https://learn.microsoft.com/en-us/defender-endpoint/device-control-deploy-manage-gpo)

```powershell
.\MpCmdRun.exe -DeviceControl -TestPolicyXml "C:\Policies\Groups.xml" -Groups
.\MpCmdRun.exe -DeviceControl -TestPolicyXml "C:\Policies\PolicyRules.xml" -Rules
```

Extract the policy JSON from the exported profile and run validation on the onboarded disposable Mac. After loading the profile, verify the effective rules and groups, then attempt the intended operations on separate allowed and blocked test peripherals. Capture the actual results with the profile's checksum. [Microsoft macOS validation and verification](https://learn.microsoft.com/en-us/defender-endpoint/mac-device-control-manual)

```bash
mdatp device-control policy validate --path ./device-control-policy.json
mdatp health --details device_control
mdatp device-control policy rules list
mdatp device-control policy groups list
```

## Shared lab

Use one operator at a time for tenant writes or changes to a test endpoint's policy. Record which disposable resource or endpoint is reserved and release it after the check. Read-only fixture work can proceed in parallel. If a Graph create result is uncertain, reconcile against the tenant before trying again. Retain sanitized before-state and read-back evidence in the private project.
