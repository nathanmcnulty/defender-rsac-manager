using System.Net;
using System.Text.Json;
using DeviceControl.Hunting;
using Microsoft.VisualBasic.FileIO;

var edited = HuntingPresets.PolicyImpact with
{
    Query = HuntingPresets.PolicyImpact.Query + "\n| take 3",
    Timespan = "PT4H"
};
var body = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "policy-impact.json"));
var fixture = new HuntingResponse(HttpStatusCode.OK, body, "synthetic-policy-impact", "fixture-1");
var fallbackQuery = edited with { Query = edited.Query + "\n// fixture for model-only evidence" };
var modelOnly = body.Replace("USBSTOR\\\\SYNTHETIC-1", "").Replace("\"SYNTHETIC\"", "\"\"");
var discoveryBody = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "discovery.json"));
var emptyQuery = HuntingPresets.Discovery with { Query = HuntingPresets.Discovery.Query + "\n| take 0" };
var transport = new FixtureHuntingTransport([(edited, fixture),
    (fallbackQuery, fixture with { Body = modelOnly, Source = "synthetic-model-only" }),
    (HuntingPresets.Discovery, new(HttpStatusCode.OK, discoveryBody, "synthetic-discovery")),
    (emptyQuery, new(HttpStatusCode.OK, """{"schema":[],"results":[]}""", "empty")),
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
}, CsvOrigin.IndependentInventory);
var mapped = MappingInput.FromCsv(DevicePlatform.Windows, import, ManualHeader);
var huntingMapping = MappingInput.FromHunting(DevicePlatform.Windows, result.Rows[0]);
var candidate = mapped.ToPeripheralCandidate();
Check(candidate is not null && candidate == huntingMapping.ToPeripheralCandidate() &&
    mapped.SourceRowNumber == 2 && huntingMapping.SourceRowNumber == 1 &&
    huntingMapping.Evidence is HuntingEvidence { Row.RowNumber: 1 } &&
    mapped.Evidence == import && !mapped.RequiresPlatformValidation, "shared candidate contract and source identity");
Check(MappingInput.FromCsv(DevicePlatform.MacOS, import, ManualHeader).ToPeripheralCandidate() == candidate,
    "independent manual macOS inventory still projects a candidate");
var otherRow = new CsvEvidence("synthetic.csv", 3, new Dictionary<string, string?>
{
    ["Serial"] = "OTHER", ["Vendor"] = "5678", ["Product"] = "CDEF", ["Name"] = "Other USB"
});
var wrongRow = MappingInput.FromCsv(DevicePlatform.Windows, import,
    field => ManualHeader(field) is { } header ? otherRow.Fields[header] : null);
Check(wrongRow.ToPeripheralCandidate() is null && wrongRow.Evidence == import,
    "values from another row cannot replace headers or become evidence for this row");
var macMapping = MappingInput.FromHunting(DevicePlatform.MacOS, result.Rows[0]);
Check(macMapping.RequiresPlatformValidation && macMapping.ToPeripheralCandidate() is null, "macOS candidate gate");
Check(MappingInput.FromHunting(DevicePlatform.Windows, result.Rows[2]).ToPeripheralCandidate() is null,
    "incomplete peripheral evidence does not produce a candidate");

var discovery = await client.RunAsync(HuntingPresets.Discovery);
var discoveryClauses = HuntingPresets.Discovery.Query.Split('|', StringSplitOptions.TrimEntries);
Check(discoveryClauses.Contains(
    """where ActionType in~ ("UsbDriveMounted", "UsbDriveUnmounted", "RemovableStoragePolicyTriggered")"""),
    "discovery action coverage");
string[] discoveryColumns = ["Timestamp", "ReportId", "DeviceId", "DeviceName", "ActionType", "MediaName",
    "MediaSerialNumber", "MediaInstanceId", "MediaVendorId", "MediaProductId", "AdditionalFields"];
Check(discoveryClauses.Single(clause => clause.StartsWith("project ", StringComparison.Ordinal))["project ".Length..]
    .Split(',', StringSplitOptions.TrimEntries).SequenceEqual(discoveryColumns) &&
    discovery.Schema.Select(column => column.Name).SequenceEqual(discoveryColumns), "discovery projection");
var mount = discovery.Rows.Single();
Check(mount.Value("ActionType") == "UsbDriveMounted" && mount.Value("ReportId") == "42" &&
    MappingInput.FromHunting(DevicePlatform.Windows, mount).ToPeripheralCandidate() == candidate,
    "synthetic mount maps to an evidence-backed candidate");

using var mountCsv = new StringWriter();
discovery.WriteCsv(mountCsv);
using var parser = new TextFieldParser(new StringReader(mountCsv.ToString())) { TrimWhiteSpace = false };
parser.SetDelimiters(",");
var exportedHeaders = parser.ReadFields()!;
var exportedValues = parser.ReadFields()!;
var exportedFields = exportedHeaders.Zip(exportedValues)
    .ToDictionary(pair => pair.First, pair => (string?)pair.Second);
Check(parser.EndOfData && exportedHeaders.SequenceEqual(discoveryColumns.Append(HuntingResults.CsvSourceHeader)) &&
    exportedFields[HuntingResults.CsvSourceHeader] == "Hunting", "hunting CSV provenance survives decoding");
var reimport = new CsvEvidence("mount.csv", 2, exportedFields);
var reimportedMac = MappingInput.FromCsv(DevicePlatform.MacOS, reimport, field => field);
Check(reimportedMac.RequiresPlatformValidation && reimportedMac.ToPeripheralCandidate() is null &&
    MappingInput.FromCsv(DevicePlatform.Windows, reimport, field => field).ToPeripheralCandidate() == candidate,
    "hunting export reimport retains the macOS gate and the Windows candidate");
var manualRoute = new CsvEvidence("mount.csv", 2, exportedFields, CsvOrigin.IndependentInventory);
Check(MappingInput.FromCsv(DevicePlatform.MacOS, manualRoute, field => field).ToPeripheralCandidate() is null,
    "hunting provenance takes precedence over independent inventory selection");
exportedFields.Remove(HuntingResults.CsvSourceHeader);
var legacyExport = new CsvEvidence("legacy-mount.csv", 2, exportedFields);
Check(MappingInput.FromCsv(DevicePlatform.MacOS, legacyExport, field => field).ToPeripheralCandidate() is null,
    "unclassified CSV without provenance fails closed");

foreach (var serial in new[] { "-ABC", "'-ABC", "'ABC" })
{
    var raw = mount.Raw.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
    var serialKey = raw.Keys.Single(key => key.Equals("MediaSerialNumber", StringComparison.OrdinalIgnoreCase));
    raw[serialKey] = JsonSerializer.SerializeToElement(serial);
    var row = mount with { Raw = JsonSerializer.SerializeToElement(raw) };
    Check(MappingInput.FromHunting(DevicePlatform.Windows, row).ToPeripheralCandidate()?.SerialNumber == serial,
        "original hunting row preserves the exact serial");

    using var serialCsv = new StringWriter();
    (discovery with { Rows = Array.AsReadOnly(new[] { row }) }).WriteCsv(serialCsv);
    using var serialParser = new TextFieldParser(new StringReader(serialCsv.ToString())) { TrimWhiteSpace = false };
    serialParser.SetDelimiters(",");
    var headers = serialParser.ReadFields()!;
    var fields = headers.Zip(serialParser.ReadFields()!).ToDictionary(pair => pair.First, pair => (string?)pair.Second);
    var ambiguous = serial != "'ABC";
    Check(fields["MediaSerialNumber"] == (ambiguous ? "'-ABC" : "'ABC"),
        "export protects formula-like serials and retains genuine apostrophes");

    var marked = new CsvEvidence("serial.csv", 2, fields, CsvOrigin.IndependentInventory);
    var windowsMapping = MappingInput.FromCsv(DevicePlatform.Windows, marked, field => field);
    Check(ambiguous ? windowsMapping.ToPeripheralCandidate() is null :
        windowsMapping.ToPeripheralCandidate()?.SerialNumber == serial,
        "marked CSV rejects ambiguous serials and keeps unambiguous apostrophes");
    var macSerial = MappingInput.FromCsv(DevicePlatform.MacOS, marked, field => field);
    Check(macSerial.RequiresPlatformValidation && macSerial.ToPeripheralCandidate() is null,
        "marked serial CSV retains the macOS gate");

    fields.Remove(HuntingResults.CsvSourceHeader);
    var markerless = new CsvEvidence("legacy-serial.csv", 2, fields);
    var markerlessCandidate = MappingInput.FromCsv(DevicePlatform.Windows, markerless, field => field)
        .ToPeripheralCandidate();
    Check(ambiguous ? markerlessCandidate is null : markerlessCandidate?.SerialNumber == serial,
        $"Windows markerless CSV handles source serial {serial}");

    var inventory = new CsvEvidence("inventory.csv", 2, fields, CsvOrigin.IndependentInventory);
    foreach (var platform in new[] { DevicePlatform.Windows, DevicePlatform.MacOS })
        Check(MappingInput.FromCsv(platform, inventory, field => field)
            .ToPeripheralCandidate()?.SerialNumber == fields["MediaSerialNumber"],
            $"{platform} independent inventory retains literal apostrophe-prefixed serials");
}

Check((await client.RunAsync(emptyQuery)).Coverage.ReturnedRows == 0, "empty fixture result");
var throttled = await ExpectAsync<HuntingServiceException>(() => client.RunAsync(new("DeviceEvents")));
Check(throttled.Response.Status == HttpStatusCode.TooManyRequests &&
    throttled.Response.Body.Contains("TooManyRequests"), "Graph error response");
using var defaultBody = JsonDocument.Parse(captured.Request!.Body);
Check(!defaultBody.RootElement.TryGetProperty("Timespan", out _), "optional timespan omitted");
await ExpectAsync<InvalidOperationException>(() => client.RunAsync(edited with { Timespan = "PT5H" }));
await ExpectAsync<OperationCanceledException>(() => client.RunAsync(edited, new CancellationToken(true)));
Console.WriteLine("All hunting fixture checks passed.");

static string? ManualHeader(string field) => field switch
{
    "MediaSerialNumber" => "Serial",
    "MediaVendorId" => "Vendor",
    "MediaProductId" => "Product",
    "MediaName" => "Name",
    _ => null
};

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
