namespace DeviceControl.Hunting;

public sealed record ResultFilter(string Column, string Text, bool Exact = false)
{
    internal bool Matches(HuntingRow row) => row.Value(Column) is { } value && (Exact
        ? value.Equals(Text, StringComparison.OrdinalIgnoreCase)
        : value.Contains(Text, StringComparison.OrdinalIgnoreCase));
}

public static class HuntingResults
{
    public static IEnumerable<HuntingRow> Filter(this HuntingResult result, params ResultFilter[] filters) =>
        result.Rows.Where(row => filters.All(filter => filter.Matches(row)));

    public static void WriteCsv(this HuntingResult result, TextWriter writer, params ResultFilter[] filters)
    {
        WriteRecord(writer, result.Schema.Select(column => column.Name));
        foreach (var row in result.Filter(filters))
            WriteRecord(writer, result.Schema.Select(column => row.Value(column.Name) ?? ""));
    }

    private static void WriteRecord(TextWriter writer, IEnumerable<string> fields)
    {
        writer.Write(string.Join(",", fields.Select(Quote)));
        writer.Write("\r\n");
    }

    private static string Quote(string value)
    {
        var first = value.AsSpan().TrimStart();
        if ((value.Length > 0 && value[0] is '\t' or '\r' or '\n') ||
            (!first.IsEmpty && first[0] is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠'))
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
