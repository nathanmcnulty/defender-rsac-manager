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
    ReadMacCustomConfigurationAssignments,
    ReadWindowsProfileBundle
}

public sealed record GraphRequest(Guid TenantId, GraphOperation Operation,
    string? ResourceId = null, string? Query = null, string? Timespan = null);

public enum GraphFailure { InvalidRequest, Unavailable, AuthenticationFailed, GraphRejected, RequestFailed, ProtocolError, ResponseTooLarge }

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
    private const int MaxOutputBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan TerminationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProfileReadTimeout = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    // The bundle adds one object around the depth-64 Graph responses.
    private static readonly JsonDocumentOptions BundleBodyOptions = new() { MaxDepth = 65 };
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    public async Task<JsonElement> SendAsync(GraphRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Operation != GraphOperation.ReadWindowsProfileBundle)
            return await SendCoreAsync(request, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (request.TenantId == Guid.Empty || request.Query is not null || request.Timespan is not null ||
            request.ResourceId is not { Length: >= 1 and <= 128 } id ||
            !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new GraphTransportException(GraphFailure.InvalidRequest);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ProfileReadTimeout);
        try
        {
            var response = await SendCoreAsync(request, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return response;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new GraphTransportException(GraphFailure.RequestFailed);
        }
    }

    private async Task<JsonElement> SendCoreAsync(GraphRequest request, CancellationToken cancellationToken)
    {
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

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var stdin = process.StandardInput.BaseStream;
        using var stdout = process.StandardOutput.BaseStream;
        using var stderr = process.StandardError.BaseStream;
        var output = ReadOutputAsync(stdout, stop.Token);
        var pending = new List<Task>
        {
            output,
            stderr.CopyToAsync(Stream.Null, stop.Token),
            WriteInputAsync(stdin, input, stop.Token),
            process.WaitForExitAsync(stop.Token)
        };

        try
        {
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
                pending.Remove(completed);
                await completed.ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new GraphTransportException(GraphFailure.ProtocolError);
            return Decode(await output.ConfigureAwait(false), request.Operation);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or DecoderFallbackException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new GraphTransportException(GraphFailure.ProtocolError);
        }
        finally
        {
            stop.Cancel();
            await StopHelperAsync(process).ConfigureAwait(false);
            // Observe any pipe faults that raced with the original failure.
            _ = Task.WhenAll(pending).ContinueWith(task => _ = task.Exception,
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private static async Task WriteInputAsync(Stream stdin, string input, CancellationToken cancellationToken)
    {
        using (stdin)
            await stdin.WriteAsync(Utf8.GetBytes(input), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ReadOutputAsync(Stream stdout, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await stdout.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count == 0)
                return Utf8.GetString(output.GetBuffer(), 0, (int)output.Length);
            if (count > MaxOutputBytes - output.Length)
                throw new GraphTransportException(GraphFailure.ResponseTooLarge);
            output.Write(buffer, 0, count);
        }
    }

    private static async Task StopHelperAsync(Process process)
    {
        using var timeout = new CancellationTokenSource(TerminationTimeout);
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }

        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }

    private static JsonElement Decode(string output, GraphOperation operation)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in root.EnumerateObject())
            {
                if (!fields.Add(field.Name))
                    throw new GraphTransportException(GraphFailure.ProtocolError);
            }
            if (root.GetProperty("version").GetInt32() != 1)
                throw new GraphTransportException(GraphFailure.ProtocolError);

            switch (root.GetProperty("code").GetString())
            {
                case "Ok":
                    // The protocol envelope carries the body as a string, so its depth is independent.
                    var bodyOptions = operation == GraphOperation.ReadWindowsProfileBundle ? BundleBodyOptions : default;
                    using (var data = JsonDocument.Parse(root.GetProperty("body").GetString()!, bodyOptions))
                    {
                        if (data.RootElement.ValueKind == JsonValueKind.Object)
                            return data.RootElement.Clone();
                    }
                    break;
                case "InvalidRequest": throw new GraphTransportException(GraphFailure.InvalidRequest);
                case "Unavailable": throw new GraphTransportException(GraphFailure.Unavailable);
                case "AuthenticationFailed": throw new GraphTransportException(GraphFailure.AuthenticationFailed);
                case "ResponseTooLarge": throw new GraphTransportException(GraphFailure.ResponseTooLarge);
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
