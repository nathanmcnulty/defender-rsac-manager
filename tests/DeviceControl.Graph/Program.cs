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
var hunting = await transport.SendAsync(new(tenant, GraphOperation.RunHuntingQuery, Query: query, Timespan: "P1D"));
Assert(hunting.GetProperty("results")[0].GetProperty("Timestamp").GetString() == "2026-01-01T00:00:00.000Z");

var profiles = await transport.SendAsync(new(tenant, GraphOperation.ListWindowsProfiles));
Assert(profiles.GetProperty("value").EnumerateArray().Select(row => row.GetProperty("id").GetString())
    .SequenceEqual(new[] { "a", "b" }));

await AssertFailure(transport, new(tenant, GraphOperation.ReadMacCustomConfiguration, "denied"),
    GraphFailure.GraphRejected, 403);
await AssertFailure(transport, new(tenant, GraphOperation.ReadWindowsProfileSettings, "blocked"), GraphFailure.RequestFailed);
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

await AssertPostStartCancellation();

async Task AssertPostStartCancellation()
{
    using var cancel = new CancellationTokenSource();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var signal = Path.Combine(Path.GetTempPath(), $"graph-fixture-{Guid.NewGuid():N}");
    var request = transport.SendAsync(new(tenant, GraphOperation.ReadWindowsProfile, "cancel-after-start",
        Query: signal), cancel.Token);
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

static void Assert(bool condition)
{
    if (!condition)
        throw new Exception("Graph fixture assertion failed.");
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
        if (failure == GraphFailure.ResponseTooLarge)
            Assert(exception.Message == "Graph helper: ResponseTooLarge.");
        Assert(!exception.ToString().Contains("sentinel", StringComparison.Ordinal));
    }
}
