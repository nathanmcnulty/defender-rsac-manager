using System.Collections.Immutable;

namespace DeviceControl.Projects;

public sealed record PeripheralCandidate(string Name, string VendorId, string ProductId, string? SerialNumber = null);

public enum ImportStatus { Ready, Invalid, Duplicate }

public sealed record ImportRow(
    long Line, ImportStatus Status, Peripheral? Peripheral,
    ImmutableArray<ValidationIssue> Issues, long? DuplicateOfLine = null);

public sealed class ImportPreview
{
    internal ImportPreview(Project source, ImmutableArray<ImportRow> rows)
    {
        Source = source;
        Rows = rows;
    }

    internal Project Source { get; }
    public ImmutableArray<ImportRow> Rows { get; }
}

public static class InventoryImport
{
    public static ImportPreview Preview(Project project, IEnumerable<PeripheralCandidate> candidates) =>
        Preview(project, candidates.Select((candidate, index) =>
            (Line: (long)index + 1, Candidate: (PeripheralCandidate?)candidate, Error: (ValidationIssue?)null)));

    internal static ImportPreview Preview(
        Project project, IEnumerable<(long Line, PeripheralCandidate? Candidate, ValidationIssue? Error)> records)
    {
        var rows = ImmutableArray.CreateBuilder<ImportRow>();
        var seen = project.Inventory.ToDictionary(ProjectValidation.Identity, device => (Device: device, Line: (long?)null),
            StringComparer.OrdinalIgnoreCase);
        foreach (var (line, candidate, error) in records)
        {
            if (error is not null || candidate is null)
            {
                rows.Add(new(line, ImportStatus.Invalid, null, [error ?? new("peripheral", "A peripheral is required.")]));
                continue;
            }

            var device = new Peripheral(
                Guid.NewGuid(), candidate.Name?.Trim() ?? "",
                candidate.VendorId?.Trim().ToUpperInvariant() ?? "",
                candidate.ProductId?.Trim().ToUpperInvariant() ?? "",
                string.IsNullOrWhiteSpace(candidate.SerialNumber) ? null : candidate.SerialNumber.Trim());
            var issues = ProjectValidation.ValidatePeripheral(device);
            if (!issues.IsEmpty)
            {
                rows.Add(new(line, ImportStatus.Invalid, device, issues));
                continue;
            }

            var identity = ProjectValidation.Identity(device);
            if (seen.TryGetValue(identity, out var duplicate))
            {
                rows.Add(new(line, ImportStatus.Duplicate, duplicate.Device,
                    [new("identity", "This peripheral matches an existing inventory item or earlier row.")],
                    duplicate.Line));
                continue;
            }

            seen.Add(identity, (device, line));
            rows.Add(new(line, ImportStatus.Ready, device, []));
        }

        return new(project, rows.ToImmutable());
    }

    public static Project Apply(
        Project project, ImportPreview preview, IEnumerable<long> selectedLines, Platform platform, Guid groupId)
    {
        if (!ReferenceEquals(project, preview.Source))
            throw new ProjectConflictException("The project changed. Generate a new import preview.");

        var index = Inventory.FindGroup(project, platform, groupId);
        var selected = selectedLines.ToHashSet();
        var devices = project.Inventory.ToBuilder();
        var inventoryIds = devices.Select(device => device.Id).ToHashSet();
        var members = project.Groups[index].MemberIds.ToBuilder();
        var memberIds = members.ToHashSet();
        foreach (var row in preview.Rows)
        {
            if (!selected.Remove(row.Line))
                continue;
            if (row.Peripheral is not { } device || row.Status == ImportStatus.Invalid)
                throw new ArgumentException($"Import row {row.Line} is invalid.", nameof(selectedLines));

            if (inventoryIds.Add(device.Id))
                devices.Add(device);
            if (memberIds.Add(device.Id))
                members.Add(device.Id);
        }

        if (selected.Count != 0)
            throw new ArgumentException("One or more selected rows are absent from the preview.", nameof(selectedLines));

        if (devices.Count == project.Inventory.Length && members.Count == project.Groups[index].MemberIds.Length)
            return project;

        var group = project.Groups[index] with { MemberIds = members.ToImmutable() };
        return project with { Inventory = devices.ToImmutable(), Groups = project.Groups.SetItem(index, group) };
    }
}
