using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace DeviceControl.Formats.MacOS;

/// <summary>An unsigned XML configuration profile with one direct Defender Device Control payload.</summary>
public sealed class MacMobileConfig
{
    private readonly XDocument profile;
    private readonly string? source;

    private MacMobileConfig(XDocument profile, string? source = null)
    {
        this.profile = profile;
        this.source = source;
        Policy = MacPolicy.Import(FindPolicy(profile).Value);
    }

    public MacPolicy Policy { get; }

    public static MacMobileConfig Import(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        // A text reader receives the decoded BOM as a character. Skip it only when parsing.
        var content = xml.StartsWith('\uFEFF') ? xml[1..] : xml;
        return new(PolicyXml.Parse(content, plist: true), xml);
    }

    public static MacMobileConfig Create(MacPolicy policy, string identifier, string displayName)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        var policyJson = policy.Export();

        var defender = new XElement("dict",
            Pair("PayloadType", String("com.microsoft.wdav")),
            Pair("PayloadIdentifier", String(identifier + ".defender")),
            Pair("PayloadUUID", String(Guid.NewGuid().ToString("D"))),
            Pair("PayloadVersion", new XElement("integer", 1)),
            Pair("PayloadDisplayName", String(displayName)),
            Pair("dlp", new XElement("dict", Pair("features", new XElement("array",
                new XElement("dict", Pair("name", String("DC_in_dlp")), Pair("state", String("enabled"))))))),
            Pair("deviceControl", new XElement("dict", Pair("policy", String(policyJson)))));

        var configuration = new XElement("dict",
            Pair("PayloadType", String("Configuration")),
            Pair("PayloadIdentifier", String(identifier)),
            Pair("PayloadUUID", String(Guid.NewGuid().ToString("D"))),
            Pair("PayloadVersion", new XElement("integer", 1)),
            Pair("PayloadDisplayName", String(displayName)),
            Pair("PayloadScope", String("System")),
            Pair("PayloadContent", new XElement("array", defender)));

        return new(new XDocument(
            new XDocumentType("plist", PolicyXml.PlistPublicId, PolicyXml.PlistSystemId, null),
            new XElement("plist", new XAttribute("version", "1.0"), configuration)));
    }

    public MacMobileConfig EditPolicy(Action<JsonObject> edit)
    {
        var updated = Policy.Edit(edit);
        var copy = new XDocument(profile);
        FindPolicy(copy).Value = updated.Export();
        return new(copy);
    }

    public IReadOnlyList<PolicyDiagnostic> Validate() => Policy.Validate();

    public string Export()
    {
        PolicyValidationException.ThrowIfInvalid(Validate());
        if (source is null)
        {
            // Exported profiles are written as UTF-8. Put the declaration before any preserved whitespace.
            return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + PolicyXml.Write(profile);
        }

        var encoding = profile.Declaration?.Encoding;
        if (string.IsNullOrEmpty(encoding) || encoding.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
            return source;

        // The parsed declaration guarantees the attribute is present at the start of the source.
        // Keep the original text, including any BOM, and change only the encoding value for UTF-8 output.
        const string attribute = "encoding";
        var attributeStart = source.IndexOf(attribute, StringComparison.Ordinal);
        var valueStart = source.IndexOf(encoding, attributeStart + attribute.Length, StringComparison.Ordinal);
        return string.Concat(source.AsSpan(0, valueStart), "utf-8", source.AsSpan(valueStart + encoding.Length));
    }

    private static XElement FindPolicy(XDocument document)
    {
        var root = document.Root;
        if (root?.Name != "plist" || (string?)root.Attribute("version") is not ("1" or "1.0") ||
            root.Elements().Count() != 1 || root.Element("dict") is not { } configuration)
        {
            throw new FormatException("Expected an Apple XML plist 1.0 configuration dictionary.");
        }

        var metadata = ReadDictionary(configuration);
        if (GetString(metadata, "PayloadType") != "Configuration" ||
            !metadata.TryGetValue("PayloadContent", out var content) || content.Name != "array")
        {
            throw new FormatException("Expected a Configuration profile with a PayloadContent array.");
        }

        var candidates = new List<XElement>();
        foreach (var payload in content.Elements())
        {
            var settings = ReadDictionary(payload);
            if (GetString(settings, "PayloadType") == "com.microsoft.wdav" &&
                settings.TryGetValue("deviceControl", out var deviceControl))
            {
                var values = ReadDictionary(deviceControl);
                if (!values.TryGetValue("policy", out var policy) ||
                    policy.Name != "string" || policy.Nodes().Any(node => node is not XText))
                {
                    throw new FormatException("Expected deviceControl.policy to be a plain plist string.");
                }

                candidates.Add(policy);
            }
        }

        if (candidates.Count != 1)
            throw new FormatException("Expected exactly one direct com.microsoft.wdav Device Control policy.");

        return candidates[0];
    }

    private static Dictionary<string, XElement> ReadDictionary(XElement dictionary)
    {
        var children = dictionary.Elements().ToArray();
        if (dictionary.Name != "dict" || children.Length % 2 != 0)
            throw new FormatException("Expected a plist dictionary with key/value pairs.");

        var entries = new Dictionary<string, XElement>(StringComparer.Ordinal);
        for (var index = 0; index < children.Length; index += 2)
        {
            var key = children[index];
            var value = children[index + 1];
            if (key.Name != "key" || key.HasElements || value.Name == "key" || !entries.TryAdd(key.Value, value))
                throw new FormatException("Malformed or duplicate plist dictionary key.");
        }

        return entries;
    }

    private static string? GetString(Dictionary<string, XElement> entries, string key) =>
        entries.TryGetValue(key, out var value) && value.Name == "string" && !value.HasElements ? value.Value : null;

    private static XElement String(string value) => new("string", value);
    private static object[] Pair(string key, XElement value) => [new XElement("key", key), value];
}
