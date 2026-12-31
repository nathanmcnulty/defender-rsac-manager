namespace DeviceControl.Desktop.Policies;

/// <summary>Literal USB identifiers used to build a removable-media policy group.</summary>
public sealed class UsbInventoryMatch
{
    public string VendorId { get; }
    public string ProductId { get; }
    public string SerialNumber { get; }

    private UsbInventoryMatch(string vendorId, string productId, string serialNumber)
    {
        VendorId = vendorId;
        ProductId = productId;
        SerialNumber = serialNumber;
    }

    public static UsbInventoryMatch? FromIdentifiers(string vendorId, string productId, string? serialNumber)
    {
        if (!IsUsbId(vendorId) || !IsUsbId(productId) || string.IsNullOrEmpty(serialNumber) ||
            serialNumber.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.')))
        {
            return null;
        }

        return new(vendorId.ToUpperInvariant(), productId.ToUpperInvariant(), serialNumber);
    }

    private static bool IsUsbId(string value) => value.Length == 4 && value.All(char.IsAsciiHexDigit);
}
