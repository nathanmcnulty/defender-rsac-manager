using System.Diagnostics;
using System.Text.Json;
using DeviceControl.Graph;

var pwshPath = args.Single();
var directory = AppContext.BaseDirectory;
var fixturePath = Path.Combine(directory, "Fixture Graph Helper.ps1");
var helperPath = Path.Combine(directory, "Invoke-DeviceControlGraph.ps1");
var transport = new PowerShellGraphTransport(pwshPath, fixturePath);
var tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");

using var fixtures = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "pages.json")));
var query = fixtures.RootElement.GetProperty("query").GetString();
await AssertOperationPlans();
var hunting = await transport.SendAsync(new(tenant, GraphOperation.RunHuntingQuery, Query: query, Timespan: "P1D"));
Assert(hunting.GetProperty("results")[0].GetProperty("Timestamp").GetString() == "2026-01-01T00:00:00.000Z");

var profiles = await transport.SendAsync(new(tenant, GraphOperation.ListWindowsProfiles));
Assert(profiles.GetProperty("value").EnumerateArray().Select(row => row.GetProperty("id").GetString())
    .SequenceEqual(new[] { "a", "b" }));

await AssertFailure(transport, new(tenant, GraphOperation.ReadMacCustomConfiguration, "denied"),
    GraphFailure.GraphRejected, 403);
await AssertFailure(transport, new(tenant, GraphOperation.ReadWindowsProfileSettings, "blocked"), GraphFailure.RequestFailed);
foreach (var field in new[] { "value-first", "value-second", "link-first", "link-second", "metadata" })
    await AssertRawFailure($"duplicate-page-{field}", null, "RequestFailed", GraphOperation.ReadWindowsProfileSettings);
var settings = new GraphRequest(tenant, GraphOperation.ReadWindowsProfileSettings);
await AssertRawFailure("http-invalid-utf8", null, "RequestFailed", settings.Operation);
await AssertFailure(transport, settings with { ResourceId = "http-invalid-utf8" }, GraphFailure.RequestFailed);
var utf8Page = await transport.SendAsync(settings with { ResourceId = "http-valid-utf8" });
Assert(utf8Page.GetProperty("value")[0].GetProperty("id").GetString() == "sentinel-é");

foreach (var id in new[] { "duplicate-version", "duplicate-code", "duplicate-code-reversed", "duplicate-body",
    "duplicate-status", "duplicate-extra", "invalid-utf8" })
    await AssertFailure(transport, settings with { ResourceId = $"stdout-{id}" }, GraphFailure.ProtocolError);
var utf8Envelope = await transport.SendAsync(settings with { ResourceId = "stdout-valid-utf8" });
Assert(utf8Envelope.GetProperty("id").GetString() == "sentinel-é");

await AssertFailure(transport, settings with { ResourceId = "pages-fresh" }, GraphFailure.ResponseTooLarge);
await AssertRawFailure("pages-cycle", null, "RequestFailed", settings.Operation);
var terminal = await transport.SendAsync(settings with { ResourceId = "pages-terminal" });
Assert(terminal.GetProperty("value").EnumerateArray().Select(row => row.GetProperty("id").GetInt32())
    .SequenceEqual(Enumerable.Range(1, 100)));
await AssertFailure(transport, new(Guid.NewGuid(), GraphOperation.ListWindowsProfiles), GraphFailure.Unavailable);

await AssertFailure(transport, new(Guid.Empty, GraphOperation.ListWindowsProfiles), GraphFailure.InvalidRequest);
await AssertFailure(transport, new(tenant, GraphOperation.ReadWindowsProfile, "../x?$expand=settings"), GraphFailure.InvalidRequest);
await AssertFailure(transport, new(tenant, (GraphOperation)999), GraphFailure.InvalidRequest);
await AssertFailure(transport, new(tenant, GraphOperation.RunHuntingQuery, Query: ""), GraphFailure.InvalidRequest);
await AssertFailure(new PowerShellGraphTransport(Path.Combine(directory, "missing-pwsh"), helperPath),
    new(tenant, GraphOperation.ListWindowsProfiles), GraphFailure.Unavailable);

using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
try
{
    await transport.SendAsync(new(tenant, GraphOperation.ListWindowsProfiles), cancelled.Token);
    throw new Exception("Expected cancellation.");
}
catch (OperationCanceledException)
{
}

foreach (var id in new[] { "oversized", "aggregate", "stdout-overflow" })
{
    await AssertFailure(transport, new(tenant, GraphOperation.ReadWindowsProfileSettings, id),
        GraphFailure.ResponseTooLarge).WaitAsync(TimeSpan.FromSeconds(15));
}

var bundle = new GraphRequest(tenant, GraphOperation.ReadWindowsProfileBundle, "bundle");
var oneShot = new GraphRequest(tenant, GraphOperation.ReadWindowsProfile, "profile-depth-64");
var deepProfile = await transport.SendAsync(oneShot);
var deepBundle = await transport.SendAsync(bundle with { ResourceId = oneShot.ResourceId });
Assert(deepBundle.GetProperty("profile").GetRawText() == deepProfile.GetRawText());
var leaf = deepProfile;
for (var depth = 0; depth < 64; depth++)
    leaf = leaf.GetProperty("nested");
Assert(leaf.GetString() == "leaf");

foreach (var request in new[] { oneShot, bundle })
{
    foreach (var id in new[] { "profile-depth-65", "profile-malformed" })
        await AssertFailure(transport, request with { ResourceId = id }, GraphFailure.RequestFailed);
    foreach (var id in new[] { "stdout-malformed", "stdout-too-deep" })
        await AssertFailure(transport, request with { ResourceId = id }, GraphFailure.ProtocolError);
}

var bundledProfile = await transport.SendAsync(bundle);
Assert(bundledProfile.GetProperty("profile").GetProperty("id").GetString() == "sentinel-profile");
Assert(bundledProfile.GetProperty("settings").GetProperty("value").GetArrayLength() == 2);
Assert(bundledProfile.GetProperty("assignments").GetProperty("value").GetArrayLength() == 1);
Assert(!bundledProfile.GetRawText().Contains("fixture bearer", StringComparison.Ordinal));
await AssertFailure(transport, bundle with { TenantId = Guid.NewGuid() }, GraphFailure.Unavailable);
await AssertFailure(transport, bundle with { ResourceId = "bundle-alias" }, GraphFailure.RequestFailed);
await AssertFailure(transport, bundle with { ResourceId = "bundle-denied" }, GraphFailure.GraphRejected, 403);
foreach (var id in new[] { "bundle-bytes", "bundle-pages" })
    await AssertFailure(transport, bundle with { ResourceId = id }, GraphFailure.ResponseTooLarge);
await AssertRawFailure("bundle-cycle", null, "RequestFailed");
var terminalBundle = await transport.SendAsync(bundle with { ResourceId = "bundle-terminal" });
Assert(terminalBundle.GetProperty("settings").GetProperty("value").GetArrayLength() == 98);
Assert(terminalBundle.GetProperty("assignments").GetProperty("value").GetArrayLength() == 1);

foreach (var extra in new[]
{
    """ "scope":"ThreatHunting.Read.All" """,
    """ "method":"POST" """,
    """ "query":"DeviceEvents" """,
    """ "requests":[{"tenantId":"22222222-2222-2222-2222-222222222222","operation":"RunHuntingQuery"}] """
})
    await AssertRawFailure("bundle", extra, "InvalidRequest");
await AssertRawFailure("bundle-denied", null, "GraphRejected");

await AssertPostStartCancellation(useBundle: false);
await AssertPostStartCancellation(useBundle: true);

async Task AssertOperationPlans()
{
    const string huntingScope = "https://graph.microsoft.com/ThreatHunting.Read.All";
    const string intuneScope = "https://graph.microsoft.com/DeviceManagementConfiguration.Read.All";
    const string id = "fixture_42-id";
    const string windowsProfiles = "/beta/deviceManagement/configurationPolicies";
    const string windowsGroup = $"/beta/deviceManagement/reusablePolicySettings/{id}";
    const string macProfile = $"/v1.0/deviceManagement/deviceConfigurations/{id}";
    const string bundleName = nameof(GraphOperation.ReadWindowsProfileBundle);
    string[] bundleReads =
    [
        nameof(GraphOperation.ReadWindowsProfile),
        nameof(GraphOperation.ReadWindowsProfileSettings),
        nameof(GraphOperation.ReadWindowsProfileAssignments)
    ];
    var expected = new Dictionary<string, (string Method, string Path, string Scope, bool Collection)>(StringComparer.Ordinal)
    {
        [nameof(GraphOperation.RunHuntingQuery)] = ("POST", "/v1.0/security/runHuntingQuery", huntingScope, false),
        [nameof(GraphOperation.ListWindowsProfiles)] = ("GET", windowsProfiles, intuneScope, true),
        [nameof(GraphOperation.ReadWindowsProfile)] = ("GET", $"{windowsProfiles}/{id}", intuneScope, false),
        [nameof(GraphOperation.ReadWindowsProfileSettings)] = ("GET", $"{windowsProfiles}/{id}/settings", intuneScope, true),
        [nameof(GraphOperation.ReadWindowsProfileAssignments)] = ("GET", $"{windowsProfiles}/{id}/assignments", intuneScope, true),
        [nameof(GraphOperation.ReadWindowsReusableGroup)] = ("GET", windowsGroup, intuneScope, false),
        [nameof(GraphOperation.ListReferencingProfiles)] = ("GET", $"{windowsGroup}/referencingConfigurationPolicies", intuneScope, true),
        [nameof(GraphOperation.ReadMacCustomConfiguration)] = ("GET", macProfile, intuneScope, false),
        [nameof(GraphOperation.ReadMacCustomConfigurationAssignments)] = ("GET", $"{macProfile}/assignments", intuneScope, true)
    };
    var names = Enum.GetNames<GraphOperation>();
    var expectedNames = expected.Keys.Append(bundleName).ToArray();
    var missing = names.Except(expectedNames, StringComparer.Ordinal).ToArray();
    var extra = expectedNames.Except(names, StringComparer.Ordinal).ToArray();
    Assert(missing.Length == 0 && extra.Length == 0,
        $"Graph operation plan coverage differs. Missing [{string.Join(", ", missing)}]. Extra [{string.Join(", ", extra)}].");

    var resolver = new PowerShellGraphTransport(pwshPath, Path.Combine(directory, "Fixture Graph Resolver.ps1"));
    foreach (var name in names)
    {
        var operation = Enum.Parse<GraphOperation>(name);
        var request = operation switch
        {
            GraphOperation.RunHuntingQuery => new GraphRequest(tenant, operation, Query: query, Timespan: "P1D"),
            GraphOperation.ListWindowsProfiles => new GraphRequest(tenant, operation),
            _ => new GraphRequest(tenant, operation, id)
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var response = await resolver.SendAsync(request, deadline.Token);
        Assert(response.GetProperty("operation").GetString() == name, $"Expected wire operation {name}.");
        var plan = response.GetProperty("plan");
        if (name == bundleName)
        {
            Assert(plan.GetProperty("Tenant").GetGuid() == tenant && plan.GetProperty("Scope").GetString() == intuneScope,
                $"{bundleName} has the wrong tenant or scope.");
            var reads = plan.GetProperty("Plans");
            Assert(reads.GetArrayLength() == bundleReads.Length, $"{bundleName} has the wrong number of reads.");
            for (var index = 0; index < bundleReads.Length; index++)
                AssertPlan(bundleReads[index], reads[index]);
        }
        else
        {
            AssertPlan(name, plan);
        }
    }

    void AssertPlan(string name, JsonElement plan)
    {
        var (method, path, scope, collection) = expected[name];
        Assert(plan.GetProperty("Tenant").GetGuid() == tenant, $"{name} has the wrong tenant.");
        Assert(plan.GetProperty("Method").GetProperty("Method").GetString() == method, $"{name} must use {method}.");
        Assert(plan.GetProperty("Path").GetString() == path, $"{name} must resolve to {path}.");
        Assert(plan.GetProperty("Scope").GetString() == scope, $"{name} must request {scope}.");
        Assert(plan.GetProperty("Collection").GetBoolean() == collection, $"{name} must have Collection = {collection}.");
    }
}

async Task AssertRawFailure(string id, string? extra, string code,
    GraphOperation operation = GraphOperation.ReadWindowsProfileBundle)
{
    var start = new ProcessStartInfo(pwshPath)
    {
        UseShellExecute = false,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-File", fixturePath })
        start.ArgumentList.Add(argument);
    using var process = Process.Start(start)!;
    var extension = extra is null ? "" : "," + extra;
    await process.StandardInput.WriteAsync($$"""
        {"version":1,"tenantId":"{{tenant:D}}","operation":"{{operation}}","resourceId":"{{id}}"{{extension}}}
        """);
    process.StandardInput.Close();
    var stderr = process.StandardError.ReadToEndAsync();
    using var response = JsonDocument.Parse(await process.StandardOutput.ReadToEndAsync());
    await stderr;
    await process.WaitForExitAsync();
    Assert(process.ExitCode == 0 && response.RootElement.GetProperty("code").GetString() == code);
    Assert(!response.RootElement.TryGetProperty("body", out _) &&
           !response.RootElement.GetRawText().Contains("sentinel", StringComparison.Ordinal));
}

async Task AssertPostStartCancellation(bool useBundle)
{
    using var cancel = new CancellationTokenSource();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var id = $"bundle-cancel-{Guid.NewGuid():N}";
    var signal = Path.Combine(Path.GetTempPath(), $"{id}.signal");
    var request = transport.SendAsync(useBundle ? bundle with { ResourceId = id }
        : new(tenant, GraphOperation.ReadWindowsProfile, "cancel-after-start", Query: signal), cancel.Token);
    Process? browser = null;
    try
    {
        string[] ids = [];
        while (ids.Length != 2 || !ids.All(id => int.TryParse(id, out _)))
        {
            await Task.Delay(25, timeout.Token);
            if (File.Exists(signal))
                ids = (await File.ReadAllTextAsync(signal, timeout.Token)).Split(',');
        }

        browser = Process.GetProcessById(int.Parse(ids[1]));
        using var helper = Process.GetProcessById(int.Parse(ids[0]));
        cancel.Cancel();
        try
        {
            await request.WaitAsync(TimeSpan.FromSeconds(10));
            throw new Exception("Expected post-start cancellation.");
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken == cancel.Token)
        {
            Assert(helper.HasExited && !browser.HasExited);
        }
    }
    finally
    {
        cancel.Cancel();
        if (browser is not null)
        {
            using (browser)
            {
                if (!browser.HasExited)
                    browser.Kill();
                await browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        File.Delete(signal);
    }
}

Console.WriteLine("Graph helper fixtures passed.");

static void Assert(bool condition, string message = "Graph fixture assertion failed.")
{
    if (!condition)
        throw new Exception(message);
}

static async Task AssertFailure(IGraphTransport transport, GraphRequest request, GraphFailure failure, int? status = null)
{
    try
    {
        await transport.SendAsync(request);
        throw new Exception($"Expected {failure}.");
    }
    catch (GraphTransportException exception)
    {
        Assert(exception.Failure == failure && exception.Status == status);
        if (status is null)
            Assert(exception.Message == $"Graph helper: {failure}." && exception.InnerException is null);
        Assert(!exception.ToString().Contains("sentinel", StringComparison.Ordinal));
    }
}
