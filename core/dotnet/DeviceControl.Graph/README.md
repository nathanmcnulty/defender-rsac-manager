# Optional Graph PowerShell transport

`IGraphTransport` is the platform-neutral caller contract. A caller can explicitly select
`PowerShellGraphTransport` with trusted absolute paths to the PowerShell 7 executable and the
shipped script. Each call starts a child process with `-NoProfile -NonInteractive -File` and binds
one operation to an explicit tenant GUID. Pass a cancellation token to bound the time spent waiting
for browser sign-in and the request. Cancellation stops the PowerShell helper and waits up to
five seconds for it to exit. A browser it launched can stay open.

The helper requires an existing installation of `Microsoft.Graph.Authentication` 2.37.0 or later.
It uses the module's bundled Azure Identity system-browser credential with the existing Microsoft
Graph Command Line Tools public client `14d82eec-204b-4c2f-b7e8-296a70dab67e`, the public Entra
authority, and the localhost loopback redirect. Credential state is in memory for the child process.
The helper calls the browser credential directly because the stock SDK authentication helper can
switch to device code when browser launch fails. Plain browser credential options keep this path
independent of WAM and global Graph PowerShell settings. Requests execute in the child process,
and its JSON output contains only Graph result data or a fixed failure code with optional HTTP status.
The caller discards child stderr. Treat successful response data as tenant data when displaying or storing it.
[Graph SDK 2.37.0 package](https://www.powershellgallery.com/packages/Microsoft.Graph.Authentication/2.37.0) ·
[SDK browser authentication source](https://github.com/microsoftgraph/msgraph-sdk-powershell/blob/v2.37.0/src/Authentication/Authentication.Core/Utilities/AuthenticationHelpers.cs) ·
[SDK default client selection](https://github.com/microsoftgraph/msgraph-sdk-powershell/blob/v2.37.0/src/Authentication/Authentication/Cmdlets/ConnectMgGraph.cs)

Microsoft says browser sign-in with the default client will require `response_mode=form_post`
starting February 23, 2027 at 19:00 UTC. Its published upgrade guidance sets 2.37.0 as the supported
minimum. Brokered sign-in is independent of this enforcement. The 2.37.0 package bundles MSAL
4.82.1, whose system-browser implementation requests and enforces `form_post`. The helper’s actual
browser exchange and tenant acceptance still require a separate live lab check.
[Microsoft maintainer discussion #3629](https://github.com/microsoftgraph/msgraph-sdk-powershell/issues/3629) ·
[SDK enforcement notice](https://github.com/microsoftgraph/msgraph-sdk-powershell#upcoming-browser-based-interactive-sign-in-security-change) ·
[MSAL 4.82.1 system-browser source](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/blob/4.82.1/src/client/Microsoft.Identity.Client/Platforms/Features/DefaultOSBrowser/DefaultOsBrowserWebUi.cs)

## Allowed operations

| Operation | Graph method and path | Delegated scope |
| --- | --- | --- |
| `RunHuntingQuery` | POST `/v1.0/security/runHuntingQuery` | `ThreatHunting.Read.All` |
| `ListWindowsProfiles` | GET `/beta/deviceManagement/configurationPolicies` | `DeviceManagementConfiguration.Read.All` |
| `ReadWindowsProfile` | GET `/beta/deviceManagement/configurationPolicies/{id}` | same Intune read scope |
| `ReadWindowsProfileSettings` | GET `/beta/deviceManagement/configurationPolicies/{id}/settings` | same Intune read scope |
| `ReadWindowsProfileAssignments` | GET `/beta/deviceManagement/configurationPolicies/{id}/assignments` | same Intune read scope |
| `ReadWindowsProfileBundle` | The three Windows profile GETs above for the same ID | same Intune read scope |
| `ReadWindowsReusableGroup` | GET `/beta/deviceManagement/reusablePolicySettings/{id}` | same Intune read scope |
| `ListReferencingProfiles` | GET `/beta/deviceManagement/reusablePolicySettings/{id}/referencingConfigurationPolicies` | same Intune read scope |
| `ReadMacCustomConfiguration` | GET `/v1.0/deviceManagement/deviceConfigurations/{id}` | same Intune read scope |
| `ReadMacCustomConfigurationAssignments` | GET `/v1.0/deviceManagement/deviceConfigurations/{id}/assignments` | same Intune read scope |

The hunting POST executes a read-only query. This transport exposes Intune reads. The HTTP client
disables redirects and the application sends each request once. For collections, the helper accepts
up to 100 distinct HTTPS pages with the original Graph host and path and a single skip parameter.
It returns the combined `value` array or fails the whole read if a page fails. The helper caps each
successful HTTP body at 1 MiB, the total HTTP bodies for a collection at 4 MiB, and its stdout
response at 8 MiB. The .NET caller enforces its own 8 MiB stdout cap. Exceeding any cap returns
`ResponseTooLarge` with no partial collection. Callers still own
RSAC-specific filtering, resource type validation, and authorization decisions.
[Hunting API](https://learn.microsoft.com/graph/api/security-security-runhuntingquery?view=graph-rest-1.0) ·
[Intune configuration policy API](https://learn.microsoft.com/graph/api/intune-deviceconfigv2-devicemanagementconfigurationpolicy-list?view=graph-rest-beta) ·
[Intune permissions](https://learn.microsoft.com/intune/developer/configure-graph-api-access)

## Wire format

Send one UTF-8 JSON object on stdin and close the stream. The object has numeric `version` equal
to 1, a `tenantId` GUID in hyphenated format, and a case-sensitive `operation` from the table.
Use `resourceId` for an item route, `query` for hunting, and optional `timespan` for hunting.
Unused fields can be omitted or null. Resource IDs are 1–128 ASCII letters, digits, underscores,
or hyphens. The helper maps the operation to its scope, route, and HTTP method.

A successful process invocation returns one UTF-8 JSON object on stdout. An `Ok` response contains
`version`, `code`, and `body`. The body is a string containing a JSON object to preserve the Graph
JSON representation. Failures have a fixed `code` such as `InvalidRequest`, `Unavailable`,
`AuthenticationFailed`, `RequestFailed`, or `GraphRejected`. Only `GraphRejected` adds numeric
`status`. Startup, abnormal exit, and malformed response failures map to typed caller failures.

### Windows profile bundle

Send `ReadWindowsProfileBundle` with one tenant GUID and one profile ID. The helper acquires
one token for the Intune read scope and uses it for the profile, settings, and assignments in
sequence. The result body contains `profile`, `settings`, and `assignments`. The two collection
objects each have a complete `value` array. Any failure discards all earlier results.

The three reads share a limit of 100 HTTP requests and 4 MiB of successful HTTP response bodies,
including pagination. The page and stdout limits still apply. The .NET transport cancels the
helper after five minutes or when the caller cancels, whichever comes first. Each bundle runs
in its own helper process. Graph serves the GETs sequentially and may change between reads.

## Offline verification

Run the .NET 10 fixture executable with the absolute path to `pwsh` as its only argument.

```sh
dotnet run --project tests/DeviceControl.Graph -- "$(command -v pwsh)"
```

The fixture runner replaces both browser and Graph calls with recorded synthetic responses. It
requires no Graph module, tenant, sign-in, or network. Live verification of this fallback awaits lab
arbitration. Direct browser and PKCE verification on Windows, macOS, and Linux is a separate gate.
