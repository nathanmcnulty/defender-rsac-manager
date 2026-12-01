using System.Collections.ObjectModel;

namespace DeviceControl.Hunting;

public enum DevicePlatform { Windows, MacOS }
public enum IdentifierKind { InstancePath, SerialNumber, VendorProduct }
public enum CsvOrigin { Unclassified, IndependentInventory }

public sealed record DeviceIdentifier(IdentifierKind Kind, string Value, string? Product = null);

public sealed record MediaFields(string? InstancePath, string? SerialNumber, string? VendorId, string? ProductId)
{
    public static MediaFields Read(Func<string, string?> field) =>
        new(field("MediaInstanceId"), field("MediaSerialNumber"), field("MediaVendorId"), field("MediaProductId"));

    internal DeviceIdentifier? Get(DevicePlatform platform, IdentifierKind kind) => kind switch
    {
        IdentifierKind.InstancePath when platform == DevicePlatform.Windows && IsLiteral(InstancePath) =>
            new(kind, InstancePath!),
        IdentifierKind.SerialNumber when IsLiteral(SerialNumber) => new(kind, SerialNumber!),
        IdentifierKind.VendorProduct when IsHexId(VendorId) && IsHexId(ProductId) => new(kind, VendorId!, ProductId),
        _ => null
    };

    internal static bool IsLiteral(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value == value.Trim() && !value.Any(character => char.IsControl(character) || character is '*' or '?');

    internal static bool IsHexId(string? value) => value is { Length: 4 } && value.All(Uri.IsHexDigit);
}

public sealed record PeripheralCandidateInput(string Name, string VendorId, string ProductId, string? SerialNumber = null);

public abstract record MappingEvidence;
public sealed record HuntingEvidence(HuntingRow Row) : MappingEvidence;

public sealed record CsvEvidence : MappingEvidence
{
    public CsvEvidence(string source, int recordNumber, IReadOnlyDictionary<string, string?> fields,
        CsvOrigin origin = CsvOrigin.Unclassified)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordNumber);
        if (!Enum.IsDefined(origin))
            throw new ArgumentOutOfRangeException(nameof(origin));
        Source = source;
        RecordNumber = recordNumber;
        Fields = new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>(fields, StringComparer.Ordinal));
        Origin = origin;
    }

    public string Source { get; }
    public int RecordNumber { get; }
    public IReadOnlyDictionary<string, string?> Fields { get; }
    public CsvOrigin Origin { get; }

    internal bool IsMarkedHuntingExport => Fields.Keys.Any(HuntingResults.IsCsvSourceHeader);

    internal bool IsIndependentInventory => Origin == CsvOrigin.IndependentInventory && !IsMarkedHuntingExport;
}

public sealed record MappingInput
{
    private MappingInput(DevicePlatform platform, string? name, MediaFields media, MappingEvidence evidence)
    {
        if (!Enum.IsDefined(platform))
            throw new ArgumentOutOfRangeException(nameof(platform));
        Platform = platform;
        Name = name;
        Media = media;
        Evidence = evidence;
    }

    public DevicePlatform Platform { get; }
    public string? Name { get; }
    public MediaFields Media { get; }
    public MappingEvidence Evidence { get; }

    public bool RequiresPlatformValidation =>
        Platform == DevicePlatform.MacOS && Evidence is not CsvEvidence { IsIndependentInventory: true };

    public bool HasAmbiguousCsvSerial =>
        Evidence is CsvEvidence { IsIndependentInventory: false } &&
        HuntingResults.CouldBeFormulaEscaped(Media.SerialNumber);

    public long SourceRowNumber => Evidence switch
    {
        HuntingEvidence hunting => hunting.Row.RowNumber,
        CsvEvidence csv => csv.RecordNumber,
        _ => throw new InvalidOperationException("Unknown mapping evidence.")
    };

    public PeripheralCandidateInput? ToPeripheralCandidate()
    {
        if (RequiresPlatformValidation || string.IsNullOrWhiteSpace(Name) ||
            !MediaFields.IsHexId(Media.VendorId) || !MediaFields.IsHexId(Media.ProductId) ||
            HasAmbiguousCsvSerial ||
            (!string.IsNullOrEmpty(Media.SerialNumber) && !MediaFields.IsLiteral(Media.SerialNumber)))
            return null;

        return new(Name, Media.VendorId!, Media.ProductId!,
            string.IsNullOrEmpty(Media.SerialNumber) ? null : Media.SerialNumber);
    }

    // Platform is an explicit mapping choice. DeviceName and media identifiers do not establish endpoint OS.
    public static MappingInput FromHunting(DevicePlatform platform, HuntingRow row) =>
        new(platform, row.TextEvidence("MediaName"), MediaFields.Read(row.TextEvidence), new HuntingEvidence(row));

    // Resolve canonical names to source headers. Values come from the cited record.
    public static MappingInput FromCsv(DevicePlatform platform, CsvEvidence evidence, Func<string, string?> sourceHeader)
    {
        string? ReadField(string canonicalName) =>
            sourceHeader(canonicalName) is { } header && evidence.Fields.TryGetValue(header, out var value)
                ? value
                : null;

        return new(platform, ReadField("MediaName"), MediaFields.Read(ReadField), evidence);
    }
}
