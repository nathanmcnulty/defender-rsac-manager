using System.Xml.Linq;
using DeviceControl.Desktop.Policies;
using DeviceControl.Formats.Windows;
using DeviceControl.Hunting;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed record ReviewedMediaProposal(ProjectPolicy Copy, string Preview)
{
    internal static ReviewedMediaProposal Create(ProjectPolicy baseline, ProjectDenyDraft draft)
    {
        if (draft.PolicyId != baseline.Id || draft.Provenance?.PolicySha256 != OfflinePolicies.PolicyDigest(baseline))
            throw new InvalidOperationException("Review the deny event again in Hunting against the current policy revision.");
        if (baseline.Platform != Platform.Windows || baseline.Format != "WindowsXmlPair" || baseline.Secondary is null)
            throw new InvalidOperationException("Choose a Windows XML policy and review its deny event in Hunting.");

        var path = draft.Identifier;
        var parts = path.Split('\\');
        if (draft.IdentifierKind != nameof(IdentifierKind.InstancePath) || draft.Product is not null ||
            parts.Length != 3 || parts[0].ToUpperInvariant() is not ("USB" or "USBSTOR") ||
            parts.Skip(1).Any(part => part.Length == 0 || !part.Any(char.IsAsciiLetterOrDigit) ||
                part.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('&' or '_' or '-' or '.'))))
        {
            throw new InvalidOperationException("Review a deny event with a complete literal USB or USBSTOR MediaInstanceId. " +
                "A serial number, model identifier, partial path, or wildcard cannot identify the reviewed device instance.");
        }

        // Hunting records the operation family. Each supported mask covers exactly that family
        // at the disk and file-system layers, with no bits for any other operation.
        var (mask, layers) = draft.Operation switch
        {
            nameof(DeniedOperation.Read) => (9u, "disk 1 + file system 8"),
            nameof(DeniedOperation.Write) => (18u, "disk 2 + file system 16"),
            nameof(DeniedOperation.Execute) => (36u, "disk 4 + file system 32"),
            _ => throw new InvalidOperationException("Review a Windows Read, Write, or Execute deny event in Hunting.")
        };

        var source = WindowsPolicy.Import(baseline.Primary, baseline.Secondary);
        var diagnostics = source.Validate();
        if (diagnostics.Count > 0)
            throw new InvalidOperationException("Resolve Windows policy validation errors before proposing an exception.");

        var groupId = Guid.NewGuid().ToString("B");
        var candidate = source.Edit((groups, rules) =>
        {
            var matches = rules.Root!.Elements("PolicyRule").Where(item => item.Elements("Name").Any(name =>
                string.Equals(name.Value.Trim(), draft.ObservedPolicyName, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (matches.Length != 1 || !Guid.TryParse(draft.RuleId, out var ruleId) ||
                Guid.Parse(matches[0].Attribute("Id")!.Value) != ruleId)
                throw new InvalidOperationException("The observed rule name and ID must identify one rule. Resolve duplicate names or review the correct rule in Hunting.");

            var rule = matches[0];
            var include = rule.Element("IncludedIdList");
            var exclude = rule.Element("ExcludedIdList");
            var entry = rule.Element("Entry");
            if (!Plain(rule, "Id") || !Children(rule, "Name", "IncludedIdList", "ExcludedIdList", "Entry") ||
                !Scalar(rule, "Name") || include is null || !Plain(include) || !Children(include, "GroupId") ||
                !Scalar(include, "GroupId") || (exclude is not null && (!Plain(exclude) || !Children(exclude))) ||
                entry is null || !Plain(entry, "Id") || !Children(entry, "Type", "Options", "AccessMask") ||
                !Scalar(entry, "Type") || !Scalar(entry, "Options") || !Scalar(entry, "AccessMask") ||
                WindowsPolicy.ReadEntryType(entry) != "Deny" || entry.Element("Options")!.Value.Trim() != "0")
                throw new InvalidOperationException("Choose a simple rule with one included removable-media group, no exclusions, " +
                    "and exactly one unconditional Deny entry with Options 0.");

            if (WindowsPolicy.ReadAccessMask(entry) != mask)
                throw new InvalidOperationException($"Choose a rule that denies only {draft.Operation} with AccessMask {mask} ({layers}). " +
                    "An exclusion applies to every entry and access bit on its rule.");

            var includedId = Guid.Parse(include.Element("GroupId")!.Value);
            var group = groups.Root!.Elements("Group").Single(item => Guid.Parse(item.Attribute("Id")!.Value) == includedId);
            var descriptors = group.Element("DescriptorIdList");
            if (!Plain(group, "Id", "Type", "MatchType") || !Children(group, "Name", "MatchType", "DescriptorIdList") ||
                (string?)group.Attribute("Type") is not (null or "Device") ||
                (group.Element("MatchType")?.Value ?? (string?)group.Attribute("MatchType")) is not ("MatchAll" or "MatchAny") ||
                (group.Element("MatchType") is not null && !Scalar(group, "MatchType")) ||
                descriptors is null || !Plain(descriptors) || !Children(descriptors, "PrimaryId") ||
                !Scalar(descriptors, "PrimaryId") || descriptors.Element("PrimaryId")!.Value != WindowsInventoryMatch.PrimaryId)
                throw new InvalidOperationException("Choose a rule whose included group matches only PrimaryId RemovableMediaDevices. " +
                    "The reviewed instance must be provably in scope before it can be excluded.");

            groups.Root!.Add(new XElement("Group", new XAttribute("Id", groupId),
                new XElement("Name", "Reviewed removable-media instance"),
                new XElement("MatchType", "MatchAll"),
                new XElement("DescriptorIdList",
                    new XElement("PrimaryId", WindowsInventoryMatch.PrimaryId),
                    new XElement("InstancePathId", path))));
            if (exclude is null)
            {
                exclude = new XElement("ExcludedIdList");
                include.AddAfterSelf(exclude);
            }
            exclude.Add(new XElement("GroupId", groupId));
        });
        var (primary, secondary) = candidate.Export();
        var copy = baseline with
        {
            Id = Guid.NewGuid(), Name = $"{baseline.Name.Trim()} (reviewed exception)", Primary = primary, Secondary = secondary
        };
        return new(copy,
            $"Source policy · {baseline.Name} ({baseline.Id})\n" +
            $"Affected rule · {draft.ObservedPolicyName} ({draft.RuleId})\n" +
            $"Reviewed operation · {draft.Operation}, AccessMask {mask} ({layers})\n\n" +
            $"Add one MatchAll group and reference it in this rule’s ExcludedIdList. Both criteria must match.\n" +
            $"PrimaryId · {WindowsInventoryMatch.PrimaryId}\nInstancePathId · {path}\n\n" +
            "This changes one rule in a separate local working copy. Endpoint policy may still deny the operation.");
    }

    private static bool Plain(XElement element, params string[] attributes) =>
        element.Attributes().All(attribute => attributes.Any(name => attribute.Name == name));

    private static bool Children(XElement element, params string[] names) =>
        element.Elements().All(child => names.Any(name => child.Name == name)) &&
        element.Elements().GroupBy(child => child.Name).All(items => items.Count() == 1) &&
        element.Nodes().All(node => node is XElement or XComment || node is XText text && string.IsNullOrWhiteSpace(text.Value));

    private static bool Scalar(XElement element, string name) =>
        element.Element(name) is { HasElements: false, HasAttributes: false } value &&
        value.Nodes().All(node => node is XText);
}
