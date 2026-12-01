using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DeviceControl.Graph;

public enum GraphOperation
{
    RunHuntingQuery,
    ListWindowsProfiles,
    ReadWindowsProfile,
    ReadWindowsProfileSettings,
    ReadWindowsProfileAssignments,
    ReadWindowsReusableGroup,
    ListReferencingProfiles,
    ReadMacCustomConfiguration,
    ReadMacCustomConfigurationAssignments
}

public sealed record GraphRequest(Guid TenantId, GraphOperation Operation,
    string? ResourceId = null, string? Query = null, string? Timespan = null);

public enum GraphFailure { InvalidRequest, Unavailable, AuthenticationFailed, GraphRejected, RequestFailed, ProtocolError }

public sealed class GraphTransportException(GraphFailure failure, int? status = null)
    : Exception(status is null ? $"Graph helper: {failure}." : $"Graph helper: HTTP {status}.")
{
    public GraphFailure Failure { get; } = failure;
    public int? Status { get; } = status;
}

public interface IGraphTransport
{
    Task<JsonElement> SendAsync(GraphRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Opt-in transport. Use trusted, absolute paths to PowerShell 7 and the shipped script.</summary>
public sealed class PowerShellGraphTransport(string powerShellPath, string helperPath) : IGraphTransport
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly UTF8Encoding Utf8 = new(false);

    public async Task<JsonElement> SendAsync(GraphRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(powerShellPath) || !Path.IsPathFullyQualified(helperPath))
            throw new GraphTransportException(GraphFailure.Unavailable);

        var start = new ProcessStartInfo(powerShellPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", helperPath })
            start.ArgumentList.Add(argument);

        var input = JsonSerializer.Serialize(new
        {
            version = 1,
            request.TenantId,
            operation = request.Operation.ToString(),
            request.ResourceId,
            request.Query,
            request.Timespan
        }, JsonOptions);

        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start())
                throw new GraphTransportException(GraphFailure.Unavailable);
        }
        catch (Win32Exception)
        {
            throw new GraphTransportException(GraphFailure.Unavailable);
        }

        using var stop = cancellationToken.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        });

        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var drainErrors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancellationToken);
            try
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                process.StandardInput.Close();
                await Task.WhenAll(output, drainErrors, process.WaitForExitAsync(cancellationToken)).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new GraphTransportException(GraphFailure.ProtocolError);
            return Decode(await output.ConfigureAwait(false));
        }
        catch (IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new GraphTransportException(GraphFailure.ProtocolError);
        }
    }

    private static JsonElement Decode(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            if (root.GetProperty("version").GetInt32() != 1)
                throw new GraphTransportException(GraphFailure.ProtocolError);

            switch (root.GetProperty("code").GetString())
            {
                case "Ok":
                    using (var data = JsonDocument.Parse(root.GetProperty("body").GetString()!))
                    {
                        if (data.RootElement.ValueKind == JsonValueKind.Object)
                            return data.RootElement.Clone();
                    }
                    break;
                case "InvalidRequest": throw new GraphTransportException(GraphFailure.InvalidRequest);
                case "Unavailable": throw new GraphTransportException(GraphFailure.Unavailable);
                case "AuthenticationFailed": throw new GraphTransportException(GraphFailure.AuthenticationFailed);
                case "RequestFailed": throw new GraphTransportException(GraphFailure.RequestFailed);
                case "GraphRejected":
                    var status = root.GetProperty("status").GetInt32();
                    if (status is >= 300 and <= 599)
                        throw new GraphTransportException(GraphFailure.GraphRejected, status);
                    break;
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException or ArgumentNullException)
        {
            throw new GraphTransportException(GraphFailure.ProtocolError);
        }
        throw new GraphTransportException(GraphFailure.ProtocolError);
    }
}
