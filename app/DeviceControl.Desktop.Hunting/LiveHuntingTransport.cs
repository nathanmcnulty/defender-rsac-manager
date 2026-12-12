using System.Net;
using System.Text.Json;
using DeviceControl.Graph;
using DeviceControl.Hunting;

namespace DeviceControl.Desktop.Hunting;

internal sealed class LiveHuntingTransport(Guid tenantId, IGraphTransport graph) : IHuntingTransport
{
    internal const string HelperName = "Invoke-DeviceControlGraph.ps1";

    internal static GraphHuntingClient CreateClient(Guid tenant, string executable, string helper) =>
        new(new LiveHuntingTransport(tenant, new PowerShellGraphTransport(executable, helper)));

    public async Task<HuntingResponse> SendAsync(HuntingRequest request, CancellationToken cancellationToken)
    {
        using var body = JsonDocument.Parse(request.Body);
        var fields = body.RootElement;
        var response = await graph.SendAsync(new(tenantId, GraphOperation.RunHuntingQuery,
            Query: fields.GetProperty(nameof(HuntingQuery.Query)).GetString(),
            Timespan: fields.TryGetProperty(nameof(HuntingQuery.Timespan), out var interval) ? interval.GetString() : null),
            cancellationToken).ConfigureAwait(false);
        return new(HttpStatusCode.OK, response.GetRawText(), $"Live Microsoft Graph · Tenant {tenantId:D}");
    }
}
