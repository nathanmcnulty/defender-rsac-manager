using System.Globalization;
using System.Xml.Linq;

namespace DeviceControl.Formats.Windows;

/// <summary>A paired Windows group and rule document with platform-specific validation.</summary>
public sealed class WindowsPolicy
{
    private readonly XDocument groups;
    private readonly XDocument rules;

    private WindowsPolicy(XDocument groups, XDocument rules)
    {
        this.groups = CheckRoot(groups, "Groups", "PolicyGroups");
        this.rules = CheckRoot(rules, "PolicyRules");
    }

    public static WindowsPolicy Import(string groupsXml, string rulesXml) =>
        new(PolicyXml.Parse(groupsXml), PolicyXml.Parse(rulesXml));

    public static WindowsPolicy CreateRemovableMediaWriteBlock()
    {
        var groupId = Guid.NewGuid().ToString("B");
        // Device write (2) and file-system write (16).
        const int denyWriteMask = 2 | 16;
        var groups = $"""
            <PolicyGroups>
              <Group Id="{groupId}" Type="Device">
                <Name>All removable media</Name>
                <MatchType>MatchAny</MatchType>
                <DescriptorIdList>
                  <PrimaryId>RemovableMediaDevices</PrimaryId>
                </DescriptorIdList>
              </Group>
            </PolicyGroups>
            """;
        var rules = $"""
            <PolicyRules>
              <PolicyRule Id="{Guid.NewGuid():B}">
                <Name>Block writes to removable media</Name>
                <IncludedIdList>
                  <GroupId>{groupId}</GroupId>
                </IncludedIdList>
                <Entry Id="{Guid.NewGuid():B}">
                  <Type>Deny</Type>
                  <Options>0</Options>
                  <AccessMask>{denyWriteMask}</AccessMask>
                </Entry>
              </PolicyRule>
            </PolicyRules>
            """;
        return Import(groups, rules);
    }

    public bool UsesLegacyGroupsRoot => groups.Root!.Name == "Groups";

    public (XDocument Groups, XDocument Rules) Snapshot() => (new(groups), new(rules));

    /// <summary>Apply edits to detached documents. Returns a new policy only if validation succeeds.</summary>
    public WindowsPolicy Edit(Action<XDocument, XDocument> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var (editedGroups, editedRules) = Snapshot();
        edit(editedGroups, editedRules);
        var candidate = new WindowsPolicy(new(editedGroups), new(editedRules));
        PolicyValidationException.ThrowIfInvalid(candidate.Validate());
        return candidate;
    }

    public (string GroupsXml, string RulesXml) Export()
    {
        PolicyValidationException.ThrowIfInvalid(Validate());
        return (PolicyXml.Write(groups), PolicyXml.Write(rules));
    }

    public IReadOnlyList<PolicyDiagnostic> Validate()
    {
        var diagnostics = new List<PolicyDiagnostic>();
        var groupIds = new HashSet<Guid>();
        var ruleIds = new HashSet<Guid>();
        var entryIds = new HashSet<Guid>();
        var dependencies = new Dictionary<Guid, (string Path, List<Guid> References)>();
        foreach (var group in groups.Root!.Elements("Group"))
        {
            var path = $"Groups.xml/Group[{(string?)group.Attribute("Id")}]";
            var id = ValidateId(group, path, groupIds, diagnostics);
            var references = ReadReferences(group.Elements("DescriptorIdList").Elements("GroupId"), path, diagnostics);
            if (id is { } groupId)
                dependencies[groupId] = (path, references);

            var match = group.Element("MatchType");
            var matchAttribute = group.Attribute("MatchType");
            if ((match is not null && matchAttribute is not null) ||
                group.Elements("MatchType").Skip(1).Any() ||
                (match?.Value ?? matchAttribute?.Value) is not
                    ("MatchAll" or "MatchAny" or "MatchExcludeAll" or "MatchExcludeAny"))
            {
                diagnostics.Add(new(path, "Expected one supported MatchType."));
            }

            if (group.Elements("DescriptorIdList").Count() != 1 ||
                group.Element("DescriptorIdList")?.HasElements != true)
            {
                diagnostics.Add(new(path, "Expected one nonempty DescriptorIdList."));
            }
        }

        foreach (var (path, references) in dependencies.Values)
            ValidateTargets(references, groupIds, path, diagnostics);

        CheckDependencyCycles(dependencies, diagnostics);

        foreach (var rule in rules.Root!.Elements("PolicyRule"))
        {
            var path = $"PolicyRules.xml/PolicyRule[{(string?)rule.Attribute("Id")}]";
            ValidateId(rule, path, ruleIds, diagnostics);
            foreach (var listName in new[] { "IncludedIdList", "ExcludedIdList" })
            {
                var lists = rule.Elements(listName);
                if (lists.Skip(1).Any())
                    diagnostics.Add(new(path, $"Expected at most one {listName}."));
                ValidateTargets(ReadReferences(lists.Elements("GroupId"), path, diagnostics), groupIds, path, diagnostics);
            }

            var entries = rule.Elements("Entry").ToArray();
            if (entries.Length == 0)
                diagnostics.Add(new(path, "Expected at least one Entry."));

            foreach (var entry in entries)
            {
                var entryPath = $"{path}/Entry[{(string?)entry.Attribute("Id")}]";
                ValidateId(entry, entryPath, entryIds, diagnostics);
                var conditions = entry.Elements("Parameters").Elements().Where(condition =>
                    condition.Name == "Network" || condition.Name == "VPNConnection" ||
                    condition.Name == "File" || condition.Name == "PrintJob");
                ValidateTargets(ReadReferences(conditions.Elements("GroupId"), entryPath, diagnostics),
                    groupIds, entryPath, diagnostics);
                if (ReadEntryType(entry) is not ("Allow" or "Deny" or "AuditAllowed" or "AuditDenied"))
                    diagnostics.Add(new(entryPath, "Expected a supported entry Type."));

                if (ReadAccessMask(entry) is null or 0)
                    diagnostics.Add(new(entryPath, "Invalid or missing AccessMask."));
                if (ReadUnsignedScalar(entry, "Options") is null)
                    diagnostics.Add(new(entryPath, "Invalid or missing Options."));
            }
        }

        return diagnostics;
    }

    public static string? ReadEntryType(XElement entry) => ReadScalar(entry, "Type");

    public static uint? ReadAccessMask(XElement entry) => ReadUnsignedScalar(entry, "AccessMask");

    private static uint? ReadUnsignedScalar(XElement parent, XName name) =>
        uint.TryParse(ReadScalar(parent, name), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private static XDocument CheckRoot(XDocument document, params string[] names)
    {
        if (document.Root is null || !names.Any(name => document.Root.Name == name) ||
            document.DocumentType is not null)
        {
            throw new FormatException($"Expected an XML document with root {string.Join(" or ", names)} and no doctype.");
        }

        return document;
    }

    private static string? ReadScalar(XElement parent, XName name)
    {
        var elements = parent.Elements(name).ToArray();
        return elements.Length == 1 && !elements[0].HasElements ? elements[0].Value.Trim() : null;
    }

    private static Guid? ValidateId(XElement element, string path, HashSet<Guid> ids,
        List<PolicyDiagnostic> diagnostics)
    {
        if (!TryId((string?)element.Attribute("Id"), out var id))
            diagnostics.Add(new(path, "Expected a nonempty GUID Id."));
        else if (!ids.Add(id))
            diagnostics.Add(new(path, $"Duplicate Id {id}."));
        else
            return id;

        return null;
    }

    private static bool TryId(string? value, out Guid id) =>
        (Guid.TryParseExact(value, "B", out id) || Guid.TryParseExact(value, "D", out id)) && id != Guid.Empty;

    private static List<Guid> ReadReferences(IEnumerable<XElement> elements, string path, List<PolicyDiagnostic> diagnostics)
    {
        var references = new List<Guid>();
        foreach (var reference in elements)
        {
            if (!reference.HasElements && TryId(reference.Value.Trim(), out var id))
                references.Add(id);
            else
                diagnostics.Add(new(path, "Expected a nonempty GUID in GroupId."));
        }

        return references;
    }

    private static void ValidateTargets(IEnumerable<Guid> references, HashSet<Guid> groups, string path,
        List<PolicyDiagnostic> diagnostics)
    {
        foreach (var reference in references.Where(reference => !groups.Contains(reference)))
            diagnostics.Add(new(path, $"Unknown group reference {reference}."));
    }

    private static void CheckDependencyCycles(Dictionary<Guid, (string Path, List<Guid> References)> dependencies,
        List<PolicyDiagnostic> diagnostics)
    {
        var incoming = dependencies.Keys.ToDictionary(id => id, _ => 0);
        foreach (var reference in dependencies.Values.SelectMany(group => group.References))
        {
            if (incoming.ContainsKey(reference))
                incoming[reference]++;
        }

        var pending = new Queue<Guid>(incoming.Where(pair => pair.Value == 0).Select(pair => pair.Key));
        var visited = 0;
        while (pending.TryDequeue(out var id))
        {
            visited++;
            foreach (var reference in dependencies[id].References)
            {
                if (incoming.ContainsKey(reference) && --incoming[reference] == 0)
                    pending.Enqueue(reference);
            }
        }

        if (visited != dependencies.Count)
            diagnostics.Add(new("Groups.xml", "Group dependencies contain a cycle."));
    }
}
