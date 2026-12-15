using System.Collections.ObjectModel;

namespace DeviceControl.Hunting;

public sealed record LocalPolicyTarget(string ProjectId, string PolicyId, DevicePlatform Platform)
{
    public string? PolicySha256 { get; init; }
}
public sealed record AffectedDenyRule(string Id, string ObservedPolicyName);
public enum DeniedOperation { Read, Write, Execute }

public sealed class DenyDraftPreview
{
    private static readonly IdentifierKind[] Specificity =
        [IdentifierKind.InstancePath, IdentifierKind.SerialNumber, IdentifierKind.VendorProduct];

    private DenyDraftPreview(LocalPolicyTarget target, AffectedDenyRule rule, DeniedOperation operation,
        DeviceIdentifier identifier, HuntingRow selected, HuntingCoverage coverage,
        List<HuntingRow> otherMatches, int unknownMatches, UsbStorReview mediaReview)
    {
        Target = target;
        Rule = rule;
        Operation = operation;
        Identifier = identifier;
        Selected = selected;
        Coverage = coverage;
        OtherObservedMatches = otherMatches.AsReadOnly();
        RowsMissingComparableIdentifier = unknownMatches;
        MediaReview = mediaReview;
    }

    public LocalPolicyTarget Target { get; }
    public AffectedDenyRule Rule { get; }
    public DeniedOperation Operation { get; }
    public DeviceIdentifier Identifier { get; }
    public HuntingRow Selected { get; }
    public HuntingCoverage Coverage { get; }
    public ReadOnlyCollection<HuntingRow> OtherObservedMatches { get; }
    public int RowsMissingComparableIdentifier { get; }
    public UsbStorReview MediaReview { get; }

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
        RequireEvidence("ActionType", "RemovableStoragePolicyTriggered");
        RequireEvidence("RemovableStoragePolicyVerdict", "Deny");
        RequireEvidence("RemovableStoragePolicy", rule.ObservedPolicyName);
        RequireEvidence("RemovableStorageAccess", operation.ToString());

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

        var mediaReview = UsbStorReview.Analyze(selected, result.Rows.Where(row => row.RowNumber != selectedRowNumber));
        return new(target, rule, operation, identifier, selected, result.Coverage, otherMatches, unknownMatches, mediaReview);

        void RequireEvidence(string field, string expected)
        {
            if (!Same(selected.TextEvidence(field), expected))
                throw new InvalidOperationException(
                    $"Hunting source '{selected.Source.Name}' row {selected.RowNumber} requires unambiguous text evidence for '{field}' matching '{expected}'.");
        }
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
