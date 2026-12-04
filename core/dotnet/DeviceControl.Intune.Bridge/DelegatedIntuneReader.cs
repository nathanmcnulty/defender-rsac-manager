using System.Text.Json;
using DeviceControl.Graph;
using DeviceControl.Intune;
using DeviceControl.Intune.Adapters;
using Mac = DeviceControl.Intune.Adapters.MacCustomConfigurationAdapter;
using Windows = DeviceControl.Intune.Adapters.WindowsDeviceControlAdapter;

namespace DeviceControl.Intune.Bridge;

/// <summary>Maps bridge reads to the existing tenant-bound, typed Graph operations.</summary>
public sealed class DelegatedIntuneReader
{
    private static readonly (Func<string, Uri> Endpoint, GraphOperation Operation, bool Collection)[] Routes =
    [
        (Windows.Profile, GraphOperation.ReadWindowsProfile, false),
        (id => Windows.ProfileSettings(id).Endpoint, GraphOperation.ReadWindowsProfileSettings, true),
        (id => Windows.ProfileAssignments(id).Endpoint, GraphOperation.ReadWindowsProfileAssignments, true),
        (Windows.Group, GraphOperation.ReadWindowsReusableGroup, false),
        (id => Windows.References(id).Endpoint, GraphOperation.ListReferencingProfiles, true),
        (Mac.Profile, GraphOperation.ReadMacCustomConfiguration, false),
        (id => Mac.Assignments(id).Endpoint, GraphOperation.ReadMacCustomConfigurationAssignments, true)
    ];

    private readonly TenantScope tenant;
    private readonly Guid tenantId;
    private readonly IGraphTransport transport;

    public DelegatedIntuneReader(TenantScope tenant, IGraphTransport transport)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(transport);
        if (!Guid.TryParseExact(tenant.TenantId, "D", out tenantId) || tenantId == Guid.Empty ||
            !string.Equals(tenant.TenantId, tenantId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected an explicit Graph tenant GUID.", nameof(tenant));

        this.tenant = tenant;
        this.transport = transport;
    }

    public async Task<WindowsProfile> ReadWindowsProfileAsync(TenantScope scope, string id, CancellationToken ct)
    {
        RequireTenant(scope, ct);
        if (!IsResourceId(id))
            throw new ArgumentException("Unsupported Intune resource ID.", nameof(id));
        var profile = Windows.Profile(id);
        var settings = Windows.ProfileSettings(id).Endpoint;
        var assignments = Windows.ProfileAssignments(id).Endpoint;
        var bundle = await transport.SendAsync(new(tenantId, GraphOperation.ReadWindowsProfileBundle, id), ct)
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        if (!HasUniqueFields(bundle))
            throw new InvalidDataException("Invalid Graph profile bundle.");

        // Replay only the three completed responses through the existing profile schema checks.
        var responses = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [profile.OriginalString] = ReadBody(bundle, "profile", collection: false),
            [settings.OriginalString] = ReadBody(bundle, "settings", collection: true),
            [assignments.OriginalString] = ReadBody(bundle, "assignments", collection: true)
        };
        var result = await Windows.ReadProfileAsync((endpoint, cancellation) =>
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(responses[endpoint.OriginalString]);
        }, id, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return result;
    }

    public async Task<JsonElement> GetAsync(TenantScope scope, Uri endpoint, CancellationToken ct)
    {
        RequireTenant(scope, ct);

        // Compare the original URI to the adapter's canonical route. URI normalization alone
        // would accept aliases such as dot segments, explicit ports, and escaped characters.
        if (endpoint.IsAbsoluteUri && endpoint.Segments is [_, _, _, _, var id, ..] &&
            id.TrimEnd('/') is var resourceId && IsResourceId(resourceId))
        {
            foreach (var route in Routes)
            {
                if (!string.Equals(endpoint.OriginalString, route.Endpoint(resourceId).OriginalString,
                        StringComparison.Ordinal))
                    continue;

                var body = await transport.SendAsync(new GraphRequest(tenantId, route.Operation, resourceId), ct)
                    .ConfigureAwait(false);
                // The helper owns pagination and returns a complete envelope for a collection.
                return ValidateBody(body, route.Collection);
            }
        }

        throw new ArgumentException("Unsupported Intune read endpoint.", nameof(endpoint));
    }

    private void RequireTenant(TenantScope scope, CancellationToken ct)
    {
        if (scope != tenant)
            throw new InvalidOperationException("The requested tenant does not match the reader binding.");
        ct.ThrowIfCancellationRequested();
    }

    private static bool IsResourceId(string? id) => id is { Length: >= 1 and <= 128 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static JsonElement ReadBody(JsonElement bundle, string key, bool collection)
    {
        if (!bundle.TryGetProperty(key, out var body))
            throw new InvalidDataException("Incomplete Graph profile bundle.");
        return ValidateBody(body, collection);
    }

    private static JsonElement ValidateBody(JsonElement body, bool collection)
    {
        if (body.ValueKind != JsonValueKind.Object ||
            (collection && (!HasUniqueFields(body) || !body.TryGetProperty("value", out var rows) ||
                            rows.ValueKind != JsonValueKind.Array)) ||
            body.TryGetProperty("@odata.nextLink", out _))
            throw new InvalidDataException("Unexpected typed Graph response.");
        return body;
    }

    private static bool HasUniqueFields(JsonElement body)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        return body.ValueKind == JsonValueKind.Object &&
            body.EnumerateObject().All(field => fields.Add(field.Name));
    }
}
