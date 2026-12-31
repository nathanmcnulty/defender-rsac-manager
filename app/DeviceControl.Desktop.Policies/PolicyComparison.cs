namespace DeviceControl.Desktop.Policies;

public enum PolicyChangeKind { Added, Removed, Modified }

public sealed record PolicyItemChange(PolicyChangeKind Kind, PolicyDetail? Before, PolicyDetail? After)
{
    public PolicyItem Item => (After ?? Before!).Item;
}

public sealed record PolicyFileChange(PolicyFile Before, PolicyFile After);

public sealed record PolicyComparison(IReadOnlyList<PolicyItemChange> Changes, bool OrderChanged, bool FilesDiffer)
{
    public IReadOnlyList<PolicyFileChange> ChangedFiles { get; init; } = [];
    public (string Before, string After)? DefaultEnforcementChange { get; init; }
    public IReadOnlyList<(string Label, string Before, string After)> MacFeatureChanges { get; init; } = [];
    public static PolicyComparison Compare(PolicyEditorService baseline, PolicyEditorService candidate)
    {
        if (baseline.Report.Format is not { } format || candidate.Report.Format != format ||
            baseline.Platform != candidate.Platform || !baseline.Report.CanExport || !candidate.Report.CanExport)
        {
            throw new InvalidOperationException("Choose two policies in the same format that pass offline checks.");
        }

        var before = baseline.ReadItems();
        var after = candidate.ReadItems();
        var oldById = before.ToDictionary(Key);
        var newById = after.ToDictionary(Key);
        var changes = new List<PolicyItemChange>();

        foreach (var detail in before)
        {
            if (!newById.ContainsKey(Key(detail)))
                changes.Add(new(PolicyChangeKind.Removed, detail, null));
        }

        foreach (var detail in after)
        {
            if (!oldById.TryGetValue(Key(detail), out var previous))
                changes.Add(new(PolicyChangeKind.Added, null, detail));
            else if (previous.Payload != detail.Payload)
                changes.Add(new(PolicyChangeKind.Modified, previous, detail));
        }

        var retainedBefore = before.Select(Key).Where(newById.ContainsKey);
        var retainedAfter = after.Select(Key).Where(oldById.ContainsKey);
        var baselineFiles = baseline.Export(format);
        var candidateFiles = candidate.Export(format);
        var changedFiles = baselineFiles.Zip(candidateFiles)
            .Where(pair => pair.First != pair.Second)
            .Select(pair => new PolicyFileChange(pair.First, pair.Second)).ToArray();
        var oldFeatures = baseline.Report.MacFeatureSettings.ToDictionary(field => field.Label, field => field.Value);
        var newFeatures = candidate.Report.MacFeatureSettings.ToDictionary(field => field.Label, field => field.Value);
        var featureChanges = oldFeatures.Keys.Union(newFeatures.Keys)
            .Select(label => (Label: label, Before: oldFeatures.GetValueOrDefault(label, "Unspecified"),
                After: newFeatures.GetValueOrDefault(label, "Unspecified")))
            .Where(change => change.Before != change.After).ToArray();
        return new(changes.AsReadOnly(), !retainedBefore.SequenceEqual(retainedAfter),
            !baselineFiles.SequenceEqual(candidateFiles))
        {
            ChangedFiles = Array.AsReadOnly(changedFiles),
            MacFeatureChanges = Array.AsReadOnly(featureChanges),
            DefaultEnforcementChange = baseline.Report.MacDefaultEnforcement is { } previousDefault &&
                candidate.Report.MacDefaultEnforcement is { } currentDefault && previousDefault != currentDefault
                    ? (previousDefault, currentDefault) : null
        };
    }

    private static (PolicyItemKind Kind, Guid Id) Key(PolicyDetail detail) =>
        (detail.Item.Kind, Guid.Parse(detail.Item.Id));
}
