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
var truncatedImpact = impact with { ReferencingProfiles = [before] };
Require(!Windows.VerifyGroupRename(truncatedImpact,
    truncatedImpact with { Group = Change(group, "displayName", "Renamed") }, "Renamed"),
    "Windows reusable rename rejects matching truncated consumer snapshots");
var duplicatedImpact = impact with { ReferencingProfiles = [before, before] };
Require(!Windows.VerifyGroupRename(duplicatedImpact,
    duplicatedImpact with { Group = Change(group, "displayName", "Renamed") }, "Renamed"),
    "Windows reusable rename rejects matching duplicate consumers even when counts agree");
Require(new[] { Windows.CreateProfile(), Windows.CreateGroup(), Windows.UpdateProfileSettings(), Windows.UpdateGroupSettings() }
    .All(plan => plan.Status == ContractStatus.Unsupported && plan.Body is null && plan.Endpoint is null),
    "Unconfirmed Windows settings and create operations fail closed");
await Reject(() => GraphRead.AllAsync((_, _) => Task.FromResult(Parse(
    """{"value":[],"@odata.nextLink":"https://example.invalid/beta/deviceManagement/configurationPolicies"}""")),
    Windows.Profiles), "Reject cross-host continuation");
await Reject(() => GraphRead.AllAsync((_, _) => Task.FromResult(Parse(
    """{"value":[],"@odata.nextLink":"https://graph.microsoft.com/beta/deviceManagement/configurationPolicies"}""")),
    Windows.Profiles), "Reject repeated continuation");
foreach (var page in new[]
{
    """{"value":[{"id":"fixture"}],"value":[]}""",
    """{"value":[],"value":[{"id":"fixture"}]}""",
    $$"""{"value":[],"@odata.nextLink":"{{Windows.Profiles.Endpoint}}?$skip=2","@odata.nextLink":null}""",
    $$"""{"value":[],"@odata.nextLink":null,"@odata.nextLink":"{{Windows.Profiles.Endpoint}}?$skip=2"}""",
    """{"value":[],"@odata.context":"first","@odata.context":"second"}"""
})
{
    var pageReads = 0;
    await Reject(() => GraphRead.AllAsync((_, _) => Task.FromResult(++pageReads == 1
        ? Parse(page) : Parse("""{"value":[]}""")), Windows.Profiles),
        "Reject duplicate top-level collection fields");
    Require(pageReads == 1, "Duplicate fields never trigger a continuation");
}
responses[Windows.Group("fixture-group").AbsoluteUri] = Change(group, "referencingConfigurationPolicyCount", 3);
await Reject(() => Windows.ReadImpactAsync(Get, "fixture-group"), "Reject incomplete reference walk");
responses[Windows.Group("fixture-group").AbsoluteUri] = group;

var settingsPath = Windows.ProfileSettings("fixture-policy").Endpoint.AbsoluteUri;
var incompleteSetting = Parse("""{"id":"fixture-setting"}""");
responses[settingsPath] = JsonSerializer.SerializeToElement(new { value = new[] { incompleteSetting } });
await Reject(() => Windows.ReadProfileAsync(Get, "fixture-policy"), "Reject ID-only setting even when the setting count matches");
responses[settingsPath] = fixture.GetProperty("settings");
Require(!Windows.VerifyProfileRename(before with { Settings = [incompleteSetting] },
    renamed with { Settings = [incompleteSetting] }, "Renamed"),
    "Windows profile verification rejects matching incomplete settings");

static JsonObject SettingInstance(string type, string property, JsonNode? value) => new()
{
    ["@odata.type"] = $"#microsoft.graph.deviceManagementConfiguration{type}Instance",
    ["settingDefinitionId"] = "fixture-definition",
    [property] = value
};

var validLeaf = JsonNode.Parse(before.Settings[0].GetProperty("settingInstance").GetRawText())!;
var blankDefinition = validLeaf.DeepClone();
blankDefinition["settingDefinitionId"] = " ";
var unknownInstance = validLeaf.DeepClone();
unknownInstance["@odata.type"] = "#microsoft.graph.futureSettingInstance";
var nestedInstance = SettingInstance("GroupSettingCollection", "groupSettingCollectionValue",
    new JsonArray(new JsonObject
    {
        ["@odata.type"] = "#microsoft.graph.deviceManagementConfigurationGroupSettingValue",
        ["children"] = new JsonArray(SettingInstance("ChoiceSetting", "choiceSettingValue", new JsonObject
        {
            ["@odata.type"] = "microsoft.graph.deviceManagementConfigurationChoiceSettingValue",
            ["value"] = "fixture-option",
            ["children"] = new JsonArray(validLeaf.DeepClone())
        }))
    }));
var malformedInstances = new List<(JsonNode Instance, string Scenario)>
{
    (new JsonObject(), "empty setting instance"),
    (blankDefinition, "blank definition ID"),
    (unknownInstance, "unknown setting instance type"),
    (SettingInstance("SettingGroupCollection", "groupSettingCollectionValue", new JsonArray()), "unsupported setting group type"),
    (SettingInstance("SimpleSetting", "simpleSettingValue", null), "null simple value"),
    (SettingInstance("SimpleSetting", "simpleSettingValue", new JsonObject()), "empty simple value"),
    (SettingInstance("SimpleSetting", "simpleSettingValue",
        JsonNode.Parse("""{"@odata.type":"#microsoft.graph.deviceManagementConfigurationIntegerSettingValue","value":"1"}""")),
        "string in place of an integer value"),
    (SettingInstance("ChoiceSetting", "choiceSettingValue", new JsonObject
    {
        ["@odata.type"] = "#microsoft.graph.deviceManagementConfigurationChoiceSettingValue",
        ["value"] = "option"
    }), "omitted choice children"),
    (SettingInstance("GroupSettingCollection", "groupSettingCollectionValue", new JsonObject()), "object in place of a collection"),
    (SettingInstance("GroupSettingCollection", "groupSettingCollectionValue",
        new JsonArray(new JsonObject
        {
            ["@odata.type"] = "#microsoft.graph.deviceManagementConfigurationGroupSettingValue",
            ["children"] = new JsonArray(new JsonObject())
        })), "empty nested instance")
};
foreach (var valueKind in new[] { "group", "choice" })
{
    foreach (var missing in new[] { true, false })
    {
        var instance = nestedInstance.DeepClone();
        var groupValue = instance["groupSettingCollectionValue"]![0]!.AsObject();
        var value = valueKind == "group"
            ? groupValue
            : groupValue["children"]![0]!["choiceSettingValue"]!.AsObject();
        if (missing)
            value.Remove("@odata.type");
        else
            value["@odata.type"] = "#microsoft.graph.futureSettingValue";
        malformedInstances.Add((instance, $"{(missing ? "missing" : "unknown")} {valueKind} value discriminator"));
    }
}

foreach (var (instance, scenario) in malformedInstances)
{
    var setting = Change(incompleteSetting, "settingInstance", instance.DeepClone());
    responses[settingsPath] = JsonSerializer.SerializeToElement(new { value = new[] { setting } });
    await Reject(() => Windows.ReadProfileAsync(Get, "fixture-policy"), $"Windows profile read rejects {scenario}");
    Require(!Windows.VerifyProfileRename(before with { Settings = [setting] },
        renamed with { Settings = [setting] }, "Renamed"), $"Windows profile verification rejects matching {scenario}");

    var malformedGroup = Change(group, "settingInstance", instance.DeepClone());
    responses[Windows.Group("fixture-group").AbsoluteUri] = malformedGroup;
    await Reject(() => Windows.ReadGroupAsync(Get, "fixture-group"), $"Windows reusable setting read rejects {scenario}");
    Require(!Windows.VerifyGroupRename(impact with { Group = malformedGroup },
        impact with { Group = Change(malformedGroup, "displayName", "Renamed") }, "Renamed"),
        $"Windows group verification rejects matching {scenario}");
}

var nestedSetting = Change(incompleteSetting, "settingInstance", nestedInstance.DeepClone());
var nestedGroup = Change(group, "settingInstance", nestedInstance.DeepClone());
responses[Windows.Group("fixture-group").AbsoluteUri] = nestedGroup;
var assignmentsPath = Windows.ProfileAssignments("fixture-policy").Endpoint.AbsoluteUri;
responses[settingsPath] = JsonSerializer.SerializeToElement(new { value = new[] { nestedSetting } });
responses[assignmentsPath] = Parse("""
    {"value":[
        {"id":"include","target":{"@odata.type":"#microsoft.graph.groupAssignmentTarget","groupId":"included"}},
        {"id":"exclude","target":{"@odata.type":"#microsoft.graph.exclusionGroupAssignmentTarget","groupId":"excluded"}},
        {"id":"devices","target":{"@odata.type":"#microsoft.graph.allDevicesAssignmentTarget"}},
        {"id":"users","target":{"@odata.type":"#microsoft.graph.allLicensedUsersAssignmentTarget"}}
    ]}
    """);
var completeImpact = await Windows.ReadImpactAsync(Get, "fixture-group");
var completeProfile = completeImpact.ReferencingProfiles[0];
Require(completeProfile.Assignments.Count == 4 &&
    Windows.VerifyProfileRename(completeProfile, completeProfile with { Resource = renamed.Resource }, "Renamed") &&
    Windows.VerifyGroupRename(completeImpact, completeImpact with { Group = Change(nestedGroup, "displayName", "Renamed") }, "Renamed"),
    "Windows reads and verifies nested instances, group inclusion and exclusion, all devices, and all licensed users");
responses[settingsPath] = fixture.GetProperty("settings");
responses[assignmentsPath] = fixture.GetProperty("assignments");
responses[Windows.Group("fixture-group").AbsoluteUri] = group;

var otherAssignmentsPath = Windows.ProfileAssignments("fixture-other").Endpoint.AbsoluteUri;
var nextAssignments = otherAssignmentsPath + "?%24skiptoken=synthetic-assignment-cursor";
var idOnlyAssignment = Parse("""{"id":"fixture-incomplete-assignment"}""");
responses[otherAssignmentsPath] = Change(fixture.GetProperty("assignments"), "@odata.nextLink", nextAssignments);
responses[nextAssignments] = JsonSerializer.SerializeToElement(new { value = new[] { idOnlyAssignment } });
calls.Clear();
await Reject(() => Windows.ReadImpactAsync(Get, "fixture-group"), "Reject ID-only assignment on the second assignment page of the second consumer");
Require(calls.Contains(next) && calls.Contains(nextAssignments), "Malformed consumer assignment regression reaches both continuations");

foreach (var malformed in new[] { idOnlyAssignment, Change(idOnlyAssignment, "target", "invalid"),
    Change(idOnlyAssignment, "target", new JsonObject()),
    Change(idOnlyAssignment, "target", new JsonObject { ["@odata.type"] = " " }),
    Change(idOnlyAssignment, "target", JsonNode.Parse("""{"@odata.type":"#microsoft.graph.groupAssignmentTarget"}""")),
    Change(idOnlyAssignment, "target", JsonNode.Parse("""{"@odata.type":"#microsoft.graph.exclusionGroupAssignmentTarget"}""")),
    Change(idOnlyAssignment, "target", JsonNode.Parse("""{"@odata.type":"#microsoft.graph.groupAssignmentTarget","groupId":" "}""")),
    Change(idOnlyAssignment, "target", JsonNode.Parse("""{"@odata.type":"#microsoft.graph.exclusionGroupAssignmentTarget","groupId":42}""")),
    Change(idOnlyAssignment, "target", JsonNode.Parse("""{"@odata.type":"#microsoft.graph.futureAssignmentTarget","groupId":"fixture"}""")) })
{
    responses[nextAssignments] = JsonSerializer.SerializeToElement(new { value = new[] { malformed } });
    await Reject(() => Windows.ReadImpactAsync(Get, "fixture-group"), "Reject malformed assignment target in a complete Windows snapshot");
    Require(!Windows.VerifyProfileRename(before with { Assignments = [malformed] },
        renamed with { Assignments = [malformed] }, "Renamed"),
        "Windows profile verification rejects matching malformed assignments");
    var incompleteImpact = impact with
    {
        ReferencingProfiles = [before, impact.ReferencingProfiles[1] with { Assignments = [malformed] }]
    };
    Require(!Windows.VerifyGroupRename(incompleteImpact,
        incompleteImpact with { Group = Change(group, "displayName", "Renamed") }, "Renamed"),
        "Windows group verification rejects matching malformed consumer assignments");
}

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

var originalProjection = Mac.ProjectPolicy(mac.Payload);
var updatedProjection = Mac.ProjectPolicy(updated.Payload);
Require(originalProjection.PolicyJson == mac.DeviceControlPolicy && updatedProjection.PolicyJson == policy &&
    originalProjection.PreservedPayload == updatedProjection.PreservedPayload &&
    originalProjection.PreservedPayload == Mac.UpdatePolicy(mac, "{}").Body!.Value.GetProperty("payload").GetString(),
    "macOS projection keeps the same placeholder across policy edits and matches the plist encoding");

var macAssignmentsPath = Mac.Assignments("fixture-mac").Endpoint.AbsoluteUri;
var originalWindowsAssignments = responses[assignmentsPath];
static JsonElement Assignment(string targetFields) => Parse(
    "{\"id\":\"fixture-assignment\",\"target\":{" + targetFields + "}}");
static JsonElement Envelope(JsonElement row) => JsonSerializer.SerializeToElement(new { value = new[] { row } });

foreach (var malformed in new[]
{
    Parse("""{"id":"fixture-assignment"}"""),
    Assignment("\"id\":\"target-only\""),
    Assignment("\"@odata.type\":\"#microsoft.graph.groupAssignmentTarget\""),
    Assignment("\"@odata.type\":\"microsoft.graph.exclusionGroupAssignmentTarget\"")
})
{
    responses[macAssignmentsPath] = Envelope(malformed);
    await Reject(() => Mac.ReadAsync(Get, "fixture-mac"), "macOS raw read rejects incomplete assignment targets");
    Require(!Mac.VerifyUpdate(update, mac with { Assignments = [malformed] }, updated with { Assignments = [malformed] }),
        "macOS public update verifier rejects identical incomplete assignment targets");
}

const string devicesTarget = "\"@odata.type\":\"#microsoft.graph.allDevicesAssignmentTarget\"";
const string filterTypeField = "deviceAndAppManagementAssignmentFilterType";
const string filterIdField = "deviceAndAppManagementAssignmentFilterId";
foreach (var filterType in new[] { "include", "exclude" })
{
    var target = devicesTarget + $",\"{filterTypeField}\":\"{filterType}\"";
    foreach (var filterId in new[] { "", $",\"{filterIdField}\":null", $",\"{filterIdField}\":42",
        $",\"{filterIdField}\":\"\"", $",\"{filterIdField}\":\" \"" })
    {
        var malformed = Assignment(target + filterId);
        responses[macAssignmentsPath] = responses[assignmentsPath] = Envelope(malformed);
        await Reject(() => Mac.ReadAsync(Get, "fixture-mac"), $"macOS rejects {filterType} without a nonblank filter ID");
        await Reject(() => Windows.ReadProfileAsync(Get, "fixture-policy"), $"Windows rejects {filterType} without a nonblank filter ID");
        Require(!Mac.VerifyUpdate(update, mac with { Assignments = [malformed] }, updated with { Assignments = [malformed] }) &&
            !Windows.VerifyProfileRename(before with { Assignments = [malformed] }, renamed with { Assignments = [malformed] }, "Renamed"),
            $"Both verifiers reject matching {filterType} assignments without a nonblank filter ID");
    }
}

foreach (var filterFields in new[] { "", $",\"{filterTypeField}\":\"none\",\"{filterIdField}\":null",
    $",\"{filterTypeField}\":\"unknownFutureValue\"",
    $",\"{filterTypeField}\":\"include\",\"{filterIdField}\":\"fixture-filter\"",
    $",\"{filterTypeField}\":\"exclude\",\"{filterIdField}\":\"fixture-filter\"" })
{
    var row = Assignment(devicesTarget + filterFields);
    responses[macAssignmentsPath] = responses[assignmentsPath] = Envelope(row);
    var macRead = await Mac.ReadAsync(Get, "fixture-mac");
    var windowsRead = await Windows.ReadProfileAsync(Get, "fixture-policy");
    Require(macRead.Assignments.Single().GetRawText() == row.GetRawText() &&
        windowsRead.Assignments.Single().GetRawText() == row.GetRawText() &&
        Mac.VerifyUpdate(update, mac with { Assignments = [row] }, updated with { Assignments = [row] }) &&
        Windows.VerifyProfileRename(windowsRead, renamed with { Assignments = [row] }, "Renamed"),
        "Both readers and verifiers preserve complete, unfiltered, and unknown filter rows");
}
var futureTarget = Assignment("\"@odata.type\":\"#microsoft.graph.futureAssignmentTarget\"");
responses[macAssignmentsPath] = Envelope(futureTarget);
Require((await Mac.ReadAsync(Get, "fixture-mac")).Assignments.Single().GetRawText() == futureTarget.GetRawText() &&
    Mac.VerifyUpdate(update, mac with { Assignments = [futureTarget] }, updated with { Assignments = [futureTarget] }),
    "macOS preserves a typed unknown target");
responses[macAssignmentsPath] = Parse("""{"value":[]}""");
responses[assignmentsPath] = originalWindowsAssignments;

var concurrentXml = Encoding.UTF8.GetString(mac.Payload)
    .Replace("<string>enabled</string>", "<string>disabled</string>", StringComparison.Ordinal);
responses[Mac.Profile("fixture-mac").AbsoluteUri] =
    Change(mac.Resource, "payload", Convert.ToBase64String(Encoding.UTF8.GetBytes(concurrentXml)));
var concurrent = await Mac.ReadAsync(Get, "fixture-mac");
var concurrentProjection = Mac.ProjectPolicy(concurrent.Payload);
Require(concurrentProjection.PolicyJson == originalProjection.PolicyJson &&
    concurrentProjection.PreservedPayload != originalProjection.PreservedPayload,
    "macOS projection detects a DLP-only change outside the policy");
Require(!concurrent.Payload.SequenceEqual(mac.Payload) && concurrent.DeviceControlPolicy == mac.DeviceControlPolicy &&
    !Mac.VerifyUpdate(update, concurrent, updated),
    "macOS verification rejects a stale plan after a DLP-only baseline change");
var refreshedUpdate = Mac.UpdatePolicy(concurrent, policy);
var refreshed = concurrent with
{
    Resource = Change(concurrent.Resource, "payload", refreshedUpdate.Body!.Value.GetProperty("payload").GetString())
};
Require(Mac.VerifyUpdate(refreshedUpdate, concurrent, refreshed) &&
    !Mac.VerifyUpdate(refreshedUpdate, mac, refreshed) &&
    Encoding.UTF8.GetString(refreshed.Payload).Contains("<string>disabled</string>", StringComparison.Ordinal),
    "macOS verification accepts the refreshed plan and preserves the newer DLP setting");
