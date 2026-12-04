using System.Collections.Immutable;

namespace DeviceControl.Intune;

public enum ResourceKind { WindowsProfile, WindowsReusableGroup, MacCustomConfig }
public enum WriteMode { InPlace, CloneForProfile }

public sealed record TenantScope(string TenantId);
public sealed record ResourceKey(ResourceKind Kind, string Id);

/// <summary>
/// A complete projection. Map keys and opaque values must be stable and ordinal;
/// include the entire assignment, setting, reference and other preserved metadata state.
/// A version is an optional write precondition, not a substitute for the projection.
/// </summary>
public sealed record ResourceState(
    TenantScope Tenant,
    ResourceKey Key,
    string Name,
    ImmutableSortedDictionary<string, string> Settings,
    ImmutableSortedDictionary<string, string> Assignments,
    ImmutableSortedSet<string> ScopeTags,
    ImmutableSortedDictionary<string, string> ReusableReferences,
    ImmutableSortedDictionary<string, string> Metadata,
    string? Version = null);

/// <summary>Null removes an explicitly selected setting.</summary>
public sealed record SettingEdit(string Key, string? Value);
public sealed record SettingDiff(string Key, string? Before, string? After);

public sealed record ChangeRequest(
    TenantScope Tenant,
    ResourceKey Target,
    WriteMode Mode,
    ImmutableArray<SettingEdit> Edits,
    string? ProfileId = null,
    string? ReferenceSlot = null,
    string? CloneName = null);

/// <summary>
/// Implementations must bind every read and write to the supplied tenant.
/// Writes must be narrow or lossless, honor a supplied precondition, and never retry
/// an indeterminate mutation. Throw if a complete read or a safe write is unavailable.
/// </summary>
public interface IWindowsIntuneAdapter
{
    Task<ResourceState> ReadProfileAsync(TenantScope tenant, string id, CancellationToken ct);

    /// <summary>Include the service-declared referencingConfigurationPolicyCount as an invariant integer in Metadata.</summary>
    Task<ResourceState> ReadReusableGroupAsync(TenantScope tenant, string id, CancellationToken ct);

    /// <summary>Return every referencing profile, with complete assignment state.</summary>
    Task<IReadOnlyList<ResourceState>> ReadReferencingProfilesAsync(TenantScope tenant, string groupId, CancellationToken ct);

    Task UpdateProfileSettingsAsync(TenantScope tenant, string id, ImmutableArray<SettingEdit> edits, string? version, CancellationToken ct);
    Task UpdateReusableGroupSettingsAsync(TenantScope tenant, string id, ImmutableArray<SettingEdit> edits, string? version, CancellationToken ct);

    /// <summary>
    /// Create with the supplied operation identity and planned preserved state.
    /// Only implement this when the identity can be correlated authoritatively after an uncertain create.
    /// </summary>
    Task<string> CreateReusableGroupAsync(TenantScope tenant, Guid operationId, CloneSpec clone, CancellationToken ct);

    /// <summary>Return only complete group states authoritatively correlated to this create operation.</summary>
    Task<IReadOnlyList<ResourceState>> FindCreatedGroupsAsync(TenantScope tenant, Guid operationId, CancellationToken ct);

    Task ReplaceReusableReferenceAsync(TenantScope tenant, string profileId, string slot,
        string expectedGroupId, string newGroupId, string? version, CancellationToken ct);
}

public interface IMacIntuneAdapter
{
    Task<ResourceState> ReadCustomConfigAsync(TenantScope tenant, string id, CancellationToken ct);
    Task UpdateCustomConfigSettingsAsync(TenantScope tenant, string id, ImmutableArray<SettingEdit> edits, string? version, CancellationToken ct);
}

public sealed record CloneSpec(
    string Name,
    ImmutableSortedDictionary<string, string> Settings,
    ImmutableSortedSet<string> ScopeTags,
    ImmutableSortedDictionary<string, string> Metadata);

/// <summary>Atomically save a new operation and its before state. Return false for a duplicate ID.</summary>
public interface IOperationJournal
{
    Task<bool> TrySaveAsync(OperationSnapshot operation, CancellationToken ct);
    Task<OperationSnapshot?> ReadAsync(Guid operationId, CancellationToken ct);
}

public sealed record OperationSnapshot(
    Guid OperationId,
    ChangeRequest Request,
    ResourceState Before,
    ImmutableArray<ResourceState> ReferencingProfiles,
    CloneSpec? PlannedClone);

public enum ApplyStatus { Verified, NoChanges, Drift, AlreadyRecorded, Stopped }
public enum ApplyStopStage
{
    SettingsUpdate,
    SettingsReadBack,
    CloneCreation,
    CloneReadBack,
    PreBindingDriftCheck,
    ProfileReferenceUpdate,
    ProfileReadBack,
    BoundCloneReadBack,
    SourceGroupReadBack
}

public enum ApplyStopReason { CallerCancellation, AdapterFailure, ReadBackMismatch, DriftDetected }

public sealed record ApplyResult(ApplyStatus Status, string Detail, string? CreatedGroupId = null)
{
    public ApplyStopStage? StopStage { get; init; }
    public ApplyStopReason? StopReason { get; init; }
}

public enum ReconciliationStatus { UnknownOperation, Unresolved, VerifiedClone }
public sealed record ReconciliationResult(ReconciliationStatus Status, string? GroupId = null);
