using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeviceControl.Intune.Adapters;
using Mac = DeviceControl.Intune.Adapters.MacCustomConfigurationAdapter;
using Windows = DeviceControl.Intune.Adapters.WindowsDeviceControlAdapter;

static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);
static void Require(bool condition, string scenario)
{
    if (!condition)
        throw new Exception($"Fixture failed: {scenario}");
    Console.WriteLine($"PASS {scenario}");
}

static JsonElement Change(JsonElement before, string field, JsonNode? value)
{
    var resource = JsonNode.Parse(before.GetRawText())!.AsObject();
    resource[field] = value;
    return JsonSerializer.SerializeToElement(resource);
}

static async Task Reject(Func<Task> operation, string scenario)
{
    try { await operation(); }
    catch (InvalidDataException) { Require(true, scenario); return; }
    Require(false, scenario);
}

var fixture = Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "windows.json")));
var group = fixture.GetProperty("group");
var profile = fixture.GetProperty("profile");
var other = fixture.GetProperty("otherProfile");
var next = Windows.References("fixture-group").Endpoint + "?%24skiptoken=synthetic%2Bcursor";
var calls = new List<string>();
var responses = new Dictionary<string, JsonElement>
{
    [Windows.Group("fixture-group").AbsoluteUri] = group,
    [Windows.References("fixture-group").Endpoint.AbsoluteUri] = JsonSerializer.SerializeToElement(
        new Dictionary<string, object> { ["value"] = new[] { profile }, ["@odata.nextLink"] = next }),
    [next] = JsonSerializer.SerializeToElement(new { value = new[] { other } }),
    [Windows.Profile("fixture-policy").AbsoluteUri] = profile,
    [Windows.Profile("fixture-other").AbsoluteUri] = other,
    [Windows.ProfileSettings("fixture-policy").Endpoint.AbsoluteUri] = fixture.GetProperty("settings"),
    [Windows.ProfileSettings("fixture-other").Endpoint.AbsoluteUri] = Parse("""{"value":[]}"""),
    [Windows.ProfileAssignments("fixture-policy").Endpoint.AbsoluteUri] = fixture.GetProperty("assignments"),
    [Windows.ProfileAssignments("fixture-other").Endpoint.AbsoluteUri] = Parse("""{"value":[]}""")
};
Task<JsonElement> Get(Uri uri, CancellationToken _)
{
    calls.Add(uri.AbsoluteUri);
    return Task.FromResult(responses[uri.AbsoluteUri]);
}
var impact = await Windows.ReadImpactAsync(Get, "fixture-group");
var before = impact.ReferencingProfiles[0];
Require(calls.Count == 9 && calls.Contains(next) && before.Assignments.Count == 1 &&
    impact.ReferencingProfiles.Count == 2, "Windows paged reference walk includes assignments for all consumers");
Require(!Windows.MatchesProfileTemplate(other, "fixture-template") &&
    Windows.MatchesProfileTemplate(profile, "fixture-template"), "Windows requires the supplied template ID");
Require(Windows.Templates.Endpoint.AbsolutePath == "/beta/deviceManagement/configurationPolicyTemplates" &&
    Windows.TemplateDefinitions("fixture-template", "fixture-slot").Endpoint.AbsolutePath ==
    "/beta/deviceManagement/configurationPolicyTemplates/fixture-template/settingTemplates/fixture-slot/settingDefinitions" &&
    Windows.ReusableDefinitions.Endpoint.AbsolutePath == "/beta/deviceManagement/reusableSettings",
    "Windows native template and definition paths");
var rename = Windows.RenameProfile(before, "fixture-template", "Renamed");
Require(rename.Method == "PATCH" && rename.ReadBack == Windows.Profile("fixture-policy") &&
    rename.Body!.Value.EnumerateObject().Count() == 2, "Windows profile rename sends only name and type");
var renamed = before with { Resource = Change(before.Resource, "name", "Renamed") };
Require(Windows.VerifyProfileRename(before, renamed, "Renamed") &&
    !Windows.VerifyProfileRename(before, renamed with { Resource = Change(renamed.Resource, "roleScopeTagIds", new JsonArray()) }, "Renamed") &&
    !Windows.VerifyProfileRename(before, renamed with { Settings = [] }, "Renamed"),
    "Windows profile verification detects scope and setting drift");
var groupRename = Windows.RenameGroup(group, "fixture-group-definition", "Renamed");
Require(groupRename.Body!.Value.EnumerateObject().Count() == 2 &&
    Windows.VerifyGroupRename(impact, impact with { Group = Change(group, "displayName", "Renamed") }, "Renamed"),
    "Windows reusable rename preserves the instance and consumer state");
Require(new[] { Windows.CreateProfile(), Windows.CreateGroup(), Windows.UpdateProfileSettings(), Windows.UpdateGroupSettings() }
    .All(plan => plan.Status == ContractStatus.Unsupported && plan.Body is null && plan.Endpoint is null),
    "Unconfirmed Windows settings and create operations fail closed");
await Reject(() => GraphRead.AllAsync((_, _) => Task.FromResult(Parse(
    """{"value":[],"@odata.nextLink":"https://example.invalid/beta/deviceManagement/configurationPolicies"}""")),
    Windows.Profiles), "Reject cross-host continuation");
await Reject(() => GraphRead.AllAsync((_, _) => Task.FromResult(Parse(
    """{"value":[],"@odata.nextLink":"https://graph.microsoft.com/beta/deviceManagement/configurationPolicies"}""")),
    Windows.Profiles), "Reject repeated continuation");
responses[Windows.Group("fixture-group").AbsoluteUri] = Change(group, "referencingConfigurationPolicyCount", 3);
await Reject(() => Windows.ReadImpactAsync(Get, "fixture-group"), "Reject incomplete reference walk");

var payload = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "device-control.mobileconfig"));
var create = Mac.Create("Synthetic Mac", "", "Synthetic payload", "fixture.mobileconfig", payload);
var created = Change(create.Body!.Value, "id", "fixture-mac");
responses[Mac.Profile("fixture-mac").AbsoluteUri] = created;
responses[Mac.Assignments("fixture-mac").Endpoint.AbsoluteUri] = Parse("""{"value":[]}""");
var mac = await Mac.ReadAsync(Get, "fixture-mac");
Require(create.Method == "POST" && Mac.CreatedProfile(created) == Mac.Profile("fixture-mac") &&
    Mac.VerifyCreate(create, created, mac) && mac.Payload.SequenceEqual(payload),
    "macOS v1 create metadata and base64 payload round trip");
Require(Mac.Create("x", "", "x", "x.xml", payload, scopeTags: []).Status == ContractStatus.Unsupported &&
    Mac.Create("x", "", "x", "x.xml", payload, deploymentChannel: "deviceChannel").Status == ContractStatus.Unsupported,
    "macOS v1 fails closed for explicit scope tags and channel");
mac = mac with { Resource = Change(mac.Resource, "roleScopeTagIds", new JsonArray("fixture-scope")) };
const string policy = """{"rules":[],"groups":[],"settings":{"note":"a & b"}}""";
var update = Mac.UpdatePolicy(mac, policy);
var updated = mac with { Resource = Change(mac.Resource, "payload", update.Body!.Value.GetProperty("payload").GetString()) };
var updatedXml = Encoding.UTF8.GetString(updated.Payload);
Require(update.Method == "PATCH" && update.Body!.Value.EnumerateObject().Count() == 2 &&
    updated.DeviceControlPolicy == policy && updatedXml.Contains("DC_in_dlp", StringComparison.Ordinal) &&
    updatedXml.Contains("preserve me", StringComparison.Ordinal) &&
    Mac.VerifyUpdate(update, mac, updated) &&
    !Mac.VerifyUpdate(update, mac, updated with { Resource = Change(updated.Resource, "roleScopeTagIds", new JsonArray()) }) &&
    !Mac.VerifyUpdate(update, mac, updated with { Assignments = before.Assignments }),
    "macOS policy-only edit preserves unrelated plist settings, scope tags and assignments");
