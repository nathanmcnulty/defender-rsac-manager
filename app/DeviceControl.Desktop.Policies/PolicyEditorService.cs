using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using DeviceControl.Formats;
using DeviceControl.Formats.MacOS;
using DeviceControl.Formats.Windows;

namespace DeviceControl.Desktop.Policies;

public enum PolicyPlatform { Windows, MacOS }
public enum PolicyFileFormat { WindowsXmlPair, MacJson, MacMobileConfig }
public enum PolicyItemKind { Group, Rule }

public sealed record PolicyFile(string Name, string Text);
public sealed record PolicyItem(PolicyItemKind Kind, int Index, string Id, string Name)
{
    public string DisplayName => $"{Kind} · {(string.IsNullOrEmpty(Name) ? "(unnamed)" : Name)} · {Id}";
}

public sealed record PolicyDetail(PolicyItem Item, bool CanRename, string? Include, string? Exclude, string Payload,
    IReadOnlyList<PolicyInspectionField> Inspection)
{
    public bool CanEdit => CanRename || Include is not null || Exclude is not null;
}
public sealed record PolicyEdit(string Name, string? Include, string? Exclude);
public sealed record PolicyReport(PolicyPlatform Platform, PolicyFileFormat? Format, int Groups, int Rules,
    IReadOnlyList<PolicyDiagnostic> Diagnostics)
{
    public bool CanExport => Format.HasValue && Diagnostics.Count == 0;
    public string? SourceReviewNote { get; init; }
    public string? MacDefaultEnforcement { get; init; }
    public IReadOnlyList<PolicyInspectionField> MacFeatureSettings { get; init; } = [];
}

public interface IPolicyReportSource
{
    PolicyReport Report { get; }
    event EventHandler? ReportChanged;
}

/// <summary>Local, single-session policy operations. Import and edit replace state only after parsing succeeds.</summary>
public sealed class PolicyEditorService(PolicyPlatform platform) : IPolicyReportSource
{
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };
    private WindowsPolicy? windows;
    private MacPolicy? mac;
    private MacMobileConfig? profile;
    private PolicyItem[] items = [];
    private ILookup<Guid?, PolicyItem> groupsById = Array.Empty<PolicyItem>().ToLookup(item => (Guid?)null);
    public PolicyPlatform Platform { get; } = platform is PolicyPlatform.Windows or PolicyPlatform.MacOS
        ? platform : throw new ArgumentOutOfRangeException(nameof(platform));

    public PolicyReport Report { get; private set; } = new(platform, null, 0, 0, []);

    /// <summary>Named Windows rules with a Deny entry in the current valid policy, in document order.</summary>
    public IReadOnlyList<PolicyItem> WindowsDenyRules { get; private set; } = [];
    public event EventHandler? ReportChanged;

    public void Import(PolicyFileFormat format, string primary, string? rulesXml = null)
    {
        if (format != PolicyFileFormat.WindowsXmlPair && rulesXml is not null)
            throw new ArgumentException("Only Windows import accepts a second file.", nameof(rulesXml));

        switch (Platform, format)
        {
            case (PolicyPlatform.Windows, PolicyFileFormat.WindowsXmlPair):
                windows = WindowsPolicy.Import(primary, rulesXml ?? throw new ArgumentNullException(nameof(rulesXml)));
                break;
            case (PolicyPlatform.MacOS, PolicyFileFormat.MacJson):
                mac = MacPolicy.Import(primary);
                profile = null;
                break;
            case (PolicyPlatform.MacOS, PolicyFileFormat.MacMobileConfig):
                profile = MacMobileConfig.Import(primary);
                mac = profile.Policy;
                break;
            default:
                throw new ArgumentException("The selected file format is unavailable for this platform.", nameof(format));
        }

        Refresh(format);
    }

    public bool UsesLegacyWindowsGroupsRoot => windows?.UsesLegacyGroupsRoot == true;

    public string ExportNormalizedWindowsGroupsXml()
    {
        if (windows is not { UsesLegacyGroupsRoot: true } legacy || !Report.CanExport)
            throw new InvalidOperationException("Select a valid Windows XML policy with a legacy Groups root.");

        return legacy.Edit((groups, _) => groups.Root!.Name = "PolicyGroups").Export().GroupsXml;
    }

    public IReadOnlyList<PolicyItem> Search(string? query)
    {
        var term = query?.Trim() ?? "";
        return items.Where(item => item.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public PolicyItem? DiagnosticItem(PolicyDiagnostic diagnostic)
    {
        if (Platform == PolicyPlatform.Windows)
        {
            var matches = items.Where(item => diagnostic.Location.StartsWith(item.Kind == PolicyItemKind.Group
                ? $"Groups.xml/Group[{item.Id}]"
                : $"PolicyRules.xml/PolicyRule[{item.Id}]", StringComparison.Ordinal)).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        var parts = diagnostic.Location.Split('/', 4);
        if (parts.Length < 3 || parts[0] != "$" || !int.TryParse(parts[2], out var index))
            return null;
        PolicyItemKind? kind = parts[1] switch
        {
            "groups" => PolicyItemKind.Group,
            "rules" => PolicyItemKind.Rule,
            _ => null
        };
        return items.FirstOrDefault(item => item.Kind == kind && item.Index == index);
    }

    public PolicyDetail Read(PolicyItem item)
    {
        RequireCurrent(item);
        return windows is not null ? ReadWindows(WindowsItem(windows.Snapshot(), item), item) : ReadMac(mac!.Snapshot(), item);
    }

    internal PolicyDetail[] ReadItems()
    {
        if (windows is not null)
        {
            var (groups, rules) = windows.Snapshot();
            var nodes = groups.Root!.Elements("Group").Concat(rules.Root!.Elements("PolicyRule"));
            return nodes.Zip(items, ReadWindows).ToArray();
        }

        var json = mac!.Snapshot();
        return items.Select(item => ReadMac(json, item)).ToArray();
    }

    private PolicyDetail ReadWindows(XElement node, PolicyItem item)
    {
        var names = node.Elements("Name").ToArray();
        return new(item, names.Length == 0 || names.Length == 1 && PlainText(names[0]),
            ReadXmlRefs(node, item.Kind, "IncludedIdList"),
            ReadXmlRefs(node, item.Kind, "ExcludedIdList"), node.ToString(),
            PolicyInspection.Windows(node, item.Kind, GroupLabel));
    }

    private PolicyDetail ReadMac(JsonObject snapshot, PolicyItem item)
    {
        var json = JsonItems(snapshot, item.Kind)[item.Index];
        var obj = json as JsonObject;
        return new(item, obj is not null && (!obj.ContainsKey("name") || JsonString(obj["name"]) is not null),
            ReadJsonRefs(obj, item.Kind, "includeGroups"), ReadJsonRefs(obj, item.Kind, "excludeGroups"),
            json?.ToJsonString(PrettyJson) ?? "null", PolicyInspection.Mac(obj, item.Kind, GroupLabel));
    }

    private string GroupLabel(string id)
    {
        if (!Guid.TryParse(id, out var reference))
            return $"Invalid group ID · {id}";
        var matches = groupsById[reference].Take(2).ToArray();
        return matches.Length switch
        {
            0 => $"Unresolved group · {id}",
            1 when !string.IsNullOrWhiteSpace(matches[0].Name) => $"{matches[0].Name} · {id}",
            1 => $"Unnamed group · {id}",
            _ => $"Ambiguous group ID · {id}"
        };
    }

    public void Apply(PolicyItem item, PolicyEdit edit)
    {
        var detail = Read(item);
        if ((!detail.CanRename && edit.Name != item.Name) ||
            (detail.Include is null && edit.Include is not null) ||
            (detail.Exclude is null && edit.Exclude is not null))
        {
            throw new InvalidOperationException("The edit would overwrite a field with unsupported content.");
        }

        if (windows is not null)
        {
            windows = windows.Edit((groups, rules) =>
            {
                var node = WindowsItem((groups, rules), item);
                if (edit.Name != item.Name)
                    node.SetElementValue("Name", edit.Name);
                WriteXmlRefs(node, "IncludedIdList", detail.Include, edit.Include);
                WriteXmlRefs(node, "ExcludedIdList", detail.Exclude, edit.Exclude);
            });
        }
        else
        {
            void Update(JsonObject snapshot)
            {
                if (JsonItems(snapshot, item.Kind)[item.Index] is not JsonObject obj)
                    return;

                if (edit.Name != item.Name)
                    obj["name"] = edit.Name;
                WriteJsonRefs(obj, "includeGroups", detail.Include, edit.Include);
                WriteJsonRefs(obj, "excludeGroups", detail.Exclude, edit.Exclude);
            }

            EditMacPolicy(Update);
        }

        Refresh(Report.Format!.Value);
    }

    public string AddInventoryGroup(string name, UsbInventoryMatch match)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(match);
        if (windows is not null)
            return AddWindowsInventoryGroup(name, new WindowsInventoryMatch(match));
        if (!Report.CanExport)
            throw new InvalidOperationException("Select a policy that passes offline checks.");

        var id = Guid.NewGuid().ToString("D");
        var group = new JsonObject
        {
            ["$type"] = "device",
            ["id"] = id,
            ["name"] = name.Trim(),
            ["query"] = new JsonObject
            {
                ["$type"] = "all",
                ["clauses"] = new JsonArray(
                    Clause("primaryId", "removable_media_devices"),
                    Clause("vendorId", match.VendorId),
                    Clause("productId", match.ProductId),
                    Clause("serialNumber", match.SerialNumber))
            }
        };
        EditMacPolicy(policy => policy["groups"]!.AsArray().Add(group));
        Refresh(Report.Format!.Value);
        return id;

        static JsonObject Clause(string type, string value) => new() { ["$type"] = type, ["value"] = value };
    }

    private void EditMacPolicy(Action<JsonObject> edit)
    {
        if (profile is not null)
        {
            profile = profile.EditPolicy(edit);
            mac = profile.Policy;
        }
        else
        {
            mac = mac!.Edit(edit);
        }
    }

    public string AddWindowsInventoryGroup(string name, WindowsInventoryMatch match)
    {
        if (windows is null || !Report.CanExport)
            throw new InvalidOperationException("Select a Windows policy that passes offline checks.");
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(match);
        XmlConvert.VerifyXmlChars(name);
        var id = Guid.NewGuid().ToString("B");
        windows = windows.Edit((groups, _) => groups.Root!.Add(
            new XElement("Group", new XAttribute("Id", id), new XElement("Name", name.Trim()),
                new XElement("MatchType", "MatchAll"),
                new XElement("DescriptorIdList",
                    new XElement("PrimaryId", WindowsInventoryMatch.PrimaryId),
                    new XElement("VID_PID", match.VendorProduct),
                    new XElement("SerialNumberId", match.SerialNumber)))));
        Refresh(PolicyFileFormat.WindowsXmlPair);
        return id;
    }

    public IReadOnlyList<PolicyFile> Export(PolicyFileFormat format, string? profileIdentifier = null,
        string? profileDisplayName = null)
    {
        if (!Report.CanExport)
            throw new InvalidOperationException("Load a policy and resolve validation issues before exporting.");

        switch (format)
        {
            case PolicyFileFormat.WindowsXmlPair when windows is not null:
                var (groups, rules) = windows.Export();
                return [new("Groups.xml", groups), new("PolicyRules.xml", rules)];
            case PolicyFileFormat.MacJson when mac is not null && profile is null:
                return [new("DeviceControl.json", mac.Export())];
            case PolicyFileFormat.MacMobileConfig when mac is not null:
                var output = profile ?? MacMobileConfig.Create(mac,
                    profileIdentifier ?? "", profileDisplayName ?? "");
                return [new("DeviceControl.mobileconfig", output.Export())];
            default:
                throw new InvalidOperationException("This export format would discard source content or change platforms.");
        }
    }

    private void Refresh(PolicyFileFormat format)
    {
        var diagnostics = windows?.Validate() ?? mac!.Validate();
        string? sourceReviewNote = null;
        string? macDefaultEnforcement = null;
        IReadOnlyList<PolicyInspectionField> macFeatureSettings = [];
        if (windows is not null)
        {
            var (groups, rules) = windows.Snapshot();
            var filesToReview = new List<string>();
            if (HasUninspectedRootContent(groups.Root!, "Group"))
                filesToReview.Add("Groups.xml");
            if (HasUninspectedRootContent(rules.Root!, "PolicyRule"))
                filesToReview.Add("PolicyRules.xml");
            if (filesToReview.Count > 0)
                sourceReviewNote = $"Review the full XML in {string.Join(" and ", filesToReview)}. Some root-level content is outside the inspector.";

            var ruleNodes = rules.Root!.Elements("PolicyRule");
            var ruleItems = XmlRows(ruleNodes, PolicyItemKind.Rule).ToArray();
            items = XmlRows(groups.Root!.Elements("Group"), PolicyItemKind.Group).Concat(ruleItems).ToArray();
            WindowsDenyRules = diagnostics.Count == 0
                ? Array.AsReadOnly(ruleItems.Zip(ruleNodes)
                    .Where(pair => !string.IsNullOrWhiteSpace(pair.First.Name) &&
                        pair.Second.Elements("Entry").Any(entry => WindowsPolicy.ReadEntryType(entry) == "Deny"))
                    .Select(pair => pair.First).ToArray())
                : [];
        }
        else
        {
            var json = mac!.Snapshot();
            if (diagnostics.Count == 0)
            {
                var settings = json["settings"] as JsonObject;
                var global = settings?["global"] as JsonObject;
                macFeatureSettings = PolicyInspection.MacFeatureSettings(settings?["features"] as JsonObject);
                macDefaultEnforcement = JsonString(global?["defaultEnforcement"]) switch
                {
                    "allow" => "Allow",
                    "deny" => "Deny",
                    _ => "Unspecified"
                };
            }
            items = JsonRows(json, PolicyItemKind.Group).Concat(JsonRows(json, PolicyItemKind.Rule)).ToArray();
        }

        groupsById = items.Where(item => item.Kind == PolicyItemKind.Group)
            .ToLookup(item => Guid.TryParse(item.Id, out var id) ? (Guid?)id : null);
        Report = new(Platform, format, items.Count(item => item.Kind == PolicyItemKind.Group),
            items.Count(item => item.Kind == PolicyItemKind.Rule), Array.AsReadOnly(diagnostics.ToArray()))
        {
            SourceReviewNote = sourceReviewNote,
            MacDefaultEnforcement = macDefaultEnforcement,
            MacFeatureSettings = macFeatureSettings
        };
        ReportChanged?.Invoke(this, EventArgs.Empty);
    }

    private static bool HasUninspectedRootContent(XElement root, XName inspectedItem) =>
        root.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration) ||
        root.Nodes().Any(node => node switch
        {
            XElement element => element.Name != inspectedItem,
            XText text => !string.IsNullOrWhiteSpace(text.Value),
            _ => false
        });

    private void RequireCurrent(PolicyItem item)
    {
        if (!items.Any(current => ReferenceEquals(current, item)))
            throw new InvalidOperationException("Select an item from the current policy.");
    }

    private static IEnumerable<PolicyItem> XmlRows(IEnumerable<XElement> nodes, PolicyItemKind kind) =>
        nodes.Select((node, index) => new PolicyItem(kind, index,
            (string?)node.Attribute("Id") ?? "", node.Element("Name")?.Value ?? ""));

    private static IEnumerable<PolicyItem> JsonRows(JsonObject policy, PolicyItemKind kind) =>
        JsonItems(policy, kind).Select((node, index) => new PolicyItem(kind, index,
            JsonString((node as JsonObject)?["id"]) ?? "", JsonString((node as JsonObject)?["name"]) ?? ""));

    private static JsonArray JsonItems(JsonObject policy, PolicyItemKind kind) =>
        policy[kind == PolicyItemKind.Group ? "groups" : "rules"] as JsonArray ?? [];

    private static XElement WindowsItem((XDocument Groups, XDocument Rules) documents, PolicyItem item) =>
        (item.Kind == PolicyItemKind.Group
            ? documents.Groups.Root!.Elements("Group")
            : documents.Rules.Root!.Elements("PolicyRule")).ElementAt(item.Index);

    private static bool PlainText(XElement element) =>
        !element.HasAttributes && element.Nodes().All(node => node is XText and not XCData);

    private static string? ReadXmlRefs(XElement node, PolicyItemKind kind, string field)
    {
        if (kind != PolicyItemKind.Rule)
            return null;
        var lists = node.Elements(field).ToArray();
        if (lists.Length == 0)
            return "";
        var list = lists[0];
        if (lists.Length > 1 || list.HasAttributes || list.Nodes().Any(child => child switch
            {
                XElement element => element.Name != "GroupId" || !PlainText(element),
                XText text when text is not XCData => !string.IsNullOrWhiteSpace(text.Value),
                _ => true
            }))
        {
            return null;
        }

        return string.Join(", ", list.Elements().Select(element => element.Value.Trim()));
    }

    private static string? ReadJsonRefs(JsonObject? node, PolicyItemKind kind, string field)
    {
        if (kind != PolicyItemKind.Rule || node is null)
            return null;
        if (!node.ContainsKey(field))
            return "";
        return node[field] is JsonArray array && array.All(value => JsonString(value) is not null)
            ? string.Join(", ", array.Select(JsonString))
            : null;
    }

    private static string? JsonString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static string[] ParseGroupReferences(string text) =>
        text.Split([',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void WriteXmlRefs(XElement node, string field, string? before, string? after)
    {
        if (after is null || ParseGroupReferences(after).SequenceEqual(ParseGroupReferences(before ?? "")))
            return;
        var list = node.Element(field);
        if (list is null)
        {
            list = new XElement(field);
            var anchor = field == "IncludedIdList" ? node.Element("ExcludedIdList") : null;
            anchor ??= node.Element("Entry");
            if (anchor is null)
                node.Add(list);
            else
                anchor.AddBeforeSelf(list);
        }

        list.ReplaceNodes(ParseGroupReferences(after).Select(id => new XElement("GroupId", id)));
    }

    private static void WriteJsonRefs(JsonObject node, string field, string? before, string? after)
    {
        if (after is not null && !ParseGroupReferences(after).SequenceEqual(ParseGroupReferences(before ?? "")))
            node[field] = new JsonArray(ParseGroupReferences(after).Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
    }
}
