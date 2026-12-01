using System.Net;
using System.Text.Json;
using DeviceControl.Hunting;

var edited = HuntingPresets.PolicyImpact with
{
    Query = HuntingPresets.PolicyImpact.Query + "\n| take 3",
    Timespan = "PT4H"
};
var body = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "policy-impact.json"));
var fixture = new HuntingResponse(HttpStatusCode.OK, body, "synthetic-policy-impact", "fixture-1");
var fallbackQuery = edited with { Query = edited.Query + "\n// fixture for model-only evidence" };
var modelOnly = body.Replace("USBSTOR\\\\SYNTHETIC-1", "").Replace("\"SYNTHETIC\"", "\"\"");
var transport = new FixtureHuntingTransport([(edited, fixture),
    (fallbackQuery, fixture with { Body = modelOnly, Source = "synthetic-model-only" }),
    (HuntingPresets.Discovery, new(HttpStatusCode.OK, """{"schema":[],"results":[]}""", "empty")),
    (new("DeviceEvents"), new(HttpStatusCode.TooManyRequests, """{"error":{"code":"TooManyRequests"}}""", "error"))]);
var captured = new CapturingTransport(transport);
var client = new GraphHuntingClient(captured);

var result = await client.RunAsync(edited);
var request = captured.Request!;
using var json = JsonDocument.Parse(request.Body);
Check(request.Method == "POST" && request.Path == "/v1.0/security/runHuntingQuery" &&
    request.ContentType == "application/json; charset=utf-8", "Graph request metadata");
Check(GraphHuntingClient.Permission == "ThreatHunting.Read.All" &&
    json.RootElement.GetProperty("Query").GetString() == edited.Query &&
    json.RootElement.GetProperty("Timespan").GetString() == "PT4H", "edited request payload");
Check(HuntingQuery.ForDuration("DeviceEvents", TimeSpan.FromHours(4)).Timespan == "PT4H",
    "duration constructor");
Check(HuntingQuery.ForInterval("DeviceEvents", DateTimeOffset.UnixEpoch,
    DateTimeOffset.UnixEpoch.AddHours(1)).Timespan ==
    "1970-01-01T00:00:00.0000000Z/1970-01-01T01:00:00.0000000Z", "interval constructor");

Check(result.Coverage.ReturnedRows == 3 && !result.Coverage.ReachedRowLimit &&
    result.Source.RequestId == "fixture-1" && result.Rows[0].Value("ReportId") == "1",
    "coverage and source evidence");
Check(result.Filter(new ResultFilter("DeviceName", "formula"), new("RemovableStoragePolicyVerdict", "deny", true))
    .Single().RowNumber == 1, "combined filters");
using var csv = new StringWriter();
result.WriteCsv(csv, new ResultFilter("DeviceName", "formula"));
var export = csv.ToString();
Check(export.Contains("\"'  =formula\"") && export.Contains("\"\"note\"\"") &&
    !export.Contains("example-host") && export.EndsWith("\r\n"), "CSV protection, quoting and filtering");
Check(result.Rows[0].Value("DeviceName") == "  =formula", "CSV preserves in-memory evidence");

var windows = new LocalPolicyTarget("project-a", "policy-a", DevicePlatform.Windows);
var mac = windows with { Platform = DevicePlatform.MacOS };
var rule = new AffectedDenyRule("rule-a", "Block media");
var winPreview = DenyDraftPreview.Create(result, 1, windows, rule, DeniedOperation.Write);
Expect<InvalidOperationException>(() => DenyDraftPreview.Create(result, 1, mac, rule, DeniedOperation.Write));
Check(winPreview.Identifier.Kind == IdentifierKind.InstancePath && winPreview.OtherObservedMatches.Single().RowNumber == 2 &&
    winPreview.RowsMissingComparableIdentifier == 1, "Windows specificity");
Check(winPreview.Confirm(true).Review.Selected.Raw.GetProperty("reportId").GetInt32() == 1, "confirmed draft evidence");
Expect<InvalidOperationException>(() => winPreview.Confirm(false));
Expect<InvalidOperationException>(() => DenyDraftPreview.Create(result, 2, windows, rule, DeniedOperation.Write));
Expect<InvalidOperationException>(() => DenyDraftPreview.Create(result, 1, windows, rule, DeniedOperation.Read));
Expect<InvalidOperationException>(() => DenyDraftPreview.Create(result, 1, windows,
    rule with { ObservedPolicyName = "Different policy" }, DeniedOperation.Write));

var fallback = DenyDraftPreview.Create(await client.RunAsync(fallbackQuery), 1, windows, rule, DeniedOperation.Write);
Check(fallback.Identifier is { Kind: IdentifierKind.VendorProduct, Value: "1234", Product: "ABCD" } &&
    fallback.OtherObservedMatches.Single().RowNumber == 2 && fallback.RowsMissingComparableIdentifier == 1,
    "model fallback exposes other matches and unknowns");

var import = new CsvEvidence("synthetic.csv", 2, new Dictionary<string, string?>
{
    ["Serial"] = "SYNTHETIC", ["Vendor"] = "1234", ["Product"] = "ABCD", ["Name"] = "Sample USB"
});
var mapped = MappingInput.FromCsv(DevicePlatform.Windows, import, field => field switch
{
    "MediaSerialNumber" => import.Fields["Serial"],
    "MediaVendorId" => import.Fields["Vendor"],
    "MediaProductId" => import.Fields["Product"],
    "MediaName" => import.Fields["Name"],
    _ => null
});
var huntingMapping = MappingInput.FromHunting(DevicePlatform.Windows, result.Rows[0]);
Check(mapped.ToPeripheralCandidate() is { } candidate && candidate == huntingMapping.ToPeripheralCandidate() &&
    mapped.SourceRowNumber == 2 && huntingMapping.SourceRowNumber == 1 &&
    huntingMapping.Evidence is HuntingEvidence { Row.RowNumber: 1 } &&
    mapped.Evidence == import && !mapped.RequiresPlatformValidation, "shared candidate contract and source identity");
var macMapping = MappingInput.FromHunting(DevicePlatform.MacOS, result.Rows[0]);
Check(macMapping.RequiresPlatformValidation && macMapping.ToPeripheralCandidate() is null, "macOS candidate gate");
Check(MappingInput.FromHunting(DevicePlatform.Windows, result.Rows[2]).ToPeripheralCandidate() is null,
    "incomplete peripheral evidence does not produce a candidate");

Check((await client.RunAsync(HuntingPresets.Discovery)).Coverage.ReturnedRows == 0, "empty fixture result");
var throttled = await ExpectAsync<HuntingServiceException>(() => client.RunAsync(new("DeviceEvents")));
Check(throttled.Response.Status == HttpStatusCode.TooManyRequests &&
    throttled.Response.Body.Contains("TooManyRequests"), "Graph error response");
using var defaultBody = JsonDocument.Parse(captured.Request!.Body);
Check(!defaultBody.RootElement.TryGetProperty("Timespan", out _), "optional timespan omitted");
await ExpectAsync<InvalidOperationException>(() => client.RunAsync(edited with { Timespan = "PT5H" }));
await ExpectAsync<OperationCanceledException>(() => client.RunAsync(edited, new CancellationToken(true)));
Console.WriteLine("All hunting fixture checks passed.");

static void Check(bool condition, string name)
{
    if (!condition)
        throw new Exception($"Check failed: {name}");
}

static void Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

static async Task<T> ExpectAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T exception) { return exception; }
    throw new Exception($"Expected {typeof(T).Name}");
}

sealed class CapturingTransport(IHuntingTransport inner) : IHuntingTransport
{
    public HuntingRequest? Request { get; private set; }

    public Task<HuntingResponse> SendAsync(HuntingRequest request, CancellationToken cancellationToken)
    {
        Request = request;
        return inner.SendAsync(request, cancellationToken);
    }
}
