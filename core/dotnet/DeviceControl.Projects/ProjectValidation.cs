using System.Collections.Immutable;

namespace DeviceControl.Projects;

public sealed record ValidationIssue(string Path, string Message);

public static class ProjectValidation
{
    public static ImmutableArray<ValidationIssue> ValidatePeripheral(Peripheral peripheral)
    {
        var issues = ImmutableArray.CreateBuilder<ValidationIssue>();
        if (peripheral.Id == Guid.Empty)
            issues.Add(new("id", "A peripheral ID is required."));
        if (string.IsNullOrWhiteSpace(peripheral.Name))
            issues.Add(new("name", "A peripheral name is required."));
        if (!IsUsbId(peripheral.VendorId))
            issues.Add(new("vendorId", "Enter four hexadecimal digits."));
        if (!IsUsbId(peripheral.ProductId))
            issues.Add(new("productId", "Enter four hexadecimal digits."));
        if (peripheral.SerialNumber is { } serial &&
            (string.IsNullOrWhiteSpace(serial) || serial.Any(char.IsControl)))
            issues.Add(new("serialNumber", "Omit the serial number or enter a nonblank value without control characters."));
        return issues.ToImmutable();
    }

    public static ImmutableArray<ValidationIssue> Validate(Project project)
    {
        var issues = ImmutableArray.CreateBuilder<ValidationIssue>();
        if (project.Id == Guid.Empty)
            issues.Add(new("id", "A project ID is required."));
        if (string.IsNullOrWhiteSpace(project.Name))
            issues.Add(new("name", "A project name is required."));

        var ids = new HashSet<Guid>();
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (project.Inventory.IsDefault)
            issues.Add(new("inventory", "An inventory array is required."));
        else
        {
            for (var index = 0; index < project.Inventory.Length; index++)
            {
                var path = $"inventory[{index}]";
                var device = project.Inventory[index];
                if (device is null)
                {
                    issues.Add(new(path, "A peripheral is required."));
                    continue;
                }

                var deviceIssues = ValidatePeripheral(device);
                foreach (var issue in deviceIssues)
                    issues.Add(issue with { Path = $"{path}.{issue.Path}" });
                if (!ids.Add(device.Id))
                    issues.Add(new($"{path}.id", "The peripheral ID is already in use."));
                if (deviceIssues.IsEmpty && !identities.Add(Identity(device)))
                    issues.Add(new(path, "The peripheral identity is already in use."));
            }
        }

        var groups = new HashSet<(Platform, Guid)>();
        if (project.Groups.IsDefault)
            issues.Add(new("groups", "A groups array is required."));
        else
        {
            for (var index = 0; index < project.Groups.Length; index++)
            {
                var path = $"groups[{index}]";
                var group = project.Groups[index];
                if (group is null)
                {
                    issues.Add(new(path, "A group is required."));
                    continue;
                }

                if (!Enum.IsDefined(group.Platform))
                    issues.Add(new($"{path}.platform", "Select a supported platform."));
                if (group.Id == Guid.Empty || !groups.Add((group.Platform, group.Id)))
                    issues.Add(new($"{path}.id", "A unique group ID is required on this platform."));
                if (string.IsNullOrWhiteSpace(group.Name))
                    issues.Add(new($"{path}.name", "A group name is required."));
                if (group.MemberIds.IsDefault)
                    issues.Add(new($"{path}.memberIds", "A member IDs array is required."));
                else
                {
                    var members = new HashSet<Guid>();
                    foreach (var member in group.MemberIds)
                    {
                        if (!ids.Contains(member) || !members.Add(member))
                            issues.Add(new($"{path}.memberIds", $"Invalid or repeated member ID {member}."));
                    }
                }
            }
        }

        var policyIds = new HashSet<Guid>();
        if (project.Policies.IsDefault)
            issues.Add(new("policies", "A policy array is required."));
        else
        {
            foreach (var policy in project.Policies)
            {
                if (policy is null || policy.Id == Guid.Empty || !policyIds.Add(policy.Id) ||
                    !Enum.IsDefined(policy.Platform) || string.IsNullOrWhiteSpace(policy.Name) ||
                    string.IsNullOrWhiteSpace(policy.Format) || string.IsNullOrWhiteSpace(policy.Primary))
                    issues.Add(new("policies", "Each policy requires a unique ID, platform, name, format and payload."));
            }
        }

        if (project.DenyDrafts.IsDefault)
            issues.Add(new("denyDrafts", "A draft array is required."));
        else
        {
            foreach (var draft in project.DenyDrafts)
            {
                if (draft is null || !policyIds.Contains(draft.PolicyId) ||
                    string.IsNullOrWhiteSpace(draft.RuleId) || string.IsNullOrWhiteSpace(draft.ObservedPolicyName) ||
                    string.IsNullOrWhiteSpace(draft.Operation) || string.IsNullOrWhiteSpace(draft.IdentifierKind) ||
                    string.IsNullOrWhiteSpace(draft.Identifier) || string.IsNullOrWhiteSpace(draft.Source) ||
                    draft.RowNumber <= 0 || draft.OtherMatches < 0 || draft.MissingIdentifiers < 0 ||
                    draft.Provenance is { } proof && (!IsDigest(proof.PolicySha256) || !IsDigest(proof.EvidenceSha256)))
                    issues.Add(new("denyDrafts", "A draft requires an existing policy and complete review evidence."));
            }
        }

        return issues.ToImmutable();
    }

    internal static string Identity(Peripheral device) =>
        $"{device.VendorId}:{device.ProductId}:{device.SerialNumber?.Trim()}";

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);

    private static bool IsUsbId(string? value) => value is { Length: 4 } && value.All(char.IsAsciiHexDigit);
}
