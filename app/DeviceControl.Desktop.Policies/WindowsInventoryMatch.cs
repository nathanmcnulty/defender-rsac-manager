namespace DeviceControl.Desktop.Policies;

/// <summary>Literal removable-media descriptors suitable for a Windows MatchAll group.</summary>
public sealed class WindowsInventoryMatch
{
    public const string PrimaryId = "RemovableMediaDevices";
    public string VendorProduct { get; }
    public string SerialNumber { get; }

    internal WindowsInventoryMatch(UsbInventoryMatch match)
    {
        VendorProduct = $"{match.VendorId}_{match.ProductId}";
        SerialNumber = match.SerialNumber;
    }

    public static WindowsInventoryMatch? FromIdentifiers(string vendorId, string productId, string? serialNumber) =>
        UsbInventoryMatch.FromIdentifiers(vendorId, productId, serialNumber) is { } match ? new(match) : null;
}
