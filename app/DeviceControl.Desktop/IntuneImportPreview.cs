using System.Text;
using System.Text.Json;
using DeviceControl.Desktop.Policies;
using DeviceControl.Intune;
using DeviceControl.Intune.Bridge;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed class IntuneImportPreview
{
    private const int MaxFixtureBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string? mobileconfig;
    private readonly string? name;

    private IntuneImportPreview(string summary, string? mobileconfig = null, string? name = null)
    {
        Summary = summary;
        this.mobileconfig = mobileconfig;
        this.name = name;
    }

    internal string Summary { get; }
    internal bool CanImport => mobileconfig is not null;

    internal ProjectPolicy ImportMac(OfflinePolicies policies, bool confirmed)
    {
        if (!confirmed || mobileconfig is null)
            throw new InvalidOperationException("Confirm an eligible macOS preview before importing.");
        return policies.Import(Platform.MacOS, PolicyFileFormat.MacMobileConfig, name!, mobileconfig, null);
    }

    internal static async Task<IntuneImportPreview> ReadFixtureAsync(Stream stream, Platform platform)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(buffer)) != 0)
        {
            if (count > MaxFixtureBytes - bytes.Length)
                throw new InvalidDataException("Intune fixture exceeds the size limit.");
            bytes.Write(buffer, 0, count);
        }
        bytes.Position = 0;
        using var document = await JsonDocument.ParseAsync(bytes);
        var root = document.RootElement;
        var propertyNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!propertyNames.Add(property.Name))
                throw new InvalidDataException("Intune fixture has duplicate top-level properties.");
        }

        if (root.GetProperty("version").GetInt32() != 1 ||
            !Guid.TryParseExact(Required(root, "tenantId"), "D", out var tenantId) || tenantId == Guid.Empty)
            throw new InvalidDataException("Expected a version 1 fixture with a tenant GUID.");

        var tenant = new TenantScope(tenantId.ToString("D"));
        var id = Required(root, "resourceId");
        if (id.Length > 128 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new InvalidDataException("Invalid fixture resource ID.");

        var responses = root.GetProperty("responses").EnumerateObject()
            .ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal);
        var bridge = new IntuneBridge(tenant, (_, uri, _) =>
        {
            if (!responses.TryGetValue(uri.PathAndQuery, out var response) ||
                response.ValueKind != JsonValueKind.Object || response.TryGetProperty("@odata.nextLink", out _))
                throw new InvalidDataException("Expected a complete fixture response for the requested path.");
            return Task.FromResult(response);
        });

        var source = $"Source: Local Intune fixture (tenant and confirmation values supplied by the file)\n" +
            $"Tenant: {tenant.TenantId}\nResource ID: {id}\n";
        const string targeting = "Effective targeting is unknown, including group membership, filter results, and delivery.";
        switch (Required(root, "kind"))
        {
            case "macCustomConfiguration" when platform == Platform.MacOS:
            {
                var (_, profile) = await bridge.ImportMacAsync(tenant, id);
                var title = Required(profile.Resource, "displayName");
                var xml = Utf8.GetString(profile.Payload);
                var candidate = new ProjectPolicy(Guid.NewGuid(), title, Platform.MacOS,
                    nameof(PolicyFileFormat.MacMobileConfig), xml, null);
                var report = OfflinePolicies.Read(candidate).Report;
                if (!report.CanExport)
                    throw new InvalidDataException("The macOS policy failed offline validation.");

                return new(source + $"Type: {Required(profile.Resource, "@odata.type")}\nName: {title}\n" +
                    $"Payload file: {Required(profile.Resource, "payloadFileName")}\n" +
                    $"Scope tag IDs: {Metadata(profile.Resource, "roleScopeTagIds")}\n" +
                    $"Deployment channel: {Metadata(profile.Resource, "deploymentChannel")}\n" +
                    $"Assignments ({profile.Assignments.Count}):\n{JsonSerializer.Serialize(profile.Assignments, Pretty)}\n\n" +
                    targeting + $"\n\nmacOS policy: {report.Groups} groups, {report.Rules} rules. " +
                    "Confirm to add the full mobileconfig to the open local project. Save the project to keep it.",
                    xml, title);
            }
            case "windowsProfile" when platform == Platform.Windows:
            {
                var template = Required(root, "confirmedTemplateId");
                var (_, profile) = await bridge.ImportWindowsProfileAsync(tenant, id, template);
                return new(source + $"Confirmed template ID: {template}\n" +
                    $"Scope tag IDs: {Metadata(profile.Resource, "roleScopeTagIds")}\n" +
                    $"Settings: {profile.Settings.Count}\nAssignments: {profile.Assignments.Count}\n" +
                    targeting + " Reusable reference slots and Windows XML mapping are unknown.\n\n" +
                    "Native Windows profile snapshot:\n" + JsonSerializer.Serialize(profile, Pretty));
            }
            case "windowsReusableGroup" when platform == Platform.Windows:
            {
                var definition = Required(root, "confirmedDefinitionId");
                _ = await bridge.ImportWindowsGroupAsync(tenant, id, definition);
                var (_, impact) = await bridge.ImportImpactAsync(tenant, id);
                var consumers = impact.ReferencingProfiles.Select(profile =>
                    $"{Required(profile.Resource, "id")} · Template ID: {Template(profile.Resource)} · " +
                    $"Scope tag IDs: {Metadata(profile.Resource, "roleScopeTagIds")} · Assignments: {profile.Assignments.Count}");
                return new(source + $"Confirmed definition ID: {definition}\n" +
                    $"Scope tag IDs: {Metadata(impact.Group, "roleScopeTagIds")}\n" +
                    $"Reported referencing profiles ({impact.ReferencingProfiles.Count}):\n" +
                    string.Join("\n", consumers) + "\n\n" + targeting +
                    " Reference slots, effective rule impact, and Windows XML mapping are unknown.\n\n" +
                    "Native reusable setting and referencing profile snapshots:\n" + JsonSerializer.Serialize(impact, Pretty));
            }
            default:
                throw new InvalidDataException("Fixture kind does not match the active platform.");
        }
    }

    private static string Required(JsonElement item, string field) =>
        item.GetProperty(field).GetString() is { } value && !string.IsNullOrWhiteSpace(value)
            ? value : throw new InvalidDataException("Missing fixture metadata.");

    private static string Metadata(JsonElement item, string field) =>
        item.TryGetProperty(field, out var data) && data.ValueKind != JsonValueKind.Null
            ? data.GetRawText() : "Unknown (not supplied)";

    private static string Template(JsonElement resource) =>
        resource.TryGetProperty("templateReference", out var template) && template.ValueKind == JsonValueKind.Object
            ? Metadata(template, "templateId") : "Unknown (not supplied)";
}
