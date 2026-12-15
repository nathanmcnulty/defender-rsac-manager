using System.Text.RegularExpressions;

namespace DeviceControl.Hunting;

public enum UsbStorReviewStatus { Corroborated, Incomplete, UnsupportedPath, SerialDisagreement, ConflictingObservations }

public sealed partial record UsbStorReview(MediaFields Media, UsbStorReviewStatus Status,
    int RepeatedObservations, int SameModelObservations, int ConflictingObservations, int IncompleteObservations)
{
    internal static UsbStorReview Analyze(HuntingRow selected, IEnumerable<HuntingRow> peers)
    {
        var media = ReadMedia(selected);
        var endpoint = LiteralField(selected, "DeviceId");
        var status = CheckIdentity(media);
        if (status == UsbStorReviewStatus.Corroborated &&
            (string.IsNullOrWhiteSpace(endpoint) || endpoint != endpoint.Trim() ||
             new[] { "ActionType", "RemovableStoragePolicy", "RemovableStorageAccess", "RemovableStoragePolicyVerdict" }
                 .Any(field => string.IsNullOrWhiteSpace(LiteralField(selected, field)))))
            status = UsbStorReviewStatus.Incomplete;
        if (status != UsbStorReviewStatus.Corroborated)
            return new(media, status, 0, 0, 0, 0);

        int repeated = 0, sameModel = 0, conflicting = 0, incomplete = 0;
        foreach (var peer in peers)
        {
            var other = ReadMedia(peer);
            var modelMatches = Same(media.VendorId, other.VendorId) && Same(media.ProductId, other.ProductId);
            // Inspect all aliases for a possible collision, even when the peer has ambiguous columns.
            if (Mentions(peer, "MediaInstanceId", media.InstancePath!) ||
                Mentions(peer, "MediaSerialNumber", media.SerialNumber!) ||
                LiteralValues(peer, "MediaInstanceId").Any(path => Same(PathSerial(path.Trim()), media.SerialNumber)))
            {
                if (modelMatches && Same(media.InstancePath, other.InstancePath) &&
                    Same(media.SerialNumber, other.SerialNumber) && Same(endpoint, LiteralField(peer, "DeviceId")))
                    repeated++;
                else
                    conflicting++;
            }
            else if (CheckIdentity(other) != UsbStorReviewStatus.Corroborated)
                incomplete++;
            else if (modelMatches)
                sameModel++;
        }

        return new(media, conflicting == 0 ? status : UsbStorReviewStatus.ConflictingObservations,
            repeated, sameModel, conflicting, incomplete);
    }

    public static UsbStorReviewStatus CheckIdentity(MediaFields media)
    {
        if (string.IsNullOrEmpty(media.InstancePath) || !MediaFields.IsHexId(media.VendorId) ||
            !MediaFields.IsHexId(media.ProductId) || media.SerialNumber is not { Length: >= 4 and <= 64 } serial ||
            !serial.All(char.IsAsciiLetterOrDigit) || serial.All(ch => ch == serial[0]))
            return UsbStorReviewStatus.Incomplete;
        var pathSerial = PathSerial(media.InstancePath);
        if (pathSerial is null)
            return UsbStorReviewStatus.UnsupportedPath;
        // Compare only. SerialNumberId always comes from the separate Hunting field.
        return Same(serial, pathSerial)
            ? UsbStorReviewStatus.Corroborated : UsbStorReviewStatus.SerialDisagreement;
    }

    private static string? PathSerial(string path)
    {
        if (!path.All(char.IsAscii))
            return null;
        var match = InstancePathPattern().Match(path);
        return match.Success && match.Groups["vendor"].Value.Any(char.IsAsciiLetterOrDigit) &&
            match.Groups["product"].Value.Any(char.IsAsciiLetterOrDigit) &&
            match.Groups["revision"].Value.Any(char.IsAsciiLetterOrDigit)
            ? match.Groups["serial"].Value : null;
    }

    private static MediaFields ReadMedia(HuntingRow row) => MediaFields.Read(field => LiteralField(row, field));

    private static string? LiteralField(HuntingRow row, string name)
    {
        var fields = row.Raw.EnumerateObject().Where(field => Same(field.Name, name)).Take(2).ToArray();
        return fields is [{ Value.ValueKind: System.Text.Json.JsonValueKind.String }] ? fields[0].Value.GetString() : null;
    }

    private static bool Mentions(HuntingRow row, string name, string value) =>
        LiteralValues(row, name).Any(text => Same(text.Trim(), value));

    private static IEnumerable<string> LiteralValues(HuntingRow row, string name) =>
        row.Raw.EnumerateObject().Where(field => Same(field.Name, name) &&
            field.Value.ValueKind == System.Text.Json.JsonValueKind.String).Select(field => field.Value.GetString()!);

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    // The deliberately limited documented USBSTOR Disk form with a separately corroborated serial and literal &0 slot.
    [GeneratedRegex(@"\AUSBSTOR\\DISK&VEN_(?<vendor>[A-Z0-9_.-]{1,8})&PROD_(?<product>[A-Z0-9_.-]{1,16})&REV_(?<revision>[A-Z0-9_.-]{1,4})\\(?<serial>[A-Za-z0-9]{4,64})&0\z", RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InstancePathPattern();
}
