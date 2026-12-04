using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeviceControl.Intune.Adapters;

public enum ContractStatus { Documented, Unsupported }

public sealed record GraphCollection(Uri Endpoint);

public sealed record WritePlan
{
    public ContractStatus Status { get; }
    public string? Reason { get; }
    public string? Method { get; }
    public Uri? Endpoint { get; }
    public JsonElement? Body { get; }
    public Uri? ReadBack { get; }
    internal string? SourcePayloadHash { get; }

    internal WritePlan(string method, Uri endpoint, JsonObject body, Uri? readBack, string? sourcePayloadHash = null)
    {
        Status = ContractStatus.Documented;
        Method = method;
        Endpoint = endpoint;
        Body = JsonSerializer.SerializeToElement(body);
        ReadBack = readBack;
        SourcePayloadHash = sourcePayloadHash;
    }

    internal WritePlan(string reason)
    {
        Status = ContractStatus.Unsupported;
        Reason = reason;
    }
}

/// <summary>A caller-supplied reader bound to one tenant, or an offline fixture reader.</summary>
public delegate Task<JsonElement> GraphGet(Uri uri, CancellationToken cancellationToken);

public static class GraphRead
{
    internal static Uri Uri(string path) => new("https://graph.microsoft.com/" + path);

    internal static string Segment(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id is "." or ".." || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new ArgumentException("Unsupported Graph identifier.", nameof(id));
        return id;
    }

    public static async Task<IReadOnlyList<JsonElement>> AllAsync(
        GraphGet get, GraphCollection collection, CancellationToken ct = default)
    {
        var items = new List<JsonElement>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var first = collection.Endpoint;
        if (!first.IsAbsoluteUri || first.Scheme != "https" || first.Authority != "graph.microsoft.com" ||
            first.UserInfo != "" || first.Fragment != "")
            throw new ArgumentException("Expected a Microsoft Graph collection URL.", nameof(collection));
        Uri? current = first;
        while (current is not null)
        {
            ct.ThrowIfCancellationRequested();
            if (!visited.Add(current.AbsoluteUri))
                throw new InvalidDataException("Graph returned a repeated continuation.");
            var page = await get(current, ct);
            var fields = new HashSet<string>(StringComparer.Ordinal);
            if (page.ValueKind != JsonValueKind.Object ||
                !page.EnumerateObject().All(field => fields.Add(field.Name)) ||
                !page.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Expected a Graph collection envelope.");
            foreach (var item in values.EnumerateArray())
                items.Add(item.Clone());

            if (!page.TryGetProperty("@odata.nextLink", out var next) || next.ValueKind == JsonValueKind.Null)
                break;
            if (next.ValueKind != JsonValueKind.String ||
                !System.Uri.TryCreate(next.GetString(), UriKind.Absolute, out current) ||
                current.Scheme != first.Scheme || current.Authority != first.Authority ||
                current.AbsolutePath != first.AbsolutePath || current.UserInfo != "" || current.Fragment != "")
                throw new InvalidDataException("Graph continuation left the requested collection.");
        }
        return new ReadOnlyCollection<JsonElement>(items);
    }

    internal static string String(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!
            : throw new InvalidDataException($"Missing or invalid Graph field '{key}'.");

    internal static bool HasNonblankString(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString());

    internal static string? ODataType(JsonElement item)
    {
        if (!item.TryGetProperty("@odata.type", out var type) || type.ValueKind != JsonValueKind.String)
            return null;

        var name = type.GetString()!;
        return name.StartsWith('#') ? name[1..] : name;
    }

    internal static void RequireId(JsonElement item, string expectedId)
    {
        if (String(item, "id") != expectedId)
            throw new InvalidDataException("Graph returned a different resource ID.");
    }

    internal static IReadOnlyList<JsonElement> Unique(IReadOnlyList<JsonElement> items)
    {
        if (items.Select(item => String(item, "id")).Distinct(StringComparer.Ordinal).Count() != items.Count)
            throw new InvalidDataException("Graph returned duplicate resource IDs.");
        return items;
    }

    internal static bool ValidRows(IReadOnlyList<JsonElement> items, Func<JsonElement, bool> validRow)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return items.All(item => item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(id.GetString()) && ids.Add(id.GetString()!) && validRow(item));
    }

    internal static bool Equal(JsonElement left, JsonElement right) =>
        JsonNode.DeepEquals(JsonNode.Parse(left.GetRawText()), JsonNode.Parse(right.GetRawText()));

    internal static bool SameRows(IReadOnlyList<JsonElement> before, IReadOnlyList<JsonElement> after) =>
        before.Count == after.Count && before.OrderBy(x => String(x, "id"), StringComparer.Ordinal)
            .Zip(after.OrderBy(x => String(x, "id"), StringComparer.Ordinal))
            .All(pair => Equal(pair.First, pair.Second));

    internal static bool VerifyFields(JsonElement expected, JsonElement observed, params string[] serverFields)
    {
        // Compare all remaining fields, including unknown metadata and any returned scope tags.
        JsonObject BeforeFields(JsonElement resource)
        {
            var fields = JsonNode.Parse(resource.GetRawText())!.AsObject();
            foreach (var name in serverFields)
                fields.Remove(name);
            return fields;
        }

        return JsonNode.DeepEquals(BeforeFields(expected), BeforeFields(observed));
    }

    internal static JsonElement Apply(JsonElement before, JsonElement patch)
    {
        var expected = JsonNode.Parse(before.GetRawText())!.AsObject();
        foreach (var property in patch.EnumerateObject())
            expected[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        return JsonSerializer.SerializeToElement(expected);
    }
}
