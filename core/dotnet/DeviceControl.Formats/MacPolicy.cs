using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace DeviceControl.Formats.MacOS;

/// <summary>A Defender for Endpoint Device Control v2 JSON policy.</summary>
public sealed class MacPolicy
{
    private static readonly Lazy<JsonSchema> Schema = new(LoadSchema);
    private readonly JsonObject policy;

    private MacPolicy(JsonObject policy) => this.policy = policy;

    public static MacPolicy Import(string json)
    {
        using var document = JsonDocument.Parse(json);
        RejectDuplicateProperties(document.RootElement, "");
        return new(JsonNode.Parse(json) as JsonObject ??
            throw new FormatException("Expected a macOS Device Control JSON object."));
    }

    public static MacPolicy CreateRemovableMediaWriteBlock()
    {
        var groupId = Guid.NewGuid();
        return Import($$"""
            {
              "groups": [{
                "$type": "device",
                "id": "{{groupId:D}}",
                "name": "All removable media",
                "query": {
                  "$type": "all",
                  "clauses": [{ "$type": "primaryId", "value": "removable_media_devices" }]
                }
              }],
              "rules": [{
                "id": "{{Guid.NewGuid():D}}",
                "name": "Block writes to removable media",
                "includeGroups": ["{{groupId:D}}"],
                "entries": [{
                  "$type": "removableMedia",
                  "id": "{{Guid.NewGuid():D}}",
                  "enforcement": { "$type": "deny" },
                  "access": ["write"]
                }]
              }],
              "settings": {
                "features": { "removableMedia": { "disable": false } },
                "global": { "defaultEnforcement": "allow" }
              }
            }
            """);
    }

    public JsonObject Snapshot() => (JsonObject)policy.DeepClone();

    /// <summary>Apply edits to detached JSON. Returns a new policy only if validation succeeds.</summary>
    public MacPolicy Edit(Action<JsonObject> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var edited = Snapshot();
        edit(edited);
        var candidate = Import(edited.ToJsonString());
        PolicyValidationException.ThrowIfInvalid(candidate.Validate());
        return candidate;
    }

    public string Export()
    {
        PolicyValidationException.ThrowIfInvalid(Validate());
        return policy.ToJsonString();
    }

    public IReadOnlyList<PolicyDiagnostic> Validate()
    {
        var schemaResult = Schema.Value.Evaluate(JsonSerializer.SerializeToElement(policy), new EvaluationOptions { OutputFormat = OutputFormat.List });
        var diagnostics = new List<PolicyDiagnostic>();
        if (!schemaResult.IsValid)
        {
            foreach (var result in (schemaResult.Details ?? []).Prepend(schemaResult).Where(item => !item.IsValid))
            {
                if (result.Errors is null)
                    continue;

                foreach (var error in result.Errors.Values)
                    diagnostics.Add(new("$" + result.InstanceLocation, error));
            }

            if (diagnostics.Count == 0)
                diagnostics.Add(new("$", "Policy does not conform to the Microsoft macOS v2 schema."));

            return diagnostics;
        }

        var groups = new HashSet<Guid>();
        var rules = new HashSet<Guid>();
        var groupArray = policy["groups"]!.AsArray();
        for (var index = 0; index < groupArray.Count; index++)
        {
            var group = groupArray[index]!.AsObject();
            var path = $"$/groups/{index}";
            ValidateClauses(group["query"]!, groups, path + "/query", diagnostics);
            ValidateId(group, groups, path, diagnostics);
        }

        var ruleArray = policy["rules"]!.AsArray();
        for (var index = 0; index < ruleArray.Count; index++)
        {
            var rule = ruleArray[index]!.AsObject();
            var path = $"$/rules/{index}";
            ValidateId(rule, rules, path, diagnostics);
            var entryIds = new HashSet<Guid>();
            var entries = rule["entries"]!.AsArray();
            for (var entryIndex = 0; entryIndex < entries.Count; entryIndex++)
            {
                if (entries[entryIndex]!["id"] is { } suppliedId)
                {
                    var id = Guid.Parse(suppliedId.GetValue<string>());
                    if (!entryIds.Add(id))
                        diagnostics.Add(new($"{path}/entries/{entryIndex}/id", $"Duplicate ID {id}."));
                }
            }

            foreach (var field in new[] { "includeGroups", "excludeGroups" })
            {
                if (rule[field] is not JsonArray references)
                    continue;

                for (var item = 0; item < references.Count; item++)
                    ValidateReference(references[item]!, groups, $"{path}/{field}/{item}", diagnostics);
            }
        }

        return diagnostics;
    }

    private static JsonSchema LoadSchema()
    {
        using var stream = typeof(MacPolicy).Assembly.GetManifestResourceStream(
            "DeviceControl.Formats.Schemas.device_control_policy_schema.json")
            ?? throw new InvalidOperationException("Embedded Microsoft macOS v2 schema is missing.");
        using var reader = new StreamReader(stream);
        return JsonSchema.FromText(reader.ReadToEnd());
    }

    private static void ValidateId(JsonObject item, HashSet<Guid> ids, string path,
        List<PolicyDiagnostic> diagnostics)
    {
        var id = Guid.Parse(item["id"]!.GetValue<string>());
        if (id == Guid.Empty || !ids.Add(id))
            diagnostics.Add(new(path + "/id", $"Empty or duplicate ID {id}."));
    }

    private static void ValidateReference(JsonNode item, HashSet<Guid> groups, string path,
        List<PolicyDiagnostic> diagnostics)
    {
        var id = Guid.Parse(item.GetValue<string>());
        if (!groups.Contains(id))
            diagnostics.Add(new(path, $"Group {id} must have been defined before this reference."));
    }

    private static void ValidateClauses(JsonNode node, HashSet<Guid> groups, string path,
        List<PolicyDiagnostic> diagnostics)
    {
        if (node is not JsonObject query)
            return;

        if (query["$type"]?.GetValue<string>() == "groupId")
            ValidateReference(query["value"]!, groups, path + "/value", diagnostics);

        if (query["query"] is { } nested)
            ValidateClauses(nested, groups, path + "/query", diagnostics);

        if (query["clauses"] is JsonArray clauses)
        {
            for (var index = 0; index < clauses.Count; index++)
                ValidateClauses(clauses[index]!, groups, $"{path}/clauses/{index}", diagnostics);
        }
    }

    private static void RejectDuplicateProperties(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                var propertyPath = path + "/" + property.Name.Replace("~", "~0").Replace("/", "~1");
                if (!names.Add(property.Name))
                    throw new FormatException($"Duplicate JSON key at ${propertyPath}.");

                RejectDuplicateProperties(property.Value, propertyPath);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in element.EnumerateArray())
                RejectDuplicateProperties(item, $"{path}/{index++}");
        }
    }
}
