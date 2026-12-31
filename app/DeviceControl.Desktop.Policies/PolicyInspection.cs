using System.Text.Json.Nodes;
using System.Xml.Linq;
using DeviceControl.Formats.Windows;

namespace DeviceControl.Desktop.Policies;

public sealed record PolicyInspectionField(string Label, string Value, bool IsWarning = false);

internal static class PolicyInspection
{
    private static readonly (uint Mask, string Label)[] WindowsOperations =
    [
        (1, "Device read"), (2, "Device write"), (4, "Device execute"),
        (8, "File read"), (16, "File write"), (32, "File execute"), (64, "Print")
    ];

    public static IReadOnlyList<PolicyInspectionField> Windows(XElement node, PolicyItemKind kind,
        Func<string, string> groupLabel)
    {
        var fields = new List<PolicyInspectionField>();
        if (kind == PolicyItemKind.Group)
        {
            var match = node.Element("MatchType")?.Value ?? (string?)node.Attribute("MatchType");
            fields.Add(new("Matching", match switch
            {
                "MatchAny" => "Any condition",
                "MatchAll" => "All conditions",
                "MatchExcludeAny" => "None of these conditions",
                "MatchExcludeAll" => "Fewer than all conditions",
                null or "" => "See source",
                _ => $"Uninterpreted match type · {match}"
            }));
            foreach (var condition in node.Elements("DescriptorIdList").Elements())
                fields.Add(WindowsCondition(condition, groupLabel));
        }
        else
        {
            AddReferences(fields, "Included groups", node.Elements("IncludedIdList").Elements("GroupId")
                .Select(group => group.Value), groupLabel);
            AddReferences(fields, "Excluded groups", node.Elements("ExcludedIdList").Elements("GroupId")
                .Select(group => group.Value), groupLabel);
            foreach (var entry in node.Elements("Entry"))
            {
                var action = WindowsPolicy.ReadEntryType(entry) switch
                {
                    "Allow" => "Allow", "Deny" => "Deny",
                    "AuditAllowed" => "Audit allowed access", "AuditDenied" => "Audit denied access",
                    string type => $"Uninterpreted action · {type}",
                    _ => "Uninterpreted action"
                };
                var mask = WindowsPolicy.ReadAccessMask(entry);
                var operations = mask is uint value ? DecodeWindowsOperations(value) : "Uninterpreted access mask";
                var details = new List<string> { operations };
                var user = ReadWindowsScope(entry, "Sid");
                var computer = ReadWindowsScope(entry, "ComputerSid");
                if (user is not null)
                    details.Add($"User or group ID: {user.Value.Trim()}");
                if (computer is not null)
                    details.Add($"Computer or group ID: {computer.Value.Trim()}");
                fields.Add(new(action, string.Join(Environment.NewLine, details)));
                if (mask is null || (mask.Value & ~127u) != 0 ||
                    entry.Elements().Any(element => element.Name != "Type" && element.Name != "Options" &&
                        element.Name != "AccessMask" && element != user && element != computer))
                {
                    fields.Add(new("Review entry source", "Additional access bits or entry conditions need manual review.", IsWarning: true));
                }
            }
        }
        return fields.AsReadOnly();
    }

    internal static IReadOnlyList<PolicyInspectionField> MacFeatureSettings(JsonObject? features)
    {
        (string Key, string Label)[] supported =
        [
            ("appleDevice", "Apple devices"),
            ("removableMedia", "Removable media"),
            ("bluetoothDevice", "Bluetooth devices"),
            ("portableDevice", "Portable devices"),
            ("genericDevice", "Generic devices")
        ];
        var fields = new List<PolicyInspectionField>();
        foreach (var (key, label) in supported)
        {
            if (features?[key] is JsonObject feature && feature["disable"] is JsonValue value &&
                value.TryGetValue<bool>(out var disabled))
                fields.Add(new(label, disabled ? "Disabled" : "Enabled"));
        }
        return fields.AsReadOnly();
    }

    public static IReadOnlyList<PolicyInspectionField> Mac(JsonObject? node, PolicyItemKind kind,
        Func<string, string> groupLabel)
    {
        var fields = new List<PolicyInspectionField>();
        if (node is null)
            return fields.AsReadOnly();

        if (kind == PolicyItemKind.Group)
        {
            if (String(node["$type"]) is { } kindName)
                fields.Add(new("Group type", kindName));
            fields.Add(MacMatching(node["query"], groupLabel));
        }
        else
        {
            AddReferences(fields, "Included groups", Strings(node["includeGroups"]), groupLabel);
            AddReferences(fields, "Excluded groups", Strings(node["excludeGroups"]), groupLabel);
            if (node["entries"] is JsonArray entries)
            {
                foreach (var entry in entries.OfType<JsonObject>())
                    fields.Add(MacEntry(entry));
            }
        }
        return fields.AsReadOnly();
    }

    private static PolicyInspectionField WindowsCondition(XElement condition, Func<string, string> groupLabel)
    {
        if (condition.HasElements || condition.HasAttributes)
            return new($"Uninterpreted condition · {condition.Name}", "See source", IsWarning: true);

        return condition.Name.ToString() switch
        {
            "GroupId" => new("Policy group", groupLabel(condition.Value)),
            "PrimaryId" => new("Primary device type", condition.Value),
            "SerialNumberId" => new("Serial number", condition.Value),
            "VID_PID" => new("Vendor and product ID", condition.Value),
            "DeviceId" => new("Device ID", condition.Value),
            "InstancePathId" => new("Instance path", condition.Value),
            "HardwareId" => new("Hardware ID", condition.Value),
            "FriendlyNameId" => new("Friendly name", condition.Value),
            _ => new($"Uninterpreted condition · {condition.Name}", condition.Value, IsWarning: true)
        };
    }

    private static XElement? ReadWindowsScope(XElement entry, XName name)
    {
        var conditions = entry.Elements(name).Take(2).ToArray();
        return conditions is [var condition] && !condition.HasAttributes &&
            condition.Nodes().All(node => node is XText and not XCData) && !string.IsNullOrWhiteSpace(condition.Value)
            ? condition : null;
    }

    private static string DecodeWindowsOperations(uint mask)
    {
        var operations = WindowsOperations.Where(operation => (operation.Mask & mask) != 0)
            .Select(operation => operation.Label).ToList();
        var unknown = mask & ~127u;
        if (unknown != 0)
            operations.Add($"Uninterpreted bits 0x{unknown:X}");
        return operations.Count == 0 ? "No operations specified" : string.Join(", ", operations);
    }

    private static PolicyInspectionField MacEntry(JsonObject entry)
    {
        var enforcement = entry["enforcement"] as JsonObject;
        var action = String(enforcement?["$type"]) switch
        {
            "allow" => "Allow",
            "deny" => "Deny",
            "auditAllow" => "Audit allowed access",
            "auditDeny" => "Audit denied access",
            string type => $"Uninterpreted action · {type}",
            _ => "Uninterpreted action"
        };
        var device = String(entry["$type"]) switch
        {
            "removableMedia" => "Removable media",
            "appleDevice" => "Apple device",
            "bluetoothDevice" => "Bluetooth device",
            "portableDevice" => "Portable device",
            "generic" => "Generic device",
            string type => type,
            _ => "See source"
        };
        var operations = string.Join(", ", Strings(entry["access"]));
        var details = new List<string> { operations.Length == 0 ? "See source" : operations, $"Entry type: {device}" };
        var options = string.Join(", ", Strings(enforcement?["options"]).Select(option => option switch
        {
            "send_event" => "Send event",
            "show_notification" => "Show notification",
            "disable_audit_allow" => "Disable allow auditing",
            "disable_audit_deny" => "Disable deny auditing",
            _ => option
        }));
        if (options.Length > 0)
            details.Add($"Options: {options}");
        return new(action, string.Join(Environment.NewLine, details));
    }

    private static PolicyInspectionField MacMatching(JsonNode? query, Func<string, string> groupLabel)
    {
        var lines = new List<string>();
        var needsReview = false;
        Describe(query, "");
        return new("Matching", string.Join(Environment.NewLine, lines), IsWarning: needsReview);

        void Describe(JsonNode? node, string indent)
        {
            if (node is JsonObject condition && String(condition["$type"]) is { } type)
            {
                var heading = type switch
                {
                    "all" or "and" => "All conditions",
                    "any" or "or" => "Any condition",
                    _ => null
                };
                if (heading is not null && condition["clauses"] is JsonArray { Count: > 0 } clauses)
                {
                    DescribeBranch(heading, clauses, indent);
                    return;
                }
                if (type == "not" && condition["query"] is JsonObject nested)
                {
                    DescribeBranch("Negate", [nested], indent);
                    return;
                }

                var label = type switch
                {
                    "primaryId" => "Primary device type",
                    "serialNumber" => "Serial number",
                    "vendorId" => "Vendor ID",
                    "productId" => "Product ID",
                    "encryption" => "Encryption",
                    "groupId" => "Policy group",
                    _ => null
                };
                if (label is not null && String(condition["value"]) is { } value)
                {
                    lines.Add($"{indent}{label}: {(type == "groupId" ? groupLabel(value) : value)}");
                    return;
                }
                lines.Add($"{indent}Review source for condition · {type}");
            }
            else
            {
                lines.Add($"{indent}Review source for this condition.");
            }
            needsReview = true;
        }

        void DescribeBranch(string heading, IEnumerable<JsonNode?> children, string indent)
        {
            lines.Add($"{indent}{heading} (");
            foreach (var child in children)
                Describe(child, indent + "  ");
            lines.Add($"{indent})");
        }
    }

    private static void AddReferences(List<PolicyInspectionField> fields, string label, IEnumerable<string> ids,
        Func<string, string> groupLabel)
    {
        var values = ids.Select(groupLabel).ToArray();
        if (values.Length > 0)
            fields.Add(new(label, string.Join(Environment.NewLine, values)));
    }

    private static IEnumerable<string> Strings(JsonNode? node) =>
        node is JsonArray array ? array.Select(String).OfType<string>() : [];

    private static string? String(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
