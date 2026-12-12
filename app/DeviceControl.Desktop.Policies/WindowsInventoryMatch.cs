namespace DeviceControl.Desktop.Policies;

/// <summary>Literal removable-media descriptors suitable for a Windows MatchAll group.</summary>
public sealed class WindowsInventoryMatch
{
    public const string PrimaryId = "RemovableMediaDevices";
    public string VendorProduct { get; }
    public string SerialNumber { get; }

    private WindowsInventoryMatch(string vendorProduct, string serialNumber)
    {
        VendorProduct = vendorProduct;
        SerialNumber = serialNumber;
    }

    public static WindowsInventoryMatch? FromIdentifiers(string vendorId, string productId, string? serialNumber)
    {
        if (!IsUsbId(vendorId) || !IsUsbId(productId) || string.IsNullOrEmpty(serialNumber) ||
            serialNumber.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.')))
        {
            return null;
        }

        return new($"{vendorId.ToUpperInvariant()}_{productId.ToUpperInvariant()}", serialNumber);
    }

    private static bool IsUsbId(string value) => value.Length == 4 && value.All(char.IsAsciiHexDigit);
}
