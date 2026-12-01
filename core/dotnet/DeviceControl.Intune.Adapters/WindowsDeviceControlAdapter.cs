using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeviceControl.Intune.Adapters;

public sealed record WindowsProfile(JsonElement Resource, IReadOnlyList<JsonElement> Settings,
    IReadOnlyList<JsonElement> Assignments);

public sealed record WindowsGroupImpact(JsonElement Group, IReadOnlyList<WindowsProfile> ReferencingProfiles);

public static class WindowsDeviceControlAdapter
{
    private const string PoliciesPath = "beta/deviceManagement/configurationPolicies";
    private const string GroupsPath = "beta/deviceManagement/reusablePolicySettings";
    private const string TemplatesPath = "beta/deviceManagement/configurationPolicyTemplates";
    private const string PolicyType = "#microsoft.graph.deviceManagementConfigurationPolicy";
    private const string GroupType = "#microsoft.graph.deviceManagementReusablePolicySetting";
    private const string SettingType = "microsoft.graph.deviceManagementConfiguration";

    public static GraphCollection Profiles => new(GraphRead.Uri(PoliciesPath));
    public static GraphCollection Groups => new(GraphRead.Uri(GroupsPath));
    public static GraphCollection Templates => new(GraphRead.Uri(TemplatesPath));
    public static GraphCollection Definitions => new(GraphRead.Uri("beta/deviceManagement/configurationSettings"));
    public static GraphCollection ReusableDefinitions => new(GraphRead.Uri("beta/deviceManagement/reusableSettings"));
    public static Uri Profile(string id) => GraphRead.Uri($"{PoliciesPath}/{GraphRead.Segment(id)}");
    public static Uri Group(string id) => GraphRead.Uri($"{GroupsPath}/{GraphRead.Segment(id)}");
    public static GraphCollection ProfileSettings(string id) => new(new Uri($"{Profile(id)}/settings"));
    public static GraphCollection ProfileAssignments(string id) => new(new Uri($"{Profile(id)}/assignments"));
    public static GraphCollection References(string id) => new(new Uri($"{Group(id)}/referencingConfigurationPolicies"));
    public static GraphCollection SettingTemplates(string templateId) =>
        new(GraphRead.Uri($"{TemplatesPath}/{GraphRead.Segment(templateId)}/settingTemplates"));
    public static GraphCollection TemplateDefinitions(string templateId, string settingTemplateId) =>
        new(new Uri($"{SettingTemplates(templateId).Endpoint}/{GraphRead.Segment(settingTemplateId)}/settingDefinitions"));
    public static GraphCollection ProfileDefinitions(string profileId, string settingId) =>
        new(new Uri($"{ProfileSettings(profileId).Endpoint}/{GraphRead.Segment(settingId)}/settingDefinitions"));

    public static bool MatchesProfileTemplate(JsonElement profile, string confirmedTemplateId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmedTemplateId);
        return profile.TryGetProperty("platforms", out var platforms) &&
            platforms.ValueKind == JsonValueKind.String && platforms.GetString() == "windows10" &&
            profile.TryGetProperty("templateReference", out var template) && template.ValueKind == JsonValueKind.Object &&
            template.TryGetProperty("templateId", out var id) &&
            id.ValueKind == JsonValueKind.String && id.GetString() == confirmedTemplateId;
    }

    // Reference impact can include consumers outside the Device Control template.
    public static async Task<WindowsProfile> ReadProfileAsync(GraphGet get, string id, CancellationToken ct = default)
    {
        var profile = (await get(Profile(id), ct)).Clone();
        GraphRead.RequireId(profile, id);
        var settings = await GraphRead.AllAsync(get, ProfileSettings(id), ct);
        if (!CompleteSettings(profile, settings))
            throw new InvalidDataException("Policy has incomplete or invalid settings.");
        var assignments = await GraphRead.AllAsync(get, ProfileAssignments(id), ct);
        if (!GraphRead.ValidRows(assignments, HasAssignmentTarget))
            throw new InvalidDataException("Policy has incomplete or invalid assignments.");
        return new(profile, settings, assignments);
    }

    public static async Task<JsonElement> ReadGroupAsync(GraphGet get, string id, CancellationToken ct = default)
    {
        var group = (await get(Group(id), ct)).Clone();
        GraphRead.RequireId(group, id);
        if (!HasSettingInstance(group))
            throw new InvalidDataException("Reusable setting has an incomplete or unsupported setting instance.");
        return group;
    }

    public static async Task<WindowsGroupImpact> ReadImpactAsync(GraphGet get, string id, CancellationToken ct = default)
    {
        var group = await ReadGroupAsync(get, id, ct);
        var references = GraphRead.Unique(await GraphRead.AllAsync(get, References(id), ct));
        if (!group.TryGetProperty("referencingConfigurationPolicyCount", out var count) ||
            count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var expected) || expected != references.Count)
            throw new InvalidDataException("Reusable setting reference count disagrees with the paged references.");
        var profiles = new List<WindowsProfile>();
        foreach (var reference in references)
            profiles.Add(await ReadProfileAsync(get, GraphRead.String(reference, "id"), ct));
        return new(group, profiles.AsReadOnly());
    }

    public static WritePlan CreateProfile() =>
        new("Native Device Control bootstrap settings and template identity require confirmed evidence.");

    public static WritePlan CreateGroup() =>
        new("Native Device Control reusable setting instance and scope-tag creation contract require confirmed evidence.");

    public static WritePlan UpdateProfileSettings() =>
        new("Native Device Control setting mutations and reusable-reference edits require confirmed evidence.");

    public static WritePlan UpdateGroupSettings() =>
        new("Native Device Control reusable setting instance update semantics require confirmed evidence.");

    public static WritePlan RenameProfile(WindowsProfile before, string confirmedTemplateId, string name)
    {
        if (!MatchesProfileTemplate(before.Resource, confirmedTemplateId))
            return new("Profile does not match the supplied Device Control template.");
        if (!before.Resource.TryGetProperty("roleScopeTagIds", out var tags) || tags.ValueKind != JsonValueKind.Array)
            return new("Policy response omitted its scope tags.");
        return Rename(Profile(GraphRead.String(before.Resource, "id")), PolicyType, "name", name);
    }

    public static WritePlan RenameGroup(JsonElement before, string confirmedDefinitionId, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmedDefinitionId);
        if (GraphRead.String(before, "settingDefinitionId") != confirmedDefinitionId ||
            GraphRead.String(before.GetProperty("settingInstance"), "settingDefinitionId") != confirmedDefinitionId)
            return new("Reusable setting does not match the supplied Device Control definition.");
        return Rename(Group(GraphRead.String(before, "id")), GroupType, "displayName", name);
    }

    public static bool VerifyProfileRename(WindowsProfile before, WindowsProfile after, string name) =>
        GraphRead.VerifyFields(GraphRead.Apply(before.Resource, JsonSerializer.SerializeToElement(RenameBody(PolicyType, "name", name))), after.Resource,
            "@odata.type", "@odata.context", "@odata.etag", "lastModifiedDateTime") &&
        SameProfileRows(before, after);

    public static bool VerifyGroupRename(WindowsGroupImpact before, WindowsGroupImpact after, string name) =>
        HasSettingInstance(before.Group) && HasSettingInstance(after.Group) &&
        GraphRead.VerifyFields(GraphRead.Apply(before.Group, JsonSerializer.SerializeToElement(RenameBody(GroupType, "displayName", name))), after.Group,
            "@odata.type", "@odata.context", "@odata.etag", "lastModifiedDateTime", "version") &&
        before.ReferencingProfiles.Count == after.ReferencingProfiles.Count &&
        before.ReferencingProfiles.OrderBy(x => GraphRead.String(x.Resource, "id"), StringComparer.Ordinal)
            .Zip(after.ReferencingProfiles.OrderBy(x => GraphRead.String(x.Resource, "id"), StringComparer.Ordinal))
            .All(pair => GraphRead.Equal(pair.First.Resource, pair.Second.Resource) &&
                SameProfileRows(pair.First, pair.Second));

    private static bool SameProfileRows(WindowsProfile before, WindowsProfile after) =>
        CompleteProfileRows(before) && CompleteProfileRows(after) &&
        GraphRead.SameRows(before.Settings, after.Settings) &&
        GraphRead.SameRows(before.Assignments, after.Assignments);

    private static bool CompleteProfileRows(WindowsProfile profile) =>
        CompleteSettings(profile.Resource, profile.Settings) &&
        GraphRead.ValidRows(profile.Assignments, HasAssignmentTarget);

    private static bool CompleteSettings(JsonElement resource, IReadOnlyList<JsonElement> settings) =>
        resource.TryGetProperty("settingCount", out var count) &&
        count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var expected) &&
        expected == settings.Count && GraphRead.ValidRows(settings, HasSettingInstance);

    private static bool HasSettingInstance(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty("settingInstance", out var instance) && ValidSettingInstance(instance);

    private static bool ValidSettingInstance(JsonElement instance)
    {
        if (instance.ValueKind != JsonValueKind.Object || !HasNonblankString(instance, "settingDefinitionId"))
            return false;

        return ODataType(instance) switch
        {
            SettingType + "SimpleSettingInstance" =>
                instance.TryGetProperty("simpleSettingValue", out var simple) && ValidSimpleValue(simple),
            SettingType + "SimpleSettingCollectionInstance" =>
                ValidArray(instance, "simpleSettingCollectionValue", ValidSimpleValue),
            SettingType + "ChoiceSettingInstance" =>
                instance.TryGetProperty("choiceSettingValue", out var choice) && ValidChoiceValue(choice),
            SettingType + "ChoiceSettingCollectionInstance" =>
                ValidArray(instance, "choiceSettingCollectionValue", ValidChoiceValue),
            SettingType + "GroupSettingInstance" =>
                instance.TryGetProperty("groupSettingValue", out var group) && ValidGroupValue(group),
            SettingType + "GroupSettingCollectionInstance" =>
                ValidArray(instance, "groupSettingCollectionValue", ValidGroupValue),
            _ => false
        };
    }

    private static bool ValidSimpleValue(JsonElement setting)
    {
        if (setting.ValueKind != JsonValueKind.Object || !setting.TryGetProperty("value", out var value))
            return false;

        return ODataType(setting) switch
        {
            SettingType + "StringSettingValue" => value.ValueKind == JsonValueKind.String,
            SettingType + "IntegerSettingValue" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
            SettingType + "SecretSettingValue" => HasNonblankString(setting, "value") &&
                setting.TryGetProperty("valueState", out var state) && state.ValueKind == JsonValueKind.String &&
                state.GetString() is "notEncrypted" or "encryptedValueToken",
            _ => false
        };
    }

    private static bool ValidChoiceValue(JsonElement value) =>
        HasValueShape(value, SettingType + "ChoiceSettingValue") && HasNonblankString(value, "value") &&
        ValidArray(value, "children", ValidSettingInstance);

    private static bool ValidGroupValue(JsonElement value) =>
        HasValueShape(value, SettingType + "GroupSettingValue") && ValidArray(value, "children", ValidSettingInstance);

    private static bool HasValueShape(JsonElement value, string type) =>
        value.ValueKind == JsonValueKind.Object &&
        (!value.TryGetProperty("@odata.type", out _) || ODataType(value) == type);

    private static bool ValidArray(JsonElement item, string property, Func<JsonElement, bool> validElement) =>
        item.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array &&
        array.EnumerateArray().All(validElement);

    private static bool HasNonblankString(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString());

    private static string? ODataType(JsonElement item)
    {
        if (!item.TryGetProperty("@odata.type", out var type) || type.ValueKind != JsonValueKind.String)
            return null;

        var name = type.GetString()!;
        return name.StartsWith('#') ? name[1..] : name;
    }

    private static bool HasAssignmentTarget(JsonElement assignment)
    {
        if (!assignment.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.Object)
            return false;

        return ODataType(target) switch
        {
            "microsoft.graph.groupAssignmentTarget" or "microsoft.graph.exclusionGroupAssignmentTarget" =>
                HasNonblankString(target, "groupId"),
            "microsoft.graph.allDevicesAssignmentTarget" or "microsoft.graph.allLicensedUsersAssignmentTarget" => true,
            _ => false
        };
    }

    private static WritePlan Rename(Uri endpoint, string type, string property, string name) =>
        new("PATCH", endpoint, RenameBody(type, property, name), endpoint);

    private static JsonObject RenameBody(string type, string property, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new() { ["@odata.type"] = type, [property] = name };
    }
}
