namespace DeviceControl.Hunting;

public sealed record ResultFilter(string Column, string Text, bool Exact = false)
{
    internal bool Matches(HuntingRow row) => row.Value(Column) is { } value && (Exact
        ? value.Equals(Text, StringComparison.OrdinalIgnoreCase)
        : value.Contains(Text, StringComparison.OrdinalIgnoreCase));
}

public static class HuntingResults
{
    public const string CsvSourceHeader = "DeviceControlHuntingSource";

    private static readonly string[] CanonicalMediaFields =
        ["MediaName", "MediaInstanceId", "MediaSerialNumber", "MediaVendorId", "MediaProductId"];

    public static IEnumerable<HuntingRow> Filter(this HuntingResult result, params ResultFilter[] filters) =>
        result.Rows.Where(row => filters.All(filter => filter.Matches(row)));

    public static void WriteCsv(this HuntingResult result, TextWriter writer, params ResultFilter[] filters)
    {
        var headers = result.Schema.Select(column => column.Name).ToArray();
        if (headers.Any(IsCsvSourceHeader))
            throw new InvalidOperationException($"The hunting schema uses the reserved CSV header '{CsvSourceHeader}'.");

        var mediaFields = headers.Select(header => Array.Find(CanonicalMediaFields,
            field => header.AsSpan().Trim().Equals(field, StringComparison.OrdinalIgnoreCase))).ToArray();
        WriteRecord(writer, headers.Append(CsvSourceHeader));
        foreach (var row in result.Filter(filters))
            WriteRecord(writer, headers.Select((header, index) =>
                (mediaFields[index] is { } field ? row.TextEvidence(field) : row.Value(header)) ?? "")
                .Append("Hunting"));
    }

    public static bool IsCsvSourceHeader(string header) =>
        string.Equals(header.Trim(), CsvSourceHeader, StringComparison.OrdinalIgnoreCase);

    private static void WriteRecord(TextWriter writer, IEnumerable<string> fields)
    {
        writer.Write(string.Join(",", fields.Select(Quote)));
        writer.Write("\r\n");
    }

    private static string Quote(string value)
    {
        if (NeedsFormulaProtection(value))
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    internal static bool CouldBeFormulaEscaped(string? value) =>
        value is ['\'', ..] && NeedsFormulaProtection(value.AsSpan(1));

    private static bool NeedsFormulaProtection(ReadOnlySpan<char> value)
    {
        var first = value.TrimStart();
        return (value.Length > 0 && value[0] is '\t' or '\r' or '\n') ||
            (!first.IsEmpty && first[0] is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠');
    }
}
