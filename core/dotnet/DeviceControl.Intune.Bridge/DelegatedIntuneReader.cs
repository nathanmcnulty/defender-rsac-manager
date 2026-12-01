using System.Text.Json;
using DeviceControl.Graph;
using DeviceControl.Intune;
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

    public async Task<JsonElement> GetAsync(TenantScope scope, Uri endpoint, CancellationToken ct)
    {
        if (scope != tenant)
            throw new InvalidOperationException("The requested tenant does not match the reader binding.");
        ct.ThrowIfCancellationRequested();

        // Compare the original URI to the adapter's canonical route. URI normalization alone
        // would accept aliases such as dot segments, explicit ports, and escaped characters.
        if (endpoint.IsAbsoluteUri && endpoint.Segments is [_, _, _, _, var id, ..] &&
            id.TrimEnd('/') is { Length: >= 1 and <= 128 } resourceId &&
            resourceId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            foreach (var route in Routes)
            {
                if (!string.Equals(endpoint.OriginalString, route.Endpoint(resourceId).OriginalString,
                        StringComparison.Ordinal))
                    continue;

                var body = await transport.SendAsync(new GraphRequest(tenantId, route.Operation, resourceId), ct)
                    .ConfigureAwait(false);
                // The helper owns pagination and returns a complete envelope for a collection.
                if (body.ValueKind != JsonValueKind.Object || body.TryGetProperty("@odata.nextLink", out _) ||
                    (route.Collection && (!body.TryGetProperty("value", out var rows) ||
                                          rows.ValueKind != JsonValueKind.Array)))
                    throw new InvalidDataException("Unexpected typed Graph response.");
                return body;
            }
        }

        throw new ArgumentException("Unsupported Intune read endpoint.", nameof(endpoint));
    }
}
