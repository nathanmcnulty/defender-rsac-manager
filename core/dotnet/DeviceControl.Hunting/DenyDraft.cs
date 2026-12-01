using System.Collections.ObjectModel;

namespace DeviceControl.Hunting;

public sealed record LocalPolicyTarget(string ProjectId, string PolicyId, DevicePlatform Platform);
public sealed record AffectedDenyRule(string Id, string ObservedPolicyName);
public enum DeniedOperation { Read, Write, Execute }

public sealed class DenyDraftPreview
{
    private static readonly IdentifierKind[] Specificity =
        [IdentifierKind.InstancePath, IdentifierKind.SerialNumber, IdentifierKind.VendorProduct];

    private DenyDraftPreview(LocalPolicyTarget target, AffectedDenyRule rule, DeniedOperation operation,
        DeviceIdentifier identifier, HuntingRow selected, HuntingCoverage coverage,
        List<HuntingRow> otherMatches, int unknownMatches)
    {
        Target = target;
        Rule = rule;
        Operation = operation;
        Identifier = identifier;
        Selected = selected;
        Coverage = coverage;
        OtherObservedMatches = otherMatches.AsReadOnly();
        RowsMissingComparableIdentifier = unknownMatches;
    }

    public LocalPolicyTarget Target { get; }
    public AffectedDenyRule Rule { get; }
    public DeniedOperation Operation { get; }
    public DeviceIdentifier Identifier { get; }
    public HuntingRow Selected { get; }
    public HuntingCoverage Coverage { get; }
    public ReadOnlyCollection<HuntingRow> OtherObservedMatches { get; }
    public int RowsMissingComparableIdentifier { get; }

    // The caller supplies the full result before applying display filters.
    public static DenyDraftPreview Create(HuntingResult result, int selectedRowNumber, LocalPolicyTarget target,
        AffectedDenyRule rule, DeniedOperation operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target.ProjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(target.PolicyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.ObservedPolicyName);
        if (!Enum.IsDefined(operation))
            throw new ArgumentOutOfRangeException(nameof(operation));

        var selected = result.Rows.SingleOrDefault(row => row.RowNumber == selectedRowNumber)
            ?? throw new ArgumentOutOfRangeException(nameof(selectedRowNumber));
        if (!Same(selected.TextEvidence("ActionType"), "RemovableStoragePolicyTriggered") ||
            !Same(selected.TextEvidence("RemovableStoragePolicyVerdict"), "Deny") ||
            !Same(selected.TextEvidence("RemovableStoragePolicy"), rule.ObservedPolicyName) ||
            !Same(selected.TextEvidence("RemovableStorageAccess"), operation.ToString()))
            throw new InvalidOperationException("Select a policy-triggered deny event with the reviewed policy name and operation.");

        var mapping = MappingInput.FromHunting(target.Platform, selected);
        if (mapping.RequiresPlatformValidation)
            throw new InvalidOperationException("macOS hunting field mappings require live platform validation.");
        var media = mapping.Media;
        var identifier = Specificity.Select(kind => media.Get(target.Platform, kind))
            .FirstOrDefault(candidate => candidate is not null)
            ?? throw new InvalidOperationException("The source row has no supported exact media identifier.");

        var otherMatches = new List<HuntingRow>();
        var unknownMatches = 0;
        foreach (var row in result.Rows.Where(row => row.RowNumber != selectedRowNumber))
        {
            var candidate = MappingInput.FromHunting(target.Platform, row).Media.Get(target.Platform, identifier.Kind);
            if (candidate is null)
                unknownMatches++;
            else if (Same(candidate.Value, identifier.Value) && Same(candidate.Product, identifier.Product))
                otherMatches.Add(row);
        }

        return new(target, rule, operation, identifier, selected, result.Coverage, otherMatches, unknownMatches);
    }

    public LocalDenyDraft Confirm(bool confirmed) => confirmed
        ? new LocalDenyDraft(this)
        : throw new InvalidOperationException("Review the target, deny rule, identifier and observed matches before confirming.");

    private static bool Same(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

// Local review data only. It contains no policy document, policy mutation, or deployment action.
public sealed class LocalDenyDraft
{
    internal LocalDenyDraft(DenyDraftPreview review) => Review = review;

    public DenyDraftPreview Review { get; }
}
