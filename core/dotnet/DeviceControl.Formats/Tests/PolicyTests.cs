using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using DeviceControl.Formats.MacOS;
using DeviceControl.Formats.Windows;
using Xunit;

namespace DeviceControl.Formats.Tests;

public class PolicyTests
{
    private const string MissingId = "ea0fa735-7bc2-42a1-baa4-309404779e55";

    [Theory]
    [InlineData("Groups.xml", "PolicyRules.xml")]
    [InlineData("Printer_Groups.xml", "Printer_Policies.xml")]
    public void MicrosoftWindowsPairsRoundTrip(string groupFile, string ruleFile)
    {
        var groups = Fixture(groupFile);
        var rules = Fixture(ruleFile);
        var exported = WindowsPolicy.Import(groups, rules).Export();
        AssertXmlEqual(groups, exported.GroupsXml);
        AssertXmlEqual(rules, exported.RulesXml);
    }

    [Fact]
    public void WindowsEditPreservesUnknownNodesAndStableIds()
    {
        var groups = Fixture("Groups.xml").Replace("<Groups>", "<PolicyGroups Future='attribute'>")
            .Replace("</Groups>", "<Future><Value>keep</Value></Future></PolicyGroups>");
        var rules = Fixture("PolicyRules.xml");
        var policy = WindowsPolicy.Import(groups, rules);

        var edited = policy.Edit((_, r) => r.Root!.Elements("PolicyRule").First().Element("Name")!.Value = "New & name");
        var exported = edited.Export();
        AssertXmlEqual(groups, exported.GroupsXml);
        var expected = XDocument.Parse(rules, LoadOptions.PreserveWhitespace);
        expected.Root!.Elements("PolicyRule").First().Element("Name")!.Value = "New & name";
        AssertXmlEqual(expected.ToString(SaveOptions.DisableFormatting), exported.RulesXml);
        AssertXmlEqual(rules, policy.Export().RulesXml);
    }

    [Fact]
    public void WindowsPreservesVendorGroupIdsDuringEditAndExport()
    {
        const string vendorExtension = "<VendorExtension><GroupId>vendor-group</GroupId></VendorExtension>";
        var groups = XDocument.Parse(Fixture("Printer_Groups.xml"), LoadOptions.PreserveWhitespace);
        groups.Descendants("DescriptorIdList").First().Add(XElement.Parse(vendorExtension));
        var rules = XDocument.Parse(Fixture("Printer_Policies.xml"), LoadOptions.PreserveWhitespace);
        rules.Descendants("Parameters").First().Add(XElement.Parse(vendorExtension));
        var groupsXml = groups.ToString(SaveOptions.DisableFormatting);
        var policy = WindowsPolicy.Import(groupsXml, rules.ToString(SaveOptions.DisableFormatting));

        var edited = policy.Edit((_, r) => r.Descendants("PolicyRule").First().Element("Name")!.Value = "Renamed");
        var exported = edited.Export();
        rules.Descendants("PolicyRule").First().Element("Name")!.Value = "Renamed";
        AssertXmlEqual(groupsXml, exported.GroupsXml);
        AssertXmlEqual(rules.ToString(SaveOptions.DisableFormatting), exported.RulesXml);
    }

    [Fact]
    public void WindowsRejectsDanglingNestedReferenceAndLeavesOriginalIntact()
    {
        var policy = WindowsPolicy.Import(Fixture("Printer_Groups.xml"), Fixture("Printer_Policies.xml"));
        var ex = Assert.Throws<PolicyValidationException>(() => policy.Edit((_, rules) =>
            rules.Descendants("Network").Single().Element("GroupId")!.Value = "{" + MissingId + "}"));
        Assert.Contains(ex.Diagnostics, d => d.Message.Contains("Unknown group reference"));
        Assert.Empty(policy.Validate());
    }

    [Fact]
    public void WindowsRejectsGroupCyclesAndCaseInsensitiveDuplicateIds()
    {
        var policy = WindowsPolicy.Import(Fixture("Groups.xml"), Fixture("PolicyRules.xml"));
        var cycle = Assert.Throws<PolicyValidationException>(() => policy.Edit((groups, _) =>
        {
            var pair = groups.Root!.Elements("Group").Take(2).ToArray();
            pair[0].Element("DescriptorIdList")!.Add(new XElement("GroupId", pair[1].Attribute("Id")!.Value));
            pair[1].Element("DescriptorIdList")!.Add(new XElement("GroupId", pair[0].Attribute("Id")!.Value));
        }));
        Assert.Contains(cycle.Diagnostics, d => d.Message.Contains("cycle"));

        var duplicate = Assert.Throws<PolicyValidationException>(() => policy.Edit((groups, _) =>
        {
            var first = groups.Root!.Elements("Group").First();
            var copy = new XElement(first);
            copy.Attribute("Id")!.Value = first.Attribute("Id")!.Value.ToUpperInvariant();
            groups.Root.Add(copy);
        }));
        Assert.Contains(duplicate.Diagnostics, d => d.Message.Contains("Duplicate"));
    }

    [Fact]
    public void WindowsRejectsWrongRootDtdAndMalformedAccessMask()
    {
        Assert.Throws<FormatException>(() => WindowsPolicy.Import("<Group/>", "<PolicyRules/>"));
        Assert.Throws<XmlException>(() => WindowsPolicy.Import("<!DOCTYPE Groups><Groups/>", "<PolicyRules/>"));
        var invalid = WindowsPolicy.Import(Fixture("Groups.xml"),
            Fixture("PolicyRules.xml").Replace("<AccessMask>9</AccessMask>", "<AccessMask>-1</AccessMask>"));
        Assert.Contains(invalid.Validate(), d => d.Message.Contains("AccessMask"));
        Assert.Throws<PolicyValidationException>(() => invalid.Export());
    }

    [Fact]
    public void MicrosoftMacJsonRoundTripsAndEditedPolicyRetainsOtherFields()
    {
        var json = Fixture("deny_removable_media_except_kingston.json");
        var policy = MacPolicy.Import(json);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(policy.Export())));

        var edited = policy.Edit(p => p["rules"]![0]!["name"] = "Changed");
        var expected = JsonNode.Parse(json)!;
        expected["rules"]![0]!["name"] = "Changed";
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(edited.Export())));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), policy.Snapshot()));
    }

    [Fact]
    public void MacBlocksSchemaViolationsAndRetainsUnknownSettingsForInspection()
    {
        var json = Fixture("deny_removable_media_except_kingston.json");
        var raw = JsonNode.Parse(json)!;
        raw["settings"]!["futureFlag"] = true;
        var policy = MacPolicy.Import(raw.ToJsonString());
        Assert.True(policy.Snapshot()["settings"]!["futureFlag"]!.GetValue<bool>());
        Assert.Throws<PolicyValidationException>(() => policy.Export());
        Assert.Throws<PolicyValidationException>(() => policy.Edit(p => p["rules"]![0]!["name"] = "Change"));
        Assert.Throws<FormatException>(() => MacPolicy.Import("""{"settings":{},"settings":{}}"""));

        var valid = MacPolicy.Import(json);
        Assert.Throws<PolicyValidationException>(() => valid.Edit(p =>
            p["rules"]![0]!["entries"]![0]!["access"] = new JsonArray("invalid_access")));
    }

    [Fact]
    public void MacRejectsDanglingRuleReferencesAndForwardGroupClauses()
    {
        var policy = MacPolicy.Import(Fixture("deny_removable_media_except_kingston.json"));
        var missing = Assert.Throws<PolicyValidationException>(() =>
            policy.Edit(p => p["rules"]![0]!["excludeGroups"] = new JsonArray(MissingId)));
        Assert.Contains(missing.Diagnostics, d => d.Location == "$/rules/0/excludeGroups/0");

        var forward = Assert.Throws<PolicyValidationException>(() =>
            policy.Edit(p => p["groups"]![0]!["query"]!["clauses"]![0] = new JsonObject
            {
                ["$type"] = "groupId",
                ["value"] = p["groups"]![1]!["id"]!.GetValue<string>()
            }));
        Assert.Contains(forward.Diagnostics, d => d.Location == "$/groups/0/query/clauses/0/value");

        var edited = policy.Edit(p => p["groups"]![1]!["query"]!["clauses"]![0] = new JsonObject
        {
            ["$type"] = "groupId",
            ["value"] = p["groups"]![0]!["id"]!.GetValue<string>().ToUpperInvariant()
        });
        Assert.Empty(edited.Validate());
    }

    [Fact]
    public void MacRejectsCaseInsensitiveDuplicateIds()
    {
        var policy = MacPolicy.Import(Fixture("deny_removable_media_except_kingston.json"));
        var duplicate = Assert.Throws<PolicyValidationException>(() => policy.Edit(p =>
            p["groups"]![1]!["id"] = p["groups"]![0]!["id"]!.GetValue<string>().ToUpperInvariant()));
        Assert.Contains(duplicate.Diagnostics, d => d.Location == "$/groups/1/id");
    }

    [Fact]
    public void MacRejectsDuplicateSuppliedEntryIdsWithinEachRule()
    {
        var policy = MacPolicy.Import(Fixture("duplicate_entry_ids.json"));
        var duplicate = Assert.Throws<PolicyValidationException>(() => policy.Export());
        var diagnostic = Assert.Single(duplicate.Diagnostics);
        Assert.Equal("$/rules/0/entries/1/id", diagnostic.Location);
        Assert.Contains("Duplicate", diagnostic.Message);

        var edited = policy.Edit(p => p["rules"]![0]!["entries"]![1]!.AsObject().Remove("id"));
        var exported = JsonNode.Parse(edited.Export())!;
        Assert.False(exported["rules"]![0]!["entries"]![1]!.AsObject().ContainsKey("id"));
        Assert.False(exported["rules"]![0]!["entries"]![2]!.AsObject().ContainsKey("id"));
    }

    [Fact]
    public void MicrosoftMobileConfigPreservesProfileAndUnrelatedSettingsWhenEditing()
    {
        var xml = Fixture("demo.mobileconfig").Replace("<key>dlp</key>",
            "<key>futurePreference</key><dict><key>flag</key><true/></dict><key>dlp</key>");
        var profile = MacMobileConfig.Import(xml);
        Assert.Equal(xml, profile.Export());

        var updated = profile.EditPolicy(p => p["rules"]![0]!["name"] = "Changed <&>");
        var output = updated.Export();
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", output);
        var reimported = MacMobileConfig.Import(output);
        Assert.Equal("Changed <&>", reimported.Policy.Snapshot()["rules"]![0]!["name"]!.GetValue<string>());

        var before = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        var after = XDocument.Parse(output, LoadOptions.PreserveWhitespace);
        foreach (var doc in new[] { before, after })
            doc.Descendants("key").Single(k => k.Value == "policy").ElementsAfterSelf().First().Value = "";

        Assert.True(XNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("utf-16", "utf-8")]
    [InlineData("UTF-8", "UTF-8")]
    public void MobileConfigExportDeclaresTheEmittedEncoding(string inputEncoding, string expectedEncoding)
    {
        var xml = Fixture("demo.mobileconfig").Replace("Microsoft Defender settings", "Test café", StringComparison.Ordinal);
        var declaration = $"<?xml version='1.0' encoding = '{inputEncoding}' standalone='yes'?>";
        var body = "\r\n<!-- preserve whitespace -->\r\n" + xml[(xml.IndexOf("?>", StringComparison.Ordinal) + 2)..];
        var exported = MacMobileConfig.Import("\uFEFF" + declaration + body).Export();
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(exported));

        var parsed = XDocument.Load(stream);
        Assert.Equal(expectedEncoding, parsed.Declaration?.Encoding);
        Assert.Equal("plist", parsed.Root?.Name.LocalName);
        Assert.Equal("\uFEFF" + declaration.Replace(inputEncoding, expectedEncoding, StringComparison.Ordinal) + body, exported);
    }

    [Fact]
    public void NewMobileConfigHasDocumentedSwitchAndStableProfileIdentity()
    {
        var policy = MacPolicy.Import(Fixture("deny_removable_media_except_kingston.json"));
        var profile = MacMobileConfig.Create(policy, "org.example.device-control", "Test & Sample");
        var xml = profile.Export();
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", xml);
        var document = XDocument.Parse(xml);
        Assert.Equal("-//Apple//DTD PLIST 1.0//EN", document.DocumentType?.PublicId);
        Assert.Equal("http://www.apple.com/DTDs/PropertyList-1.0.dtd", document.DocumentType?.SystemId);
        var feature = document.Descendants("string").Single(value => value.Value == "DC_in_dlp");
        Assert.Equal("enabled", feature.ElementsAfterSelf().Single(e => e.Name == "string").Value);
        var uuids = document.Descendants("key").Where(k => k.Value == "PayloadUUID")
            .Select(k => Guid.Parse(k.ElementsAfterSelf().First().Value)).ToArray();
        Assert.Equal(2, uuids.Distinct().Count());
        var imported = MacMobileConfig.Import(xml);
        Assert.True(JsonNode.DeepEquals(policy.Snapshot(), imported.Policy.Snapshot()));
        Assert.Equal(xml, imported.Export());
    }

    [Fact]
    public void MobileConfigRejectsAmbiguousPoliciesAndCustomDoctypes()
    {
        var xml = Fixture("demo.mobileconfig");
        var document = XDocument.Parse(xml);
        var array = document.Descendants("key").Single(k => k.Value == "PayloadContent").ElementsAfterSelf().First();
        array.Add(new XElement(array.Element("dict")!));
        Assert.Throws<FormatException>(() => MacMobileConfig.Import(document.ToString()));
        Assert.Throws<FormatException>(() => MacMobileConfig.Import(xml.Replace(
            "http://www.apple.com/DTDs/PropertyList-1.0.dtd", "urn:unsupported-plist-dtd")));
        Assert.Throws<FormatException>(() => MacMobileConfig.Import(xml.Replace(
            "PropertyList-1.0.dtd\">", "PropertyList-1.0.dtd\" [<!ENTITY unsupported 'value'>]>")));
        Assert.Throws<XmlException>(() => MacMobileConfig.Import("bplist00"));
    }

    private static void AssertXmlEqual(string expected, string actual) =>
        Assert.True(XNode.DeepEquals(
            XDocument.Parse(expected, LoadOptions.PreserveWhitespace),
            XDocument.Parse(actual, LoadOptions.PreserveWhitespace)));

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
}
