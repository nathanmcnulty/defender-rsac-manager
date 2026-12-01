# Intune bridge

This .NET 8 library connects the platform GET adapters to the safety contracts. Normal composition exposes typed imports, configured Windows impact, and safety previews. Each preview carries a write availability reason. The library has no Graph mutation callback, credentials, or authentication implementation.

## Pinned integration inputs

| Merged dependency | Merge commit | PR head |
| --- | --- | --- |
| #6 Intune safety and recovery | `786d0f05e1dd737dc4798959462df33904d3a723` | `2129835d13f9658ec3d35fecd9168f1445aceca0` |
| #9 Windows and macOS adapters | `1c863d62fe685b6df630d65d4308af159b713681` | `1499c1cda6b5e2a6328288cb6e23dd82b8b82160` |

The bridge references both libraries directly from this main base.

## Reads and state

- Construct the bridge with one tenant and a reader verified for that tenant. Every GET receives the bound tenant. A mismatched request fails before transport. The caller owns transport identity verification.
- Windows imports take a confirmed template or reusable setting definition ID. An impact import uses the paged reverse relationship and includes other templates. Its assignments describe configured targets and filters. Effective membership and deployment results require separate evidence.
- Safety state requires explicit scope tags, including an explicit empty list, and verified reference slot coverage for Windows profiles. Raw imports preserve the observed data when tags or slot evidence is unavailable. A slot reader must report the complete mapping for each profile, including profiles outside the selected template. Only the fixture supplies a mapping here. The paged relationship proves consumer identities but supplies no slot IDs.
- Projections sort object properties and row IDs ordinally, store scope tags as an ordinal set, and retain array order, number spelling, nested row data, and unknown resource fields. They reject duplicate JSON property names. Graph context and modification time are transport or server-managed fields. ETags and observed revisions are opaque drift values and confer no authority to issue a conditional request.
- The macOS import retains the original payload bytes. The safety state projects the selected policy as canonical JSON and the remaining parsed plist by applying the adapter's fixed policy placeholder. The fixture checks exact source payload bytes independently before its simulated PATCH. Safety preview accepts one selected policy replacement and expects the caller to validate the Defender schema.

## Write gates

- #9 supplies exact source-payload binding in `VerifyUpdate` and validates Windows setting and assignment row shapes. The bridge uses the same public signatures. The in-memory fixture additionally checks the source bytes at the simulated mutation boundary. This check establishes no Graph atomicity or conditional-write support.
- Windows native mutations require authoritative template and definition evidence, complete scope tags, slot identity, payload semantics and create correlation. Before enabling clone and rebind, #6 and #9 need a shared projection contract for clone-specific metadata and stable settings that distinguish the edited reference from the rest of the opaque row. A reverse relationship count is checked for completeness. The group and its impact are separate GETs, so the caller can still observe changes between reads.
- Windows rename and standalone macOS create previews in #9 need their own safety apply and reconciliation contracts before they can be executed. The fixture exercises the existing in-place macOS policy contract. An uncertain PATCH is inspected through the saved snapshot and typed read-back. The same operation ID blocks replay. An observed match cannot establish authorship of a write.
- Live apply also requires a supported durable journal and verified transport semantics. The bridge fixture journal is in memory on all runners. The merged safety suite separately exercises the native file journal on Linux x64, including fail-closed behavior on unsupported storage. Journal writes require verified procfs and ext-family filesystems along the journal path. The safety suite checks rejection on other platforms. Deployment-storage power-loss recovery remains unverified.

## Fixture verification

From the repository root, run the following with the .NET 8 SDK.

```sh
dotnet run --project core/dotnet/DeviceControl.Intune.Bridge/fixtures/Fixtures.csproj -c Release
dotnet run --project core/dotnet/DeviceControl.Intune.Adapters/fixtures/Fixtures.csproj -c Release
dotnet test core/dotnet/DeviceControl.Intune/tests/DeviceControl.Intune.Tests.csproj -c Release
```

The bridge fixture uses synthetic tenants and endpoints resolved entirely from local fixtures. It verifies tenant checks, pagination, metadata completeness, scope tags, configured assignments and filters, unavailable mutations, simulated PATCH and read-back, drift, and a lost reply with no replay. Its assigned macOS profile checks exact assignment rows (including an exclusion filter), scope tags, and metadata after simulated PATCH. Hosted core CI runs the three Intune suites on Linux, Windows, and macOS for bridge changes.
