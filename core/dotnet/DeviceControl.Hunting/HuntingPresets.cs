namespace DeviceControl.Hunting;

public static class HuntingPresets
{
    public static HuntingQuery Discovery { get; } = new("""
        DeviceEvents
        | where ActionType in~ ("UsbDriveMounted", "UsbDriveUnmounted", "RemovableStoragePolicyTriggered")
        """ + "\n" + MediaProjection + "\n" + """
        | project Timestamp, ReportId, DeviceId, DeviceName, ActionType, MediaName, MediaSerialNumber, MediaInstanceId,
            MediaVendorId, MediaProductId, AdditionalFields
        | order by Timestamp desc
        """, "P7D");

    public static HuntingQuery PolicyImpact { get; } = new("""
        DeviceEvents
        | where ActionType == "RemovableStoragePolicyTriggered"
        """ + "\n" + MediaProjection + "\n" + """
        | extend RemovableStoragePolicy = tostring(Media.RemovableStoragePolicy),
            RemovableStorageAccess = tostring(Media.RemovableStorageAccess),
            RemovableStoragePolicyVerdict = tostring(Media.RemovableStoragePolicyVerdict)
        | project Timestamp, ReportId, DeviceId, DeviceName, ActionType, RemovableStoragePolicy,
            RemovableStorageAccess, RemovableStoragePolicyVerdict, MediaName, MediaSerialNumber,
            MediaInstanceId, MediaVendorId, MediaProductId, AdditionalFields
        | order by Timestamp desc
        """, "P7D");

    private const string MediaProjection = """
        | extend Media = parse_json(AdditionalFields)
        | extend MediaName = coalesce(tostring(Media.MediaName), tostring(Media.DeviceDescription)),
            MediaSerialNumber = tostring(Media.SerialNumber), MediaInstanceId = tostring(Media.DeviceInstanceId),
            MediaVendorId = tostring(Media.VendorId), MediaProductId = tostring(Media.ProductId)
        """;
}
