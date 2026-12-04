using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeviceControl.Graph;
using DeviceControl.Intune;
using DeviceControl.Intune.Adapters;
using DeviceControl.Intune.Bridge;
using Mac = DeviceControl.Intune.Adapters.MacCustomConfigurationAdapter;
using Windows = DeviceControl.Intune.Adapters.WindowsDeviceControlAdapter;

var tenant = new TenantScope("fixture-tenant");
var otherTenant = new TenantScope("other-tenant");
var transport = new FixtureGraph(tenant);
var bridge = new IntuneBridge(tenant, transport.GetAsync);
var journal = new FixtureJournal();
var macWriter = new FixtureMacWriter(bridge, transport);
var orchestrator = new IntuneWriteOrchestrator(bridge, macWriter, journal);
var ct = CancellationToken.None;

const string groupId = "group";
const string macId = "mac";
var macEndpoint = Mac.Profile(macId);
var macAssignments = Mac.Assignments(macId).Endpoint;
var groupEndpoint = Windows.Group(groupId);
var references = Windows.References(groupId).Endpoint;
var profileEndpoint = Windows.Profile("p1");
var profileAssignments = Windows.ProfileAssignments("p1").Endpoint;
var profileSettings = Windows.ProfileSettings("p1").Endpoint;
var next = new Uri(references + "?%24skiptoken=fixture");
var group = FixtureGraph.Json("""
    {"id":"group","displayName":"Reusable group","roleScopeTagIds":["t2","t1"],
     "settingDefinitionId":"fixture-definition","referencingConfigurationPolicyCount":2,
     "settingInstance":{"@odata.type":"#microsoft.graph.deviceManagementConfigurationGroupSettingCollectionInstance",
                        "settingDefinitionId":"fixture-definition","groupSettingCollectionValue":[]}}
    """);
transport[groupEndpoint] = group;
transport[references] = FixtureGraph.Json($$"""{"value":[{"id":"p1"}],"@odata.nextLink":"{{next}}"}""");
transport[next] = FixtureGraph.Json("""{"value":[{"id":"p2"}]}""");
transport[profileEndpoint] = FixtureGraph.Json("""
    {"id":"p1","name":"Device Control","platforms":"windows10","templateReference":{"templateId":"fixture-template"},
     "settingCount":1,"roleScopeTagIds":["t2","t1"],"metadata":{"z":1,"a":{"z":2,"a":3}}}
    """);
transport[profileSettings] = FixtureGraph.Json("""
    {"value":[{"id":"s","settingInstance":{"@odata.type":"#microsoft.graph.deviceManagementConfigurationGroupSettingCollectionInstance",
        "settingDefinitionId":"fixture-reference-definition","groupSettingCollectionValue":[],
        "fixtureSlot":"slot","fixtureGroup":"group"}}]}
    """);
transport[Windows.Profile("p2")] = FixtureGraph.Json("""
    {"id":"p2","name":"Other template","platforms":"windows10","settingCount":1,"roleScopeTagIds":[]}
    """);
transport[Windows.ProfileSettings("p2").Endpoint] = transport[profileSettings];
var assignments = FixtureGraph.Json("""
    {"value":[{"id":"b","target":{"@odata.type":"#microsoft.graph.groupAssignmentTarget","groupId":"target",
     "deviceAndAppManagementAssignmentFilterId":"filter","deviceAndAppManagementAssignmentFilterType":"exclude"}},
     {"id":"A","target":{"@odata.type":"#microsoft.graph.allDevicesAssignmentTarget"}}]}
    """);
transport[profileAssignments] = assignments;
transport[Windows.ProfileAssignments("p2").Endpoint] = FixtureGraph.Json("""{"value":[]}""");

var impact = await bridge.ImportImpactAsync(tenant, groupId);
Check(impact.Tenant == tenant && impact.Data.ReferencingProfiles.Count == 2 &&
    impact.Data.ReferencingProfiles[0].Assignments.Count == 2 && transport.Reads.Contains(next),
    "typed Windows impact follows all pages and includes other templates and configured assignments");
Check((await bridge.ImportWindowsProfileAsync(tenant, "p1", "fixture-template")).Tenant == tenant &&
    (await bridge.ImportWindowsGroupAsync(tenant, groupId, "fixture-definition")).Tenant == tenant,
    "typed Windows imports use confirmed catalog identities");
await Reject<InvalidDataException>(() => bridge.ImportWindowsProfileAsync(tenant, "p2", "fixture-template"),
    "Windows import rejects a different template");
var readCount = transport.Reads.Count;
await Reject<InvalidOperationException>(() => bridge.ImportMacAsync(otherTenant, macId),
    "tenant mismatch fails before transport");
Check(transport.Reads.Count == readCount, "tenant mismatch made zero reads");

var groupRequest = new ChangeRequest(tenant, new(ResourceKind.WindowsReusableGroup, groupId),
    WriteMode.InPlace, [new("settingInstance", """{"fixture":"preview"}""")]);
await Reject<InvalidDataException>(() => bridge.PreviewAsync(groupRequest, journal),
    "reverse relationship does not stand in for unknown reference slots");
var mapped = new IntuneBridge(tenant, transport.GetAsync, FixtureSlots);
var groupPreview = await mapped.PreviewAsync(groupRequest, journal);
var profile = groupPreview.SafetyPreview.ImpactedResources[0];
Check(groupPreview.SafetyPreview.ImpactedResources.Length == 2 &&
    profile.Assignments.Keys.SequenceEqual(new[] { "A", "b" }) &&
    profile.Assignments["b"].Contains("\"filter\"", StringComparison.Ordinal) &&
    profile.ScopeTags.SequenceEqual(new[] { "t1", "t2" }) &&
    profile.ReusableReferences["slot"] == groupId &&
    profile.Metadata["metadata"] == """{"a":{"a":3,"z":2},"z":1}""",
    "authoritative fixture slots yield ordinal complete Windows impact and preserve unknown metadata");

var cloneRequest = groupRequest with
{
    Mode = WriteMode.CloneForProfile, ProfileId = "p1", ReferenceSlot = "slot", CloneName = "Synthetic clone"
};
var clonePreview = await mapped.PreviewAsync(cloneRequest, journal);
Check(clonePreview.SafetyPreview.Clone is not null && clonePreview.SafetyPreview.ImpactedResources.Length == 1 &&
    clonePreview.WriteUnavailableReason.Contains("correlation", StringComparison.Ordinal),
    "clone preview exposes its missing create correlation");
Check(clonePreview.SafetyPreview.Before.Metadata["referencingConfigurationPolicyCount"] == "2" &&
    !clonePreview.SafetyPreview.Clone!.Metadata.ContainsKey("referencingConfigurationPolicyCount"),
    "clone preview keeps the declared count on the source snapshot only");
var cloneIntent = Guid.NewGuid();
var cloneOrchestrator = new IntuneWriteOrchestrator(mapped, macWriter, journal);
Check((await cloneOrchestrator.ApplyAsync(clonePreview.SafetyPreview, cloneIntent)).Status == ApplyStatus.Stopped,
    "Windows clone apply fails closed before mutation");
await Reject<NotSupportedException>(() => cloneOrchestrator.ReconcileCloneAsync(tenant, cloneIntent),
    "recovery rejects unavailable authoritative correlation");
await Reject<InvalidOperationException>(() => mapped.PreviewAsync(cloneRequest with { ReferenceSlot = "unknown" }, journal),
    "clone rejects a slot missing from the authoritative map");

transport[groupEndpoint] = FixtureGraph.Change(group, "referencingConfigurationPolicyCount", 3);
await Reject<InvalidDataException>(() => bridge.ImportImpactAsync(tenant, groupId),
    "impact rejects partial reference pagination");
transport[groupEndpoint] = FixtureGraph.Change(group, "roleScopeTagIds", null);
await Reject<InvalidDataException>(() => mapped.PreviewAsync(groupRequest, journal), "unknown group tags fail closed");
transport[groupEndpoint] = group;
transport[profileAssignments] = FixtureGraph.Json("""{"value":[{"id":"b","target":{}}]}""");
await Reject<InvalidDataException>(() => mapped.ReadProfileAsync(tenant, "p1", ct), "assignment target type is required");
transport[profileAssignments] = assignments;
var goodSettings = transport[profileSettings];
transport[profileSettings] = FixtureGraph.Json("""{"value":[{"id":"s"}]}""");
await Reject<InvalidDataException>(() => mapped.ReadProfileAsync(tenant, "p1", ct), "setting instance is required");
transport[profileSettings] = goodSettings;

var payload = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "device-control.mobileconfig"));
var macCreate = Mac.Create("Synthetic Mac", "", "Fixture policy", "fixture.mobileconfig", payload);
var original = FixtureGraph.Change(macCreate.Body!.Value, "id", macId);
var macRows = JsonNode.Parse(assignments.GetRawText())!.AsObject();
macRows["value"]!.AsArray().Add(JsonNode.Parse("""
    {"id":"excluded","target":{"@odata.type":"microsoft.graph.exclusionGroupAssignmentTarget","groupId":"excluded-group",
     "deviceAndAppManagementAssignmentFilterId":"exclusion-filter","deviceAndAppManagementAssignmentFilterType":"include"}}
    """));
var validMacAssignments = JsonSerializer.SerializeToElement(macRows);
transport[macAssignments] = validMacAssignments;
transport[macEndpoint] = original;
Check((await bridge.ImportMacAsync(tenant, macId)).Data.Payload.SequenceEqual(payload),
    "typed macOS import retains payload bytes when scope tags are unavailable");

var request = new ChangeRequest(tenant, new(ResourceKind.MacCustomConfig, macId), WriteMode.InPlace,
    [new(IntuneBridge.MacPolicyKey, """{ "rules": [], "groups": [], "extra": { "b": 2, "a": 1 } }""")]);
await Reject<InvalidDataException>(() => bridge.PreviewAsync(request, journal), "unknown macOS tags block safety preview");
original = FixtureGraph.Change(original, "roleScopeTagIds", new JsonArray("t2", "t1"));
transport[macEndpoint] = original;
await Reject<NotSupportedException>(() => bridge.PreviewAsync(request with { Edits = [new("unknown", "{}")] }, journal),
    "unknown macOS edit key is rejected");
await Reject<NotSupportedException>(() => bridge.PreviewAsync(request with { Edits = [new(IntuneBridge.MacPolicyKey, null)] }, journal),
    "macOS policy removal is rejected");
await Reject<InvalidDataException>(() => bridge.PreviewAsync(request with
    { Edits = [new(IntuneBridge.MacPolicyKey, """{"a":1,"a":2}""")] }, journal), "ambiguous JSON is rejected");

var invalidGroupIds = new (string Description, string Property)[]
{
    ("missing groupId", ""),
    ("null groupId", ",\"groupId\":null"),
    ("numeric groupId", ",\"groupId\":42"),
    ("empty groupId", ",\"groupId\":\"\""),
    ("blank groupId", ",\"groupId\":\"  \"")
};
foreach (var type in new[] { "groupAssignmentTarget", "exclusionGroupAssignmentTarget" })
foreach (var prefix in new[] { "", "#" })
foreach (var (description, property) in invalidGroupIds)
{
    var targetType = $"{prefix}microsoft.graph.{type}";
    transport[macAssignments] = FixtureGraph.Json($$$"""
        {"value":[{"id":"invalid","target":{"@odata.type":"{{{targetType}}}"{{{property}}}
        }}]}
        """);
    await Reject<InvalidDataException>(() => bridge.PreviewAsync(request, journal),
        $"macOS preview rejects {targetType} with {description}");
}
Check(transport.Patches == 0, "invalid macOS group targets block preview before PATCH");
transport[macAssignments] = validMacAssignments;

transport[macEndpoint] = FixtureGraph.Change(original, "@odata.etag", "fixture-etag");
var conditional = await bridge.PreviewAsync(request, journal);
Check(conditional.WriteUnavailableReason.Contains("Conditional", StringComparison.Ordinal) &&
    (await orchestrator.ApplyAsync(conditional.SafetyPreview, Guid.NewGuid())).Status == ApplyStatus.Stopped &&
    transport.Patches == 0, "observed version blocks conditional apply before PATCH");

transport[macEndpoint] = original;
var preview = await bridge.PreviewAsync(request, journal);
Check(preview.SafetyPreview.Diff.Single().After == """{"extra":{"a":1,"b":2},"groups":[],"rules":[]}""" &&
    preview.WriteUnavailableReason.Contains("disabled", StringComparison.Ordinal) && transport.Patches == 0,
    "macOS safety preview canonicalizes the policy and makes live write status visible");

var direct = new IntuneWriteOrchestrator(bridge, bridge, journal);
Check((await direct.ApplyAsync(preview.SafetyPreview, Guid.NewGuid())).Status == ApplyStatus.Stopped &&
    transport.Patches == 0, "normal composition has no mutation path");

transport[macAssignments] = FixtureGraph.Json("""{"value":[]}""");
Check((await orchestrator.ApplyAsync(preview.SafetyPreview, Guid.NewGuid())).Status == ApplyStatus.Drift &&
    transport.Patches == 0, "pre-apply assignment drift blocks mutation");
transport[macAssignments] = JsonSerializer.SerializeToElement(new
{
    value = validMacAssignments.GetProperty("value").EnumerateArray().Reverse().ToArray()
});
transport[macEndpoint] = FixtureGraph.Change(original, "roleScopeTagIds", new JsonArray("t1", "t2"));
Check((await orchestrator.ApplyAsync(preview.SafetyPreview, Guid.NewGuid())).Status == ApplyStatus.Verified &&
    transport.Patches == 1 && macWriter.LastPlanVerified, "fake PATCH verifies payload and preserved state despite row and tag reordering");

var updated = await bridge.ReadCustomConfigAsync(tenant, macId, ct);
Check(updated.Assignments.Keys.SequenceEqual(new[] { "A", "b", "excluded" }) &&
    updated.Assignments["b"] == """
        {"id":"b","target":{"@odata.type":"#microsoft.graph.groupAssignmentTarget","deviceAndAppManagementAssignmentFilterId":"filter","deviceAndAppManagementAssignmentFilterType":"exclude","groupId":"target"}}
        """ &&
    updated.Assignments["excluded"] == """
        {"id":"excluded","target":{"@odata.type":"microsoft.graph.exclusionGroupAssignmentTarget","deviceAndAppManagementAssignmentFilterId":"exclusion-filter","deviceAndAppManagementAssignmentFilterType":"include","groupId":"excluded-group"}}
        """ &&
    updated.ScopeTags.SetEquals(new[] { "t1", "t2" }) &&
    updated.Assignments.SequenceEqual(preview.SafetyPreview.Before.Assignments) &&
    updated.ScopeTags.SetEquals(preview.SafetyPreview.Before.ScopeTags) &&
    updated.Metadata.SequenceEqual(preview.SafetyPreview.Before.Metadata),
    "assigned macOS profile preserves complete assignment rows, filter, scope tags and metadata");

var noChange = await bridge.PreviewAsync(request, journal);
Check((await orchestrator.ApplyAsync(noChange.SafetyPreview, Guid.NewGuid())).Status == ApplyStatus.NoChanges &&
    transport.Patches == 1, "equivalent JSON is a no-op");

transport[macEndpoint] = original;
transport.OnNextPatch = () => transport[macEndpoint] = FixtureGraph.Change(original, "payload",
    Convert.ToBase64String(payload.Append((byte)'\n').ToArray()));
Check((await orchestrator.ApplyAsync(preview.SafetyPreview, Guid.NewGuid())).Status == ApplyStatus.Stopped &&
    transport.Patches == 1, "fake PATCH refuses an exact source payload mismatch");

transport[macEndpoint] = original;
transport.OnNextPatch = () => transport[macAssignments] = FixtureGraph.Json("""{"value":[]}""");
Check((await orchestrator.ApplyAsync(preview.SafetyPreview, Guid.NewGuid())).Status == ApplyStatus.Stopped &&
    transport.Patches == 2 && !macWriter.LastPlanVerified, "read-back detects assignment drift during fake PATCH");

transport[macEndpoint] = original;
transport[macAssignments] = validMacAssignments;
transport.LoseNextReply = true;
var uncertain = Guid.NewGuid();
Check((await orchestrator.ApplyAsync(preview.SafetyPreview, uncertain)).Status == ApplyStatus.Stopped &&
    transport.Patches == 3, "lost PATCH response stops and leaves the operation recorded");
var restarted = new IntuneWriteOrchestrator(bridge, macWriter, journal);
var snapshot = await journal.ReadAsync(uncertain, ct);
var observed = await bridge.ReadCustomConfigAsync(tenant, macId, ct);
Check(snapshot?.Before.Tenant == tenant && snapshot.Before.Assignments.SequenceEqual(observed.Assignments) &&
    snapshot.Before.ScopeTags.SetEquals(observed.ScopeTags) && snapshot.Before.Metadata.SequenceEqual(observed.Metadata) &&
    observed.Settings[IntuneBridge.MacPolicyKey] == preview.SafetyPreview.Diff.Single().After &&
    (await restarted.ApplyAsync(preview.SafetyPreview, uncertain)).Status == ApplyStatus.AlreadyRecorded &&
    transport.Patches == 3, "read-only inspection and repeat operation ID never replay the uncertain PATCH");

var graphTenant = Guid.Parse("6d5d0d74-682d-4f81-98f0-9f158bdce631");
var scope = new TenantScope(graphTenant.ToString("D"));
var typed = new FixtureDelegatedGraph(graphTenant)
{
    [GraphOperation.ReadWindowsReusableGroup, groupId] = group,
    [GraphOperation.ListReferencingProfiles, groupId] = FixtureGraph.Json("""{"value":[{"id":"p1"},{"id":"p2"}]}"""),
    [GraphOperation.ReadWindowsProfile, "p1"] = transport[profileEndpoint],
    [GraphOperation.ReadWindowsProfile, "p2"] = transport[Windows.Profile("p2")],
    [GraphOperation.ReadWindowsProfileSettings, "p1"] = transport[profileSettings],
    [GraphOperation.ReadWindowsProfileSettings, "p2"] = transport[Windows.ProfileSettings("p2").Endpoint],
    [GraphOperation.ReadWindowsProfileAssignments, "p1"] = assignments,
    [GraphOperation.ReadWindowsProfileAssignments, "p2"] = transport[Windows.ProfileAssignments("p2").Endpoint],
    [GraphOperation.ReadMacCustomConfiguration, macId] = original,
    [GraphOperation.ReadMacCustomConfigurationAssignments, macId] = validMacAssignments
};
var reader = new DelegatedIntuneReader(scope, typed);
var delegatedBridge = new IntuneBridge(scope, reader.GetAsync);
var bundledBridge = IntuneBridge.WithDelegatedReads(scope, typed, FixtureSlots);
var completeBundle = JsonSerializer.SerializeToElement(new
{
    profile = transport[profileEndpoint],
    settings = transport[profileSettings],
    assignments
});
typed[GraphOperation.ReadWindowsProfileBundle, "p1"] = completeBundle;
var profileRequest = new ChangeRequest(scope, new(ResourceKind.WindowsProfile, "p1"),
    WriteMode.InPlace, [new("s", """{"fixture":"preview"}""")]);
var readsBeforeBundle = typed.Reads;
var bundledPreview = await bundledBridge.PreviewAsync(profileRequest, journal, ct);
Check(typed.Reads == readsBeforeBundle + 1 &&
    bundledPreview.SafetyPreview.ImpactedResources.Single().Assignments.Count == 2,
    "Windows profile preview uses one typed bundle and includes complete assignments in impact");
Check((await bundledBridge.ImportWindowsProfileAsync(scope, "p1", "fixture-template", ct)).Data.Settings.Count == 1,
    "Windows profile import uses the bundled settings and checks the template");
await Reject<InvalidOperationException>(() => bundledBridge.PreviewAsync(profileRequest with { Tenant = otherTenant }, journal, ct),
    "bundled preview rejects a different tenant");
await Reject<OperationCanceledException>(() => bundledBridge.PreviewAsync(profileRequest, journal, new CancellationToken(true)),
    "bundled preview preserves cancellation before transport");
Check(typed.Reads == readsBeforeBundle + 2, "rejected bundled previews made zero transport calls");
typed[GraphOperation.ReadWindowsProfileBundle, "p1"] = FixtureGraph.Change(completeBundle, "assignments", null);
await Reject<InvalidDataException>(() => bundledBridge.PreviewAsync(profileRequest, journal, ct),
    "bundled preview rejects incomplete Graph data without falling back to one-shot reads");
Check(typed.Reads == readsBeforeBundle + 3, "incomplete bundle issued no fallback reads");
var delegatedImpact = (await delegatedBridge.ImportImpactAsync(scope, groupId)).Data;
Check(delegatedImpact.ReferencingProfiles.Count == 2 &&
    delegatedImpact.ReferencingProfiles[0].Resource.GetProperty("metadata").GetRawText() ==
        transport[profileEndpoint].GetProperty("metadata").GetRawText() &&
    delegatedImpact.ReferencingProfiles[0].Settings[0].GetRawText() ==
        transport[profileSettings].GetProperty("value")[0].GetRawText() &&
    delegatedImpact.ReferencingProfiles[0].Assignments[0].GetRawText() ==
        assignments.GetProperty("value")[0].GetRawText(),
    "delegated Windows impact consumes the complete helper envelope and retains opaque fields");
Check((await delegatedBridge.ImportMacAsync(scope, macId)).Data.Payload.SequenceEqual(payload),
    "delegated macOS read retains the source payload bytes");
var delegatedMac = await delegatedBridge.ReadCustomConfigAsync(scope, macId, ct);
Check(delegatedMac.ScopeTags.SetEquals(["t1", "t2"]) &&
    delegatedMac.Settings[IntuneBridge.MacPolicyKey] == """{"groups":[],"rules":[]}""" &&
    delegatedMac.Assignments["excluded"].Contains("exclusion-filter", StringComparison.Ordinal),
    "delegated macOS state projects the policy, scope tags and filtered exclusion assignments");

const string privateMarker = "SyntheticPrivateTenantElement";
typed[GraphOperation.ReadMacCustomConfiguration, macId] = FixtureGraph.Change(original, "payload",
    Convert.ToBase64String(Encoding.UTF8.GetBytes($"<plist><{privateMarker}></plist>")));
await Reject<InvalidDataException>(() => delegatedBridge.ReadCustomConfigAsync(scope, macId, ct),
    "delegated macOS state reports malformed XML without exposing the private element name",
    error => error.Message == "Malformed macOS configuration XML." && error.InnerException is null &&
        !error.ToString().Contains(privateMarker, StringComparison.Ordinal));

typed[GraphOperation.ReadMacCustomConfiguration, macId] = FixtureGraph.Change(original, "payload",
    Convert.ToBase64String("<plist><dict /></plist>"u8.ToArray()));
await Reject<InvalidDataException>(() => delegatedBridge.ReadCustomConfigAsync(scope, macId, ct),
    "delegated macOS state preserves plist validation errors",
    error => error.Message == "Expected an XML configuration plist.");
typed[GraphOperation.ReadMacCustomConfiguration, macId] = original;

var typedReads = typed.Reads;
await Reject<InvalidOperationException>(() => reader.GetAsync(otherTenant, macEndpoint, ct),
    "delegated reader rejects tenant mismatch before transport");
await Reject<ArgumentException>(() => Task.FromResult(new DelegatedIntuneReader(tenant, typed)),
    "delegated reader requires an explicit tenant GUID");
await Reject<OperationCanceledException>(
    () => delegatedBridge.ReadCustomConfigAsync(scope, macId, new CancellationToken(true)),
    "delegated macOS read preserves cancellation before transport");
foreach (var endpoint in new[]
{
    next, Windows.Definitions.Endpoint, Windows.Profile("p.1"), new Uri(profileEndpoint + "#"),
    new Uri(profileEndpoint + "/"), new Uri(profileEndpoint.AbsoluteUri.Replace("/p1", "/./p1")),
    new Uri(profileEndpoint.AbsoluteUri.Replace("/p1", "/%701")),
    new Uri(profileEndpoint.AbsoluteUri.Replace("graph.microsoft.com", "graph.microsoft.com:443")),
    new Uri(profileEndpoint.AbsoluteUri.Replace("graph.microsoft.com", "graph.microsoft.com.example")),
    new Uri(profileEndpoint.AbsoluteUri.Replace("graph.microsoft.com", "user@graph.microsoft.com"))
})
    await Reject<ArgumentException>(() => reader.GetAsync(scope, endpoint, ct), "delegated reader rejects an unlisted URI");

await Reject<NotSupportedException>(() => delegatedBridge.UpdateCustomConfigSettingsAsync(scope, macId, [], null, ct),
    "delegated bridge still blocks macOS updates");
await Reject<NotSupportedException>(() => delegatedBridge.UpdateReusableGroupSettingsAsync(scope, groupId, [], null, ct),
    "delegated bridge still blocks Windows updates");
Check(typed.Reads == typedReads, "rejected delegated operations made zero transport calls");

typed[GraphOperation.ListReferencingProfiles, groupId] = transport[references];
await Reject<InvalidDataException>(() => delegatedBridge.ImportImpactAsync(scope, groupId),
    "delegated reader rejects an unconsumed continuation");
typed[GraphOperation.ListReferencingProfiles, groupId] = FixtureGraph.Json("""{"value":[{"id":"p1"}]}""");
await Reject<InvalidDataException>(() => delegatedBridge.ImportImpactAsync(scope, groupId),
    "delegated impact verifies the relationship count after helper pagination");
typed[GraphOperation.ReadMacCustomConfigurationAssignments, macId] = FixtureGraph.Json("""{"value":null}""");
await Reject<InvalidDataException>(() => delegatedBridge.ImportMacAsync(scope, macId),
    "delegated reader requires a collection envelope with rows");

foreach (var section in new[] { "profile", "settings", "assignments" })
{
    var alternative = FixtureGraph.Change(completeBundle.GetProperty(section), "fixtureMetadata", "duplicate");
    var duplicate = JsonSerializer.Serialize(section) + ":" + alternative.GetRawText();
    foreach (var bundle in new[]
    {
        "{" + duplicate + "," + completeBundle.GetRawText()[1..],
        completeBundle.GetRawText()[..^1] + "," + duplicate + "}"
    })
    {
        typed[GraphOperation.ReadWindowsProfileBundle, "p1"] = FixtureGraph.Json(bundle);
        var reads = typed.Reads;
        await Reject<InvalidDataException>(() => reader.ReadWindowsProfileAsync(scope, "p1", ct),
            $"Delegated bundle rejects duplicate {section} before adapter replay");
        Check(typed.Reads == reads + 1, "Duplicate bundle sections issue no fallback reads");
    }
}

foreach (var collection in new[]
{
    """{"value":[{"id":"fixture"}],"value":[]}""",
    """{"value":[],"value":[{"id":"fixture"}]}"""
})
{
    typed[GraphOperation.ReadMacCustomConfigurationAssignments, macId] = FixtureGraph.Json(collection);
    await Reject<InvalidDataException>(() => reader.GetAsync(scope, macAssignments, ct),
        "Delegated reader rejects duplicate collection fields before returning the envelope");
}

foreach (var assignment in new[]
{
    """{"id":"id-only","target":{"id":"target-only"}}""",
    """{"id":"no-group","target":{"@odata.type":"#microsoft.graph.groupAssignmentTarget"}}""",
    """{"id":"no-filter","target":{"@odata.type":"#microsoft.graph.allDevicesAssignmentTarget","deviceAndAppManagementAssignmentFilterType":"exclude"}}"""
})
{
    var envelope = FixtureGraph.Json("{\"value\":[" + assignment + "]}");
    typed[GraphOperation.ReadMacCustomConfigurationAssignments, macId] = envelope;
    await Reject<InvalidDataException>(() => delegatedBridge.ImportMacAsync(scope, macId),
        "Delegated macOS raw import rejects incomplete assignment rows");
}
var incompleteFilter = JsonNode.Parse("""
    {"value":[{"id":"no-filter","target":{"@odata.type":"#microsoft.graph.allDevicesAssignmentTarget",
    "deviceAndAppManagementAssignmentFilterType":"include","deviceAndAppManagementAssignmentFilterId":" "}}]}
    """);
typed[GraphOperation.ReadWindowsProfileBundle, "p1"] = FixtureGraph.Change(completeBundle, "assignments", incompleteFilter);
await Reject<InvalidDataException>(() => bundledBridge.ImportWindowsProfileAsync(scope, "p1", "fixture-template", ct),
    "Delegated Windows import rejects an include filter with a blank ID");

static ImmutableSortedDictionary<string, string>? FixtureSlots(WindowsProfile profile)
{
    var slots = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
    foreach (var row in profile.Settings)
    {
        if (!row.TryGetProperty("settingInstance", out var instance) ||
            !instance.TryGetProperty("fixtureSlot", out var slot) ||
            !instance.TryGetProperty("fixtureGroup", out var group))
            return null;
        slots.Add(slot.GetString()!, group.GetString()!);
    }
    return slots.ToImmutable();
}

static void Check(bool passed, string name)
{
    if (!passed)
        throw new Exception($"Fixture failed: {name}");
    Console.WriteLine($"PASS {name}");
}

static async Task Reject<TException>(Func<Task> operation, string name, Func<TException, bool>? verify = null)
    where TException : Exception
{
    try { await operation(); }
    catch (TException error) { Check(verify?.Invoke(error) ?? true, name); return; }
    Check(false, name);
}
