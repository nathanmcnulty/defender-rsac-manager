using System.Collections.Immutable;
using System.Text.Json;
using DeviceControl.Graph;
using DeviceControl.Intune.Adapters;
using Mac = DeviceControl.Intune.Adapters.MacCustomConfigurationAdapter;
using Windows = DeviceControl.Intune.Adapters.WindowsDeviceControlAdapter;

namespace DeviceControl.Intune.Bridge;

/// <summary>The reader must issue requests only within the supplied tenant's verified context.</summary>
public delegate Task<JsonElement> TenantGraphGet(TenantScope tenant, Uri endpoint, CancellationToken ct);

/// <summary>Return every proven slot, an empty map for proven absence, or null for an unknown shape.</summary>
public delegate ImmutableSortedDictionary<string, string>? ReferenceSlotReader(WindowsProfile profile);

public sealed record TenantImport<T>(TenantScope Tenant, T Data);
public sealed record BridgePreview(WritePreview SafetyPreview, string WriteUnavailableReason);

public sealed class IntuneBridge : IWindowsIntuneAdapter, IMacIntuneAdapter
{
    public const string MacPolicyKey = "deviceControl.policy";
    private const string GraphWritesDisabled = "Graph writes are disabled pending transport and read-back evidence.";
    private const string UnknownCreate = "Authoritative reusable-group create correlation is unavailable.";
    private readonly TenantScope tenant;
    private readonly TenantGraphGet get;
    private readonly ReferenceSlotReader? slots;
    private readonly DelegatedIntuneReader? delegatedReader;

    public static IntuneBridge WithDelegatedReads(TenantScope tenant, IGraphTransport transport,
        ReferenceSlotReader? slots = null) => new(tenant, new DelegatedIntuneReader(tenant, transport), slots);

    private IntuneBridge(TenantScope tenant, DelegatedIntuneReader reader, ReferenceSlotReader? slots)
        : this(tenant, reader.GetAsync, slots) => delegatedReader = reader;

    public IntuneBridge(TenantScope tenant, TenantGraphGet get, ReferenceSlotReader? slots = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant?.TenantId);
        ArgumentNullException.ThrowIfNull(get);
        this.tenant = tenant;
        this.get = get;
        this.slots = slots;
    }

    public async Task<TenantImport<WindowsProfile>> ImportWindowsProfileAsync(TenantScope scope, string id,
        string confirmedTemplateId, CancellationToken ct = default)
    {
        var profile = await ReadWindowsProfileAsync(scope, id, ct);
        if (!Windows.MatchesProfileTemplate(profile.Resource, confirmedTemplateId))
            throw new InvalidDataException("Profile does not match the confirmed Device Control template.");
        return new(tenant, profile);
    }

    public async Task<TenantImport<JsonElement>> ImportWindowsGroupAsync(TenantScope scope, string id,
        string confirmedDefinitionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmedDefinitionId);
        var group = await Windows.ReadGroupAsync(Bind(scope), id, ct);
        if (StateProjection.Text(group, "settingDefinitionId") != confirmedDefinitionId ||
            StateProjection.Text(group.GetProperty("settingInstance"), "settingDefinitionId") != confirmedDefinitionId)
            throw new InvalidDataException("Group does not match the confirmed Device Control definition.");
        return new(tenant, group);
    }

    public async Task<TenantImport<WindowsGroupImpact>> ImportImpactAsync(TenantScope scope, string id,
        CancellationToken ct = default) =>
        new(tenant, await Windows.ReadImpactAsync(Bind(scope), id, ct));

    public async Task<TenantImport<MacCustomConfiguration>> ImportMacAsync(TenantScope scope, string id,
        CancellationToken ct = default)
    {
        var profile = await Mac.ReadAsync(Bind(scope), id, ct);
        _ = StateProjection.Policy(profile.DeviceControlPolicy);
        return new(tenant, profile);
    }

    public async Task<ResourceState> ReadProfileAsync(TenantScope scope, string id, CancellationToken ct) =>
        StateProjection.Profile(tenant, await ReadWindowsProfileAsync(scope, id, ct), slots);

    private Task<WindowsProfile> ReadWindowsProfileAsync(TenantScope scope, string id, CancellationToken ct) =>
        delegatedReader?.ReadWindowsProfileAsync(scope, id, ct) ?? Windows.ReadProfileAsync(Bind(scope), id, ct);

    public async Task<ResourceState> ReadReusableGroupAsync(TenantScope scope, string id, CancellationToken ct) =>
        StateProjection.Group(tenant, await Windows.ReadGroupAsync(Bind(scope), id, ct));

    public async Task<IReadOnlyList<ResourceState>> ReadReferencingProfilesAsync(TenantScope scope, string groupId,
        CancellationToken ct)
    {
        var impact = await ImportImpactAsync(scope, groupId, ct);
        _ = StateProjection.Group(tenant, impact.Data.Group);
        return impact.Data.ReferencingProfiles.Select(profile => StateProjection.Profile(tenant, profile, slots))
            .OrderBy(profile => profile.Key.Id, StringComparer.Ordinal).ToArray();
    }

    public async Task<ResourceState> ReadCustomConfigAsync(TenantScope scope, string id, CancellationToken ct) =>
        StateProjection.Mac(tenant, (await ImportMacAsync(scope, id, ct)).Data);

    public async Task<BridgePreview> PreviewAsync(ChangeRequest request, IOperationJournal journal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(journal);
        if (request.Target?.Kind == ResourceKind.MacCustomConfig && !request.Edits.IsDefault)
        {
            var edits = request.Edits.Select(edit =>
                new SettingEdit(MacPolicyKey, StateProjection.Policy(RequireMacEdit(edit))));
            request = request with { Edits = edits.ToImmutableArray() };
        }

        var preview = await new IntuneWriteOrchestrator(this, this, journal).PreviewAsync(request, ct);
        var reason = (preview.Request.Mode, preview.Before.Key.Kind) switch
        {
            (WriteMode.CloneForProfile, _) => UnknownCreate,
            _ when preview.Before.Version is not null => "Conditional Graph writes have no confirmed semantics.",
            (_, ResourceKind.WindowsProfile) => Windows.UpdateProfileSettings().Reason!,
            (_, ResourceKind.WindowsReusableGroup) => Windows.UpdateGroupSettings().Reason!,
            _ => GraphWritesDisabled
        };
        return new(preview, reason);
    }

    public Task UpdateProfileSettingsAsync(TenantScope scope, string id, ImmutableArray<SettingEdit> edits,
        string? version, CancellationToken ct) => throw Unavailable(scope, version, Windows.UpdateProfileSettings().Reason);

    public Task UpdateReusableGroupSettingsAsync(TenantScope scope, string id, ImmutableArray<SettingEdit> edits,
        string? version, CancellationToken ct) => throw Unavailable(scope, version, Windows.UpdateGroupSettings().Reason);

    public Task UpdateCustomConfigSettingsAsync(TenantScope scope, string id, ImmutableArray<SettingEdit> edits,
        string? version, CancellationToken ct) => throw Unavailable(scope, version);

    public Task<string> CreateReusableGroupAsync(TenantScope scope, Guid operationId, CloneSpec clone,
        CancellationToken ct) => throw Unavailable(scope, reason: UnknownCreate);

    public Task<IReadOnlyList<ResourceState>> FindCreatedGroupsAsync(TenantScope scope, Guid operationId,
        CancellationToken ct) => throw Unavailable(scope, reason: UnknownCreate);

    public Task ReplaceReusableReferenceAsync(TenantScope scope, string profileId, string slot,
        string expectedGroupId, string newGroupId, string? version, CancellationToken ct) =>
        throw Unavailable(scope, version, "Graph reusable-reference replacement semantics are unconfirmed.");

    private GraphGet Bind(TenantScope scope)
    {
        if (scope != tenant)
            throw new InvalidOperationException("The requested tenant does not match the reader binding.");
        return (endpoint, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return get(tenant, endpoint, ct);
        };
    }

    private NotSupportedException Unavailable(TenantScope scope, string? version = null, string? reason = null)
    {
        _ = Bind(scope);
        return new(version is not null ? "Conditional Graph writes have no confirmed semantics."
            : reason ?? GraphWritesDisabled);
    }

    private static string RequireMacEdit(SettingEdit? edit) =>
        edit is { Key: MacPolicyKey, Value: { } policy } ? policy
            : throw new NotSupportedException("Only replacement of the selected macOS Device Control policy is supported.");
}
