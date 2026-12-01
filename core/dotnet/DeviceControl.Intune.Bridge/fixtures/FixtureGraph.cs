using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeviceControl.Graph;
using DeviceControl.Intune;
using DeviceControl.Intune.Adapters;
using DeviceControl.Intune.Bridge;
using Mac = DeviceControl.Intune.Adapters.MacCustomConfigurationAdapter;

internal sealed class FixtureGraph(TenantScope tenant)
{
    private readonly Dictionary<Uri, JsonElement> resources = new();

    public List<Uri> Reads { get; } = new();
    public int Patches { get; private set; }
    public bool LoseNextReply { get; set; }
    public Action? OnNextPatch { get; set; }

    public JsonElement this[Uri endpoint]
    {
        get => resources[endpoint];
        set => resources[endpoint] = value;
    }

    public Task<JsonElement> GetAsync(TenantScope scope, Uri endpoint, CancellationToken ct)
    {
        RequireTenant(scope);
        ct.ThrowIfCancellationRequested();
        Reads.Add(endpoint);
        return Task.FromResult(this[endpoint]);
    }

    public void Patch(TenantScope scope, string id, MacCustomConfiguration source, WritePlan plan, CancellationToken ct)
    {
        RequireTenant(scope);
        ct.ThrowIfCancellationRequested();
        var endpoint = Mac.Profile(id);
        if (plan.Status != ContractStatus.Documented || plan.Method != "PATCH" || plan.Endpoint != endpoint ||
            plan.ReadBack != endpoint || plan.Body is not { } body || body.EnumerateObject().Count() != 2 ||
            body.GetProperty("@odata.type").GetString() != "#microsoft.graph.macOSCustomConfiguration")
            throw new InvalidDataException("Expected a narrow PATCH on the selected fixture configuration.");

        var interleaving = OnNextPatch;
        OnNextPatch = null;
        interleaving?.Invoke();
        if (!new MacCustomConfiguration(this[endpoint], []).Payload.SequenceEqual(source.Payload))
            throw new InvalidDataException("Fixture source payload was replaced before PATCH.");

        this[endpoint] = Change(this[endpoint], "payload", body.GetProperty("payload").GetString());
        Patches++;
        if (LoseNextReply)
        {
            LoseNextReply = false;
            throw new IOException("Synthetic loss after commit.");
        }
    }

    public static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    public static JsonElement Change(JsonElement before, string field, JsonNode? value)
    {
        var resource = JsonNode.Parse(before.GetRawText())!.AsObject();
        resource[field] = value;
        return JsonSerializer.SerializeToElement(resource);
    }

    private void RequireTenant(TenantScope scope)
    {
        if (tenant != scope)
            throw new InvalidOperationException("Fixture transport received a request for a different tenant.");
    }
}

internal sealed class FixtureMacWriter(IntuneBridge bridge, FixtureGraph graph) : IMacIntuneAdapter
{
    public bool LastPlanVerified { get; private set; }

    public Task<ResourceState> ReadCustomConfigAsync(TenantScope tenant, string id, CancellationToken ct) =>
        bridge.ReadCustomConfigAsync(tenant, id, ct);

    public async Task UpdateCustomConfigSettingsAsync(TenantScope tenant, string id,
        ImmutableArray<SettingEdit> edits, string? version, CancellationToken ct)
    {
        if (version is not null || edits.Length != 1 ||
            edits[0] is not { Key: IntuneBridge.MacPolicyKey, Value: { } policy })
            throw new NotSupportedException("The fixture only supports an unconditional policy replacement.");

        LastPlanVerified = false;
        var before = (await bridge.ImportMacAsync(tenant, id, ct)).Data;
        var plan = Mac.UpdatePolicy(before, policy);
        graph.Patch(tenant, id, before, plan, ct);
        var after = (await bridge.ImportMacAsync(tenant, id, ct)).Data;
        LastPlanVerified = Mac.VerifyUpdate(plan, before, after);
    }
}

internal sealed class FixtureJournal : IOperationJournal
{
    private readonly Dictionary<Guid, OperationSnapshot> operations = new();

    public Task<bool> TrySaveAsync(OperationSnapshot operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(operations.TryAdd(operation.OperationId, operation));
    }

    public Task<OperationSnapshot?> ReadAsync(Guid operationId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(operations.GetValueOrDefault(operationId));
    }
}

internal sealed class FixtureDelegatedGraph(Guid tenantId) : IGraphTransport
{
    private readonly Dictionary<(GraphOperation, string), JsonElement> responses = new();

    public int Reads { get; private set; }

    public JsonElement this[GraphOperation operation, string id]
    {
        set => responses[(operation, id)] = value;
    }

    public Task<JsonElement> SendAsync(GraphRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.TenantId != tenantId || request.ResourceId is null ||
            request.Query is not null || request.Timespan is not null)
            throw new InvalidDataException("Unexpected delegated fixture request.");

        Reads++;
        return Task.FromResult(responses[(request.Operation, request.ResourceId)]);
    }
}
