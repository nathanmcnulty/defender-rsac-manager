using System.Collections.ObjectModel;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;

namespace DeviceControl.Hunting;

public sealed record HuntingQuery(string Query, string? Timespan = null)
{
    public static HuntingQuery ForDuration(string query, TimeSpan duration) =>
        new(query, XmlConvert.ToString(duration > TimeSpan.Zero
            ? duration : throw new ArgumentOutOfRangeException(nameof(duration))));

    public static HuntingQuery ForInterval(string query, DateTimeOffset start, DateTimeOffset end) =>
        new(query, start < end
            ? FormattableString.Invariant($"{start.UtcDateTime:O}/{end.UtcDateTime:O}")
            : throw new ArgumentException("The interval end must follow its start."));

    internal string Serialize()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Query);
        if (Timespan is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(Timespan);
        return JsonSerializer.Serialize(this, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });
    }
}

public sealed record HuntingRequest(string Method, string Path, string ContentType, string Body);
public sealed record HuntingResponse(HttpStatusCode Status, string Body, string Source, string? RequestId = null);

public interface IHuntingTransport
{
    Task<HuntingResponse> SendAsync(HuntingRequest request, CancellationToken cancellationToken);
}

public sealed class FixtureHuntingTransport(IEnumerable<(HuntingQuery Query, HuntingResponse Response)> fixtures)
    : IHuntingTransport
{
    private readonly Dictionary<HuntingRequest, HuntingResponse> responses =
        fixtures.ToDictionary(fixture => GraphHuntingClient.CreateRequest(fixture.Query), fixture => fixture.Response);

    public Task<HuntingResponse> SendAsync(HuntingRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(responses.TryGetValue(request, out var response)
            ? response : throw new InvalidOperationException("No fixture matches the hunting request."));
    }
}

public sealed class HuntingServiceException(HuntingResponse response)
    : Exception($"Hunting request failed with HTTP {(int)response.Status}.")
{
    public HuntingResponse Response { get; } = response;
}

public sealed record HuntingColumn(string Name, string Type);
public sealed record HuntingSource(string Name, string? RequestId, HuntingQuery Query);
public sealed record HuntingRow(HuntingSource Source, int RowNumber, JsonElement Raw)
{
    public string? Value(string column) =>
        Field(column) is { } value ? SearchableText(value) : null;

    internal string? TextEvidence(string column) =>
        EvidenceField(column) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private JsonElement? EvidenceField(string column)
    {
        JsonElement? exact = null;
        JsonElement? fallback = null;
        var ambiguousFallback = false;
        foreach (var field in Raw.EnumerateObject())
        {
            if (field.NameEquals(column))
            {
                if (exact.HasValue)
                    return null;
                exact = field.Value;
            }
            else if (field.Name.Equals(column, StringComparison.OrdinalIgnoreCase))
            {
                ambiguousFallback |= fallback.HasValue;
                fallback = field.Value;
            }
        }

        return exact ?? (ambiguousFallback ? null : fallback);
    }

    private JsonElement? Field(string column)
    {
        if (Raw.TryGetProperty(column, out var exact))
            return exact;
        var matches = Raw.EnumerateObject()
            .Where(field => field.Name.Equals(column, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Value : null;
    }

    private static string? SearchableText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        _ => value.GetRawText()
    };
}

public sealed record HuntingCoverage(int ReturnedRows, bool ReachedRowLimit)
{
    public const int MaximumRows = 100_000;
    public const int MaximumResultMegabytes = 50;
    public const int TypicalRetentionDays = 30;
    public const int DeviceControlEventsPerDevicePerDay = 300;

    public const string Qualification =
        "Results reflect the requested interval and query, available telemetry, auditing, retention and service limits. " +
        "A zero count or a count below the row limit cannot establish complete coverage.";
}

public sealed record HuntingResult(
    HuntingSource Source, ReadOnlyCollection<HuntingColumn> Schema, ReadOnlyCollection<HuntingRow> Rows,
    HuntingCoverage Coverage);

public sealed class GraphHuntingClient(IHuntingTransport transport)
{
    public const string Path = "/v1.0/security/runHuntingQuery";
    public const string Permission = "ThreatHunting.Read.All";

    internal static HuntingRequest CreateRequest(HuntingQuery query) =>
        new("POST", Path, "application/json; charset=utf-8", query.Serialize());

    public async Task<HuntingResult> RunAsync(HuntingQuery query, CancellationToken cancellationToken = default)
    {
        var response = await transport.SendAsync(CreateRequest(query), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (response.Status != HttpStatusCode.OK)
            throw new HuntingServiceException(response);

        using var document = JsonDocument.Parse(response.Body);
        cancellationToken.ThrowIfCancellationRequested();
        var root = document.RootElement;
        var columns = root.GetProperty("schema").EnumerateArray()
            .Select(column => new HuntingColumn(RequiredString(column, "name"), RequiredString(column, "type")))
            .ToArray();
        var source = new HuntingSource(response.Source, response.RequestId, query);
        var results = root.GetProperty("results");
        var rows = new HuntingRow[results.GetArrayLength()];
        var index = 0;
        foreach (var row in results.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row.ValueKind != JsonValueKind.Object)
                throw new JsonException("A hunting result row must be an object.");
            rows[index] = new HuntingRow(source, index + 1, row.Clone());
            index++;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(source, Array.AsReadOnly(columns), Array.AsReadOnly(rows),
            new(rows.Length, rows.Length >= HuntingCoverage.MaximumRows));
    }

    private static string RequiredString(JsonElement item, string property) =>
        item.GetProperty(property).GetString() is { Length: > 0 } value
            ? value : throw new JsonException($"Missing hunting schema {property}.");
}
