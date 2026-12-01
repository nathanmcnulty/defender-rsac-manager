using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using DeviceControl.Intune.Adapters;
using MacAdapter = DeviceControl.Intune.Adapters.MacCustomConfigurationAdapter;

namespace DeviceControl.Intune.Bridge;

internal static class StateProjection
{
    private static readonly ImmutableSortedDictionary<string, string> Empty =
        ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);

    public static ResourceState Profile(TenantScope tenant, WindowsProfile profile, ReferenceSlotReader? readSlots)
    {
        var slots = readSlots?.Invoke(profile) ??
            throw new InvalidDataException("Complete reusable-reference slot mapping is unavailable for this profile.");
        if (slots.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)))
            throw new InvalidDataException("Reusable-reference slot IDs and group IDs are required.");

        return State(tenant, ResourceKind.WindowsProfile, profile.Resource, "name",
            Rows(profile.Settings), Rows(profile.Assignments),
            slots.ToImmutableSortedDictionary(StringComparer.Ordinal));
    }

    public static ResourceState Group(TenantScope tenant, JsonElement group) =>
        State(tenant, ResourceKind.WindowsReusableGroup, group, "displayName",
            Empty.Add("settingInstance", Canonical(group.GetProperty("settingInstance"))), Empty, Empty,
            "settingInstance");

    public static ResourceState Mac(TenantScope tenant, MacCustomConfiguration config)
    {
        var policy = Policy(config.DeviceControlPolicy);
        // Use the adapter's lossless plist edit with a fixed placeholder so verification can
        // compare the remaining plist while the orchestrator compares the selected policy.
        var preserved = MacAdapter.UpdatePolicy(config, "{}").Body!.Value.GetProperty("payload").GetString()!;
        foreach (var assignment in config.Assignments)
        {
            if (!assignment.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Assignment row omitted its target object.");
            var type = Text(target, "@odata.type");
            if (type.StartsWith('#'))
                type = type[1..];
            if (type is "microsoft.graph.groupAssignmentTarget" or "microsoft.graph.exclusionGroupAssignmentTarget")
                _ = Text(target, "groupId");
        }

        var state = State(tenant, ResourceKind.MacCustomConfig, config.Resource, "displayName",
            Empty.Add(IntuneBridge.MacPolicyKey, policy), Rows(config.Assignments), Empty, "payload");
        return state with { Metadata = state.Metadata.Add("payload", JsonSerializer.Serialize(preserved)) };
    }

    public static string Policy(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Expected a Device Control policy JSON object.");
        return Canonical(document.RootElement);
    }

    private static ResourceState State(TenantScope tenant, ResourceKind kind, JsonElement resource, string nameField,
        ImmutableSortedDictionary<string, string> settings, ImmutableSortedDictionary<string, string> assignments,
        ImmutableSortedDictionary<string, string> references, string? projectedField = null)
    {
        var metadata = Empty.ToBuilder();
        foreach (var field in Fields(resource))
        {
            if (field.Name != nameField && field.Name != projectedField &&
                field.Name is not ("id" or "roleScopeTagIds" or "@odata.context" or "@odata.etag" or
                    "lastModifiedDateTime" or "version"))
                metadata.Add(field.Name, Canonical(field.Value));
        }

        string? version = null;
        if (resource.TryGetProperty("@odata.etag", out _))
            version = Text(resource, "@odata.etag");
        if (resource.TryGetProperty("version", out var revision))
        {
            if (revision.ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
                throw new InvalidDataException("Invalid resource version.");
            // Include the observed revision for drift even when an ETag is also present.
            // This is an opaque comparison value. The bridge never sends it as an If-Match.
            version = JsonSerializer.Serialize(new[] { version, Canonical(revision) });
        }

        return new(tenant, new(kind, Text(resource, "id")), Text(resource, nameField),
            settings, assignments, ScopeTags(resource), references, metadata.ToImmutable(), version);
    }

    private static ImmutableSortedSet<string> ScopeTags(JsonElement resource)
    {
        if (!resource.TryGetProperty("roleScopeTagIds", out var tags) || tags.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The resource did not disclose its scope tags.");

        var result = ImmutableSortedSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var tag in tags.EnumerateArray())
        {
            if (tag.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(tag.GetString()) ||
                !result.Add(tag.GetString()!))
                throw new InvalidDataException("Invalid or duplicate scope-tag ID.");
        }
        return result.ToImmutable();
    }

    private static ImmutableSortedDictionary<string, string> Rows(IReadOnlyList<JsonElement> rows) =>
        rows.ToImmutableSortedDictionary(row => Text(row, "id"), Canonical, StringComparer.Ordinal);

    public static string Text(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!
            : throw new InvalidDataException($"Missing or invalid field '{property}'.");

    private static string Canonical(JsonElement value)
    {
        var bytes = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(bytes))
            WriteCanonical(writer, value);
        return Encoding.UTF8.GetString(bytes.WrittenSpan);
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var field in Fields(value).OrderBy(field => field.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(field.Name);
                    WriteCanonical(writer, field.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var entry in value.EnumerateArray())
                    WriteCanonical(writer, entry);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(value.GetString());
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    private static JsonProperty[] Fields(JsonElement value)
    {
        var fields = value.EnumerateObject().ToArray();
        if (fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length)
            throw new InvalidDataException("A JSON object contains duplicate properties.");
        return fields;
    }
}
