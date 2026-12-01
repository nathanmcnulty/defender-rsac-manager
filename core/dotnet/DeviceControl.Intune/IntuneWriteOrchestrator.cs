using System.Collections.Immutable;

namespace DeviceControl.Intune;

public sealed class WritePreview
{
    internal WritePreview(ChangeRequest request, ResourceState before,
        ImmutableArray<ResourceState> referencingProfiles, ImmutableArray<ResourceState> impactedResources,
        ImmutableArray<SettingDiff> diff, CloneSpec? clone)
    {
        Request = request;
        Before = before;
        ReferencingProfiles = referencingProfiles;
        ImpactedResources = impactedResources;
        Diff = diff;
        Clone = clone;
    }

    public ChangeRequest Request { get; }
    public ResourceState Before { get; }
    public ImmutableArray<ResourceState> ReferencingProfiles { get; }
    public ImmutableArray<ResourceState> ImpactedResources { get; }
    public ImmutableArray<SettingDiff> Diff { get; }
    public CloneSpec? Clone { get; }
}

public sealed class IntuneWriteOrchestrator(
    IWindowsIntuneAdapter windows, IMacIntuneAdapter mac, IOperationJournal journal)
{
    public async Task<WritePreview> PreviewAsync(ChangeRequest request, CancellationToken ct = default)
    {
        Validate(request);
        var before = await ReadAsync(request.Tenant, request.Target, ct);
        var profiles = request.Target.Kind == ResourceKind.WindowsReusableGroup
            ? await ReadReferencesAsync(request.Tenant, request.Target.Id, ct)
            : [];
        var diff = request.Edits.Select(edit => new SettingDiff(edit.Key,
                before.Settings.GetValueOrDefault(edit.Key), edit.Value))
            .Where(change => change.Before != change.After)
            .OrderBy(change => change.Key, StringComparer.Ordinal).ToImmutableArray();
        if (request.Mode == WriteMode.InPlace)
        {
            var impact = request.Target.Kind == ResourceKind.WindowsReusableGroup ? profiles : [before];
            return new WritePreview(request, before, profiles, impact, diff, null);
        }

        var profile = profiles.SingleOrDefault(p => p.Key.Id == request.ProfileId);
        if (profile is null ||
            profile.ReusableReferences.GetValueOrDefault(request.ReferenceSlot!) != before.Key.Id)
            throw new InvalidOperationException("The selected profile slot does not reference the source group.");

        if (before.Assignments.Count != 0 || before.ReusableReferences.Count != 0)
            throw new InvalidOperationException("The source group has assignments or references that cannot be cloned safely.");

        var clone = new CloneSpec(request.CloneName!, ApplySettings(before.Settings, diff), before.ScopeTags, before.Metadata);
        return new WritePreview(request, before, profiles, [profile], diff, clone);
    }

    public async Task<ApplyResult> ApplyAsync(WritePreview preview, Guid operationId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (operationId == Guid.Empty)
            throw new ArgumentException("An operation ID is required.", nameof(operationId));
        if (await journal.ReadAsync(operationId, ct) is not null)
            return new(ApplyStatus.AlreadyRecorded, "The operation has already been recorded.");
        var request = preview.Request;
        var current = await ReadAsync(request.Tenant, request.Target, ct);
        var profiles = request.Target.Kind == ResourceKind.WindowsReusableGroup
            ? await ReadReferencesAsync(request.Tenant, request.Target.Id, ct)
            : [];
        if (!Same(preview.Before, current, compareVersion: true) ||
            !SameProfiles(preview.ReferencingProfiles, profiles))
            return new(ApplyStatus.Drift, "The source or its referencing profiles changed since preview.");

        if (preview.Clone is null && preview.Diff.IsEmpty)
            return new(ApplyStatus.NoChanges, "The requested settings already match.");

        var snapshot = new OperationSnapshot(operationId, request, current, profiles, preview.Clone);
        if (!await journal.TrySaveAsync(snapshot, ct))
            return new(ApplyStatus.AlreadyRecorded, "The operation has already been recorded.");

        string? createdId = null;
        var stage = "settings update";
        try
        {
            if (preview.Clone is null)
            {
                await UpdateAsync(current, preview.Diff, ct);
                stage = "settings read-back";
                var observed = await ReadAsync(request.Tenant, request.Target, ct);
                var expected = current with { Settings = ApplySettings(current.Settings, preview.Diff) };
                if (!Same(expected, observed))
                    return new(ApplyStatus.Stopped, "Settings read-back differed from the planned state.");

                if (request.Target.Kind == ResourceKind.WindowsReusableGroup &&
                    !SameProfiles(profiles, await ReadReferencesAsync(request.Tenant, request.Target.Id, ct),
                        compareVersion: false))
                    return new(ApplyStatus.Stopped, "Referencing profiles changed during the group update.");
                return new(ApplyStatus.Verified, "Settings and preserved state verified.");
            }

            stage = "clone creation";
            createdId = await windows.CreateReusableGroupAsync(request.Tenant, operationId, preview.Clone, ct);
            stage = "clone read-back";
            var clone = await ReadAsync(request.Tenant, new(ResourceKind.WindowsReusableGroup, createdId), ct);
            if (!IsExpectedClone(snapshot, clone))
                return new(ApplyStatus.Stopped, "Clone read-back differed from the planned state.", createdId);

            stage = "pre-binding drift check";
            var profile = profiles.Single(p => p.Key.Id == request.ProfileId);
            var latest = await ReadAsync(request.Tenant, profile.Key, ct);
            var latestSource = await ReadAsync(request.Tenant, request.Target, ct);
            if (!Same(profile, latest, compareVersion: true) || !Same(current, latestSource, compareVersion: true))
                return new(ApplyStatus.Stopped, "The profile or source changed after clone creation.", createdId);

            stage = "profile reference update";
            await windows.ReplaceReusableReferenceAsync(request.Tenant, profile.Key.Id, request.ReferenceSlot!,
                request.Target.Id, createdId, latest.Version, ct);
            stage = "profile read-back";
            var observedProfile = await ReadAsync(request.Tenant, profile.Key, ct);
            var expectedProfile = profile with
            {
                ReusableReferences = profile.ReusableReferences.SetItem(request.ReferenceSlot!, createdId)
            };
            if (!Same(expectedProfile, observedProfile))
                return new(ApplyStatus.Stopped, "Profile read-back differed from the planned state.", createdId);

            stage = "bound clone read-back";
            var boundClone = await ReadAsync(request.Tenant, clone.Key, ct);
            if (!IsExpectedClone(snapshot, boundClone))
                return new(ApplyStatus.Stopped, "Bound clone read-back differed from the planned state.", createdId);

            return new(ApplyStatus.Verified, "Clone and profile reference verified.", createdId);
        }
        catch (Exception)
        {
            // After journaling, even cancellation can mean that the service received a write.
            // Avoid surfacing transport exception messages that may contain tenant data.
            return new(ApplyStatus.Stopped, $"Could not verify {stage}. Operation recorded for investigation.", createdId);
        }
    }

    /// <summary>
    /// Read-only recovery. Zero, multiple, or mismatched matches leave the operation unresolved.
    /// A verified clone does not imply the profile reference was updated.
    /// </summary>
    public async Task<ReconciliationResult> ReconcileCloneAsync(TenantScope tenant, Guid operationId,
        CancellationToken ct = default)
    {
        var operation = await journal.ReadAsync(operationId, ct);
        if (operation is null || operation.Request.Tenant != tenant || operation.PlannedClone is null)
            return new(ReconciliationStatus.UnknownOperation);

        var matches = await windows.FindCreatedGroupsAsync(tenant, operationId, ct);
        return matches.Count == 1 && IsExpectedClone(operation, matches[0])
            ? new(ReconciliationStatus.VerifiedClone, matches[0].Key.Id)
            : new(ReconciliationStatus.Unresolved);
    }

    private async Task<ResourceState> ReadAsync(TenantScope tenant, ResourceKey key, CancellationToken ct)
    {
        var result = key.Kind switch
        {
            ResourceKind.WindowsProfile => await windows.ReadProfileAsync(tenant, key.Id, ct),
            ResourceKind.WindowsReusableGroup => await windows.ReadReusableGroupAsync(tenant, key.Id, ct),
            ResourceKind.MacCustomConfig => await mac.ReadCustomConfigAsync(tenant, key.Id, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
        if (result.Tenant != tenant || result.Key != key)
            throw new InvalidOperationException("Adapter returned a resource outside the requested tenant or identity.");
        return result;
    }

    private async Task<ImmutableArray<ResourceState>> ReadReferencesAsync(TenantScope tenant, string groupId,
        CancellationToken ct)
    {
        var profiles = (await windows.ReadReferencingProfilesAsync(tenant, groupId, ct))
            .OrderBy(p => p.Key.Id, StringComparer.Ordinal).ToImmutableArray();
        if (profiles.Any(p => p.Tenant != tenant || p.Key.Kind != ResourceKind.WindowsProfile ||
            string.IsNullOrWhiteSpace(p.Key.Id) || !p.ReusableReferences.Values.Contains(groupId, StringComparer.Ordinal)) ||
            profiles.Select(p => p.Key.Id).Distinct(StringComparer.Ordinal).Count() != profiles.Length)
            throw new InvalidOperationException("Adapter returned invalid referencing profile state.");
        return profiles;
    }

    private Task UpdateAsync(ResourceState current, ImmutableArray<SettingDiff> diff, CancellationToken ct)
    {
        var edits = diff.Select(change => new SettingEdit(change.Key, change.After)).ToImmutableArray();
        var (tenant, key, version) = (current.Tenant, current.Key, current.Version);
        return key.Kind switch
        {
            ResourceKind.WindowsProfile => windows.UpdateProfileSettingsAsync(tenant, key.Id, edits, version, ct),
            ResourceKind.WindowsReusableGroup => windows.UpdateReusableGroupSettingsAsync(tenant, key.Id, edits, version, ct),
            ResourceKind.MacCustomConfig => mac.UpdateCustomConfigSettingsAsync(tenant, key.Id, edits, version, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(current))
        };
    }

    private static ImmutableSortedDictionary<string, string> ApplySettings(
        ImmutableSortedDictionary<string, string> settings, ImmutableArray<SettingDiff> diff)
    {
        foreach (var change in diff)
            settings = change.After is null ? settings.Remove(change.Key) : settings.SetItem(change.Key, change.After);
        return settings;
    }

    private static bool Same(ResourceState expected, ResourceState actual, bool compareVersion = false) =>
        expected.Tenant == actual.Tenant && expected.Key == actual.Key && expected.Name == actual.Name &&
        (!compareVersion || expected.Version == actual.Version) &&
        SameMap(expected.Settings, actual.Settings) && SameMap(expected.Assignments, actual.Assignments) &&
        expected.ScopeTags.ToHashSet(StringComparer.Ordinal).SetEquals(actual.ScopeTags) &&
        SameMap(expected.ReusableReferences, actual.ReusableReferences) && SameMap(expected.Metadata, actual.Metadata);

    private static bool SameMap(ImmutableSortedDictionary<string, string> expected,
        ImmutableSortedDictionary<string, string> actual) => expected.Count == actual.Count &&
        expected.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .SequenceEqual(actual.OrderBy(pair => pair.Key, StringComparer.Ordinal));

    private static bool SameProfiles(ImmutableArray<ResourceState> expected, ImmutableArray<ResourceState> actual,
        bool compareVersion = true) => expected.Length == actual.Length &&
        expected.Zip(actual).All(pair => Same(pair.First, pair.Second, compareVersion));

    private static bool IsExpectedClone(OperationSnapshot operation, ResourceState actual)
    {
        var spec = operation.PlannedClone!;
        return actual.Tenant == operation.Request.Tenant && actual.Key.Kind == ResourceKind.WindowsReusableGroup &&
            !string.IsNullOrWhiteSpace(actual.Key.Id) && actual.Key.Id != operation.Before.Key.Id &&
            actual.Name == spec.Name && SameMap(spec.Settings, actual.Settings) &&
            spec.ScopeTags.ToHashSet(StringComparer.Ordinal).SetEquals(actual.ScopeTags) &&
            SameMap(spec.Metadata, actual.Metadata) &&
            actual.Assignments.Count == 0 && actual.ReusableReferences.Count == 0;
    }

    private static void Validate(ChangeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Tenant?.TenantId) || string.IsNullOrWhiteSpace(request.Target?.Id) ||
            !Enum.IsDefined(request.Target.Kind) || !Enum.IsDefined(request.Mode) || request.Edits.IsDefault ||
            request.Edits.Any(edit => string.IsNullOrWhiteSpace(edit?.Key)) ||
            request.Edits.Select(edit => edit.Key).Distinct(StringComparer.Ordinal).Count() != request.Edits.Length)
            throw new ArgumentException("A tenant, target, supported mode and unique setting keys are required.", nameof(request));

        if (request.Mode == WriteMode.CloneForProfile)
        {
            if (request.Target.Kind != ResourceKind.WindowsReusableGroup ||
                string.IsNullOrWhiteSpace(request.ProfileId) || string.IsNullOrWhiteSpace(request.ReferenceSlot) ||
                string.IsNullOrWhiteSpace(request.CloneName))
                throw new ArgumentException("Cloning requires a Windows group, a profile, reference slot and clone name.", nameof(request));
        }
        else if (request.ProfileId is not null || request.ReferenceSlot is not null || request.CloneName is not null)
            throw new ArgumentException("Clone parameters cannot be used for an in-place update.", nameof(request));
    }
}
