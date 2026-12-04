using System.Text.Json;

namespace DeviceControl.Intune.Adapters;

internal static class AssignmentTarget
{
    internal static bool ValidAssignmentTarget(JsonElement assignment, bool allowUnknownType)
    {
        if (!assignment.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.Object)
            return false;

        var type = GraphRead.ODataType(target);
        if (string.IsNullOrWhiteSpace(type))
            return false;

        if (target.TryGetProperty("deviceAndAppManagementAssignmentFilterType", out var filterType) &&
            filterType.ValueKind == JsonValueKind.String && filterType.GetString() is "include" or "exclude" &&
            !GraphRead.HasNonblankString(target, "deviceAndAppManagementAssignmentFilterId"))
            return false;

        return type switch
        {
            "microsoft.graph.groupAssignmentTarget" or "microsoft.graph.exclusionGroupAssignmentTarget" =>
                GraphRead.HasNonblankString(target, "groupId"),
            "microsoft.graph.allDevicesAssignmentTarget" or "microsoft.graph.allLicensedUsersAssignmentTarget" => true,
            _ => allowUnknownType
        };
    }
}
