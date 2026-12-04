using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace DeviceControl.Intune.Tests;

internal sealed class FixtureTransport : IWindowsIntuneAdapter, IMacIntuneAdapter
{
    internal const string ReferenceCount = "referencingConfigurationPolicyCount";
    private readonly Dictionary<Guid, List<ResourceKey>> created = new();

    public Dictionary<ResourceKey, ResourceState> States { get; } = JsonSerializer
        .Deserialize<ResourceState[]>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tenant.json")))!
        .ToDictionary(state => state.Key);
    public List<string> Writes { get; } = [];
    public bool LoseCreateResponse { get; set; }
    public bool RejectCreate { get; set; }
    public bool RejectBinding { get; set; }
    public bool CorruptReadBack { get; set; }
    public Action? BeforeWrite { get; set; }
    public Action? AfterCreate { get; set; }
    public Action<ResourceKey>? AfterBinding { get; set; }
    public Func<string, ResourceState[], ResourceState[]>? ProjectReferences { get; set; }
    public string? LastPrecondition { get; private set; }

    public Task<ResourceState> ReadProfileAsync(TenantScope tenant, string id, CancellationToken ct) =>
        Task.FromResult(Read(tenant, new(ResourceKind.WindowsProfile, id), ct));

    public Task<ResourceState> ReadReusableGroupAsync(TenantScope tenant, string id, CancellationToken ct) =>
        Task.FromResult(Read(tenant, new(ResourceKind.WindowsReusableGroup, id), ct));

    public Task<ResourceState> ReadCustomConfigAsync(TenantScope tenant, string id, CancellationToken ct) =>
        Task.FromResult(Read(tenant, new(ResourceKind.MacCustomConfig, id), ct));

    public Task<IReadOnlyList<ResourceState>> ReadReferencingProfilesAsync(TenantScope tenant, string groupId,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var profiles = ReferencingProfiles(tenant, groupId);
        return Task.FromResult<IReadOnlyList<ResourceState>>(ProjectReferences?.Invoke(groupId, profiles) ?? profiles);
    }

    private ResourceState[] ReferencingProfiles(TenantScope tenant, string groupId) =>
        States.Values.Where(state =>
            state.Tenant == tenant && state.Key.Kind == ResourceKind.WindowsProfile &&
            state.ReusableReferences.Values.Contains(groupId, StringComparer.Ordinal)).ToArray();

    public Task UpdateProfileSettingsAsync(TenantScope tenant, string id, ImmutableArray<SettingEdit> edits,
        string? version, CancellationToken ct) => UpdateAsync(tenant, new(ResourceKind.WindowsProfile, id), edits, version, ct);

    public Task UpdateReusableGroupSettingsAsync(TenantScope tenant, string id, ImmutableArray<SettingEdit> edits,
        string? version, CancellationToken ct) => UpdateAsync(tenant, new(ResourceKind.WindowsReusableGroup, id), edits, version, ct);

    public Task UpdateCustomConfigSettingsAsync(TenantScope tenant, string id, ImmutableArray<SettingEdit> edits,
        string? version, CancellationToken ct) => UpdateAsync(tenant, new(ResourceKind.MacCustomConfig, id), edits, version, ct);

    public Task<string> CreateReusableGroupAsync(TenantScope tenant, Guid operationId, CloneSpec clone, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        BeforeWrite?.Invoke();
        Writes.Add("create");
        if (RejectCreate)
            throw new IOException("Synthetic create failure.");
        var key = new ResourceKey(ResourceKind.WindowsReusableGroup, $"clone-{operationId:N}");
        var settings = CorruptReadBack ? clone.Settings.Clear() : clone.Settings;
        States.Add(key, new(tenant, key, clone.Name, settings, ImmutableSortedDictionary<string, string>.Empty,
            clone.ScopeTags, ImmutableSortedDictionary<string, string>.Empty, clone.Metadata.Add(ReferenceCount, "0"), "clone-1"));
        created.Add(operationId, [key]);
        AfterCreate?.Invoke();
        ct.ThrowIfCancellationRequested();
        if (LoseCreateResponse)
            throw new IOException("Synthetic lost response.");
        return Task.FromResult(key.Id);
    }

    public Task<IReadOnlyList<ResourceState>> FindCreatedGroupsAsync(TenantScope tenant, Guid operationId,
        CancellationToken ct) => Task.FromResult<IReadOnlyList<ResourceState>>(
        (created.GetValueOrDefault(operationId) ?? []).Select(key => Read(tenant, key, ct)).ToArray());

    public void AddCorrelation(Guid operationId, ResourceKey key) => created[operationId].Add(key);

    public Task ReplaceReusableReferenceAsync(TenantScope tenant, string profileId, string slot,
        string expectedGroupId, string newGroupId, string? version, CancellationToken ct)
    {
        var key = new ResourceKey(ResourceKind.WindowsProfile, profileId);
        var current = BeforeMutation(tenant, key, version, "bind", ct);
        if (RejectBinding || current.ReusableReferences.GetValueOrDefault(slot) != expectedGroupId)
            throw new IOException("Synthetic binding rejection.");
        States[key] = current with { ReusableReferences = current.ReusableReferences.SetItem(slot, newGroupId) };
        RefreshReferenceCount(tenant, expectedGroupId);
        RefreshReferenceCount(tenant, newGroupId);
        AfterBinding?.Invoke(new(ResourceKind.WindowsReusableGroup, newGroupId));
        return Task.CompletedTask;
    }

    private void RefreshReferenceCount(TenantScope tenant, string groupId)
    {
        var key = new ResourceKey(ResourceKind.WindowsReusableGroup, groupId);
        var group = States[key];
        var count = ReferencingProfiles(tenant, groupId).Length;
        States[key] = group with { Metadata = group.Metadata.SetItem(ReferenceCount, count.ToString(CultureInfo.InvariantCulture)) };
    }

    private Task UpdateAsync(TenantScope tenant, ResourceKey key, ImmutableArray<SettingEdit> edits,
        string? version, CancellationToken ct)
    {
        var current = BeforeMutation(tenant, key, version, $"update:{key.Kind}", ct);
        var settings = current.Settings;
        foreach (var edit in edits)
            settings = edit.Value is null ? settings.Remove(edit.Key) : settings.SetItem(edit.Key, edit.Value);
        States[key] = current with
        {
            Settings = settings,
            Version = version is null ? null : $"{version}-updated",
            Assignments = CorruptReadBack ? current.Assignments.Clear() : current.Assignments
        };
        return Task.CompletedTask;
    }

    private ResourceState BeforeMutation(TenantScope tenant, ResourceKey key, string? version, string verb,
        CancellationToken ct)
    {
        BeforeWrite?.Invoke();
        Writes.Add(verb);
        LastPrecondition = version;
        var state = Read(tenant, key, ct);
        if (state.Version != version)
            throw new IOException("Synthetic precondition rejection.");
        return state;
    }

    private ResourceState Read(TenantScope tenant, ResourceKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var state = States[key];
        if (state.Tenant != tenant)
            throw new InvalidOperationException("Unexpected fixture tenant.");
        return state;
    }
}
