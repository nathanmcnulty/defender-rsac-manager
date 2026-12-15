using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace DeviceControl.Projects;

public enum Platform { Windows, MacOS }

public sealed record Peripheral(
    Guid Id, string Name, string VendorId, string ProductId, string? SerialNumber = null);

public sealed record PeripheralGroup(
    Guid Id, string Name, [property: JsonRequired] Platform Platform, ImmutableArray<Guid> MemberIds);

public sealed record ProjectPolicy(Guid Id, string Name, [property: JsonRequired] Platform Platform,
    string Format, string Primary, string? Secondary);

public sealed record DraftMediaEvidence(string? InstancePath, string? SerialNumber, string? VendorId, string? ProductId,
    string Status, int RepeatedObservations, int SameModelObservations, int ConflictingObservations, int IncompleteObservations);

public sealed record DraftProvenance(string PolicySha256, string EvidenceSha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DraftMediaEvidence? MediaEvidence { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewBindingSha256 { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EventSha256 { get; init; }
}

public sealed record ProjectDenyDraft(Guid PolicyId, string RuleId, string ObservedPolicyName,
    string Operation, string IdentifierKind, string Identifier, string? Product,
    string Source, int RowNumber, int OtherMatches, int MissingIdentifiers)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DraftProvenance? Provenance { get; init; }
}

public sealed record Project(
    Guid Id, string Name, ImmutableArray<Peripheral> Inventory, ImmutableArray<PeripheralGroup> Groups)
{
    public ImmutableArray<ProjectPolicy> Policies { get; init; } = [];
    public ImmutableArray<ProjectDenyDraft> DenyDrafts { get; init; } = [];

    public static Project Create(string name) => new(Guid.NewGuid(), name, [], []);
}

public sealed record PeripheralDetail(
    Peripheral Peripheral, ImmutableArray<PeripheralGroup> Groups, ImmutableArray<ValidationIssue> Issues);

public static class Inventory
{
    public static IEnumerable<Peripheral> Search(Project project, string? query)
    {
        query = query?.Trim();
        if (string.IsNullOrEmpty(query))
            return project.Inventory;

        return project.Inventory.Where(device =>
            device.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            device.VendorId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            device.ProductId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            $"{device.VendorId}:{device.ProductId}".Contains(query, StringComparison.OrdinalIgnoreCase) ||
            device.SerialNumber?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
    }

    public static PeripheralDetail? GetDetail(Project project, Guid peripheralId)
    {
        var peripheral = project.Inventory.FirstOrDefault(device => device.Id == peripheralId);
        return peripheral is null ? null : new(
            peripheral,
            project.Groups.Where(group => group.MemberIds.Contains(peripheralId)).ToImmutableArray(),
            ProjectValidation.ValidatePeripheral(peripheral));
    }

    public static Project SetMembership(
        Project project, Platform platform, Guid groupId, IEnumerable<Guid> memberIds)
    {
        var index = FindGroup(project, platform, groupId);
        var members = memberIds.Distinct().ToImmutableArray();
        var inventoryIds = project.Inventory.Select(device => device.Id).ToHashSet();
        if (members.Any(id => !inventoryIds.Contains(id)))
            throw new ArgumentException("All group members must exist in the project inventory.", nameof(memberIds));

        var group = project.Groups[index] with { MemberIds = members };
        return project with { Groups = project.Groups.SetItem(index, group) };
    }

    internal static int FindGroup(Project project, Platform platform, Guid groupId)
    {
        for (var index = 0; index < project.Groups.Length; index++)
        {
            var group = project.Groups[index];
            if (group.Platform == platform && group.Id == groupId)
                return index;
        }

        throw new ArgumentException("The group does not exist on the selected platform.", nameof(groupId));
    }
}
