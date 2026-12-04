using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace DeviceControl.Intune.Adapters;

public sealed record MacCustomConfiguration(JsonElement Resource, IReadOnlyList<JsonElement> Assignments)
{
    public byte[] Payload => Convert.FromBase64String(GraphRead.String(Resource, "payload"));
    public string DeviceControlPolicy => MacCustomConfigurationAdapter.ReadPolicy(Payload).Policy.Value;
}

public static class MacCustomConfigurationAdapter
{
    private const string Path = "v1.0/deviceManagement/deviceConfigurations";
    private const string Type = "#microsoft.graph.macOSCustomConfiguration";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static GraphCollection Profiles => new(GraphRead.Uri(Path));
    public static Uri Profile(string id) => GraphRead.Uri($"{Path}/{GraphRead.Segment(id)}");
    public static GraphCollection Assignments(string id) => new(new Uri($"{Profile(id)}/assignments"));

    public static bool IsCustomConfiguration(JsonElement resource) =>
        resource.TryGetProperty("@odata.type", out var type) &&
        type.ValueKind == JsonValueKind.String && type.GetString() == Type;

    public static async Task<MacCustomConfiguration> ReadAsync(GraphGet get, string id, CancellationToken ct = default)
    {
        var profile = (await get(Profile(id), ct)).Clone();
        GraphRead.RequireId(profile, id);
        if (!IsCustomConfiguration(profile))
            throw new InvalidDataException("Graph returned a different configuration type.");
        GraphRead.String(profile, "displayName");
        GraphRead.String(profile, "payloadName");
        GraphRead.String(profile, "payloadFileName");
        var assignments = await GraphRead.AllAsync(get, Assignments(id), ct);
        if (!ValidAssignments(assignments))
            throw new InvalidDataException("Invalid macOS configuration assignment rows.");
        var result = new MacCustomConfiguration(profile, assignments);
        _ = result.Payload;
        return result;
    }

    public static WritePlan Create(string displayName, string description, string payloadName,
        string payloadFileName, byte[] mobileconfig, IReadOnlyList<string>? scopeTags = null,
        string? deploymentChannel = null)
    {
        if (scopeTags is not null || deploymentChannel is not null)
            return new("Explicit scope tags and deployment channel are outside the macOS custom configuration v1.0 contract.");
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentNullException.ThrowIfNull(description);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadName);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadFileName);
        if (!payloadFileName.EndsWith(".mobileconfig", StringComparison.OrdinalIgnoreCase) &&
            !payloadFileName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected a mobileconfig or XML file name.", nameof(payloadFileName));
        _ = ReadPolicy(mobileconfig);
        return new("POST", Profiles.Endpoint, new()
        {
            ["@odata.type"] = Type,
            ["displayName"] = displayName,
            ["description"] = description,
            ["payloadName"] = payloadName,
            ["payloadFileName"] = payloadFileName,
            ["payload"] = Convert.ToBase64String(mobileconfig)
        }, null);
    }

    /// <summary>Read the policy and encode the plist with a fixed placeholder for that policy.</summary>
    public static (string PolicyJson, string PreservedPayload) ProjectPolicy(byte[] payload)
    {
        var (document, policy) = ReadPolicy(payload);
        var policyJson = policy.Value;
        return (policyJson, ReplacePolicyAndEncodePayload(document, policy, "{}"));
    }

    public static WritePlan UpdatePolicy(MacCustomConfiguration before, string policyJson)
    {
        if (!IsCustomConfiguration(before.Resource))
            return new("The update target is outside the macOS custom configuration contract.");
        RequirePolicyJson(policyJson);
        var sourcePayload = before.Payload;
        var (document, policy) = ReadPolicy(sourcePayload);
        var endpoint = Profile(GraphRead.String(before.Resource, "id"));
        return new("PATCH", endpoint, new()
        {
            ["@odata.type"] = Type,
            ["payload"] = ReplacePolicyAndEncodePayload(document, policy, policyJson)
        }, endpoint, PayloadHash(sourcePayload));
    }

    public static Uri CreatedProfile(JsonElement createResponse)
    {
        if (!IsCustomConfiguration(createResponse))
            throw new InvalidDataException("Create response omitted the expected configuration type.");
        return Profile(GraphRead.String(createResponse, "id"));
    }

    public static bool VerifyCreate(WritePlan plan, JsonElement createResponse, MacCustomConfiguration after)
    {
        if (plan.Method != "POST" || plan.Endpoint != Profiles.Endpoint || plan.Body is not { } expected)
            return false;
        return IsCustomConfiguration(after.Resource) &&
            CreatedProfile(createResponse) == Profile(GraphRead.String(after.Resource, "id")) &&
            after.Assignments.Count == 0 &&
            expected.EnumerateObject().All(p => after.Resource.TryGetProperty(p.Name, out var value) &&
                GraphRead.Equal(p.Value, value));
    }

    public static bool VerifyUpdate(WritePlan plan, MacCustomConfiguration before, MacCustomConfiguration after)
    {
        if (plan.Method != "PATCH" || plan.Body is not { } patch ||
            plan.ReadBack != Profile(GraphRead.String(before.Resource, "id")) ||
            plan.SourcePayloadHash != PayloadHash(before.Payload))
            return false;
        return IsCustomConfiguration(after.Resource) &&
            ValidAssignments(before.Assignments) && ValidAssignments(after.Assignments) &&
            GraphRead.VerifyFields(GraphRead.Apply(before.Resource, patch), after.Resource,
                "@odata.context", "@odata.etag", "lastModifiedDateTime", "version") &&
            GraphRead.SameRows(before.Assignments, after.Assignments);
    }

    private static bool ValidAssignments(IReadOnlyList<JsonElement> assignments) =>
        GraphRead.ValidRows(assignments, row => AssignmentTarget.ValidAssignmentTarget(row, allowUnknownType: true));

    private static string ReplacePolicyAndEncodePayload(XDocument document, XElement policy, string policyJson)
    {
        policy.ReplaceNodes(new XText(policyJson));
        return Convert.ToBase64String(Utf8.GetBytes(document.ToString(SaveOptions.DisableFormatting)));
    }

    private static string PayloadHash(byte[] payload) => Convert.ToHexString(SHA256.HashData(payload));

    internal static (XDocument Document, XElement Policy) ReadPolicy(byte[] payload)
    {
        // Accept the plist DOCTYPE used by Microsoft without loading any external resource.
        var xml = Utf8.GetString(payload);
        using var input = new StringReader(xml.TrimStart('\uFEFF'));
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Parse,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = 16 * 1024 * 1024
        });
        XDocument document;
        try
        {
            document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            // Parser diagnostics can include tenant-controlled element names.
            throw new InvalidDataException("Malformed macOS configuration XML.");
        }
        if (document.DocumentType?.InternalSubset is { Length: > 0 })
            throw new InvalidDataException("Internal DTD subsets are unsupported.");
        var top = document.Root?.Name == "plist" ? document.Root.Elements().SingleOrDefault() : null;
        if (top is null || Field(top, "PayloadType")?.Value != "Configuration")
            throw new InvalidDataException("Expected an XML configuration plist.");
        var array = Field(top, "PayloadContent");
        if (array?.Name != "array")
            throw new InvalidDataException("Configuration has no payload array.");
        var defender = array.Elements().Where(x => Field(x, "PayloadType")?.Value == "com.microsoft.wdav").ToArray();
        if (defender.Length != 1 || Field(defender[0], "deviceControl") is not { } settings ||
            Field(settings, "policy") is not { } policy || policy.Name != "string" ||
            policy.Nodes().Any(node => node is not XText))
            throw new InvalidDataException("Expected one Defender payload with a Device Control policy string.");
        RequirePolicyJson(policy.Value);
        return (document, policy);
    }

    private static XElement? Field(XElement dictionary, string field)
    {
        if (dictionary.Name != "dict")
            throw new InvalidDataException("Expected a plist dictionary.");
        var values = dictionary.Elements().ToArray();
        var names = new HashSet<string>(StringComparer.Ordinal);
        XElement? match = null;
        for (int index = 0; index < values.Length; index += 2)
        {
            var key = values[index];
            if (key.Name != "key" || key.HasElements || index + 1 == values.Length ||
                values[index + 1].Name == "key" || !names.Add(key.Value))
                throw new InvalidDataException("Malformed or ambiguous plist dictionary.");
            if (key.Value == field)
                match = values[index + 1];
        }
        return match;
    }

    private static void RequirePolicyJson(string policy)
    {
        using var json = JsonDocument.Parse(policy);
        if (json.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Expected a Device Control JSON object.");
    }
}
