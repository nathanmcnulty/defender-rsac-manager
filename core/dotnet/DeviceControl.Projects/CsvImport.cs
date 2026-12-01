using System.Collections.Immutable;
using System.Text;

namespace DeviceControl.Projects;

public sealed record CsvMapping(string Name, string VendorId, string ProductId, string? SerialNumber = null);

public static class CsvImport
{
    public static ImmutableArray<string> ReadHeaders(TextReader reader)
    {
        using var records = ReadRecords(reader, preserveTerminators: false).GetEnumerator();
        return ReadHeader(records).Select(header => header.Trim()).ToImmutableArray();
    }

    public static ImportPreview Preview(Project project, TextReader reader, CsvMapping mapping) =>
        Preview(project, reader, mapping, null);

    // Map a decoded record with unambiguous source headers, retaining its physical start line.
    // A non-null callback requires a reader that supports Read() and Peek() so quoted line endings can be preserved.
    public static ImportPreview Preview(Project project, TextReader reader, CsvMapping mapping,
        Func<long, IReadOnlyList<string>, IReadOnlyList<string>, CsvMapping,
            (PeripheralCandidate? Candidate, ValidationIssue? Error)>? mapRecord)
    {
        using var records = ReadRecords(reader, preserveTerminators: mapRecord is not null).GetEnumerator();
        var headers = ReadHeader(records);
        // Mappings use the same header spellings as ReadHeaders.
        var mappingHeaders = mapRecord is null ? headers : headers.Select(header =>
            header.Replace("\r\n", "\n").Replace('\r', '\n')).ToArray();
        var name = ResolveColumn(mappingHeaders, mapping.Name);
        var vendor = ResolveColumn(mappingHeaders, mapping.VendorId);
        var product = ResolveColumn(mappingHeaders, mapping.ProductId);
        int? serial = mapping.SerialNumber is null ? null : ResolveColumn(mappingHeaders, mapping.SerialNumber);

        if (name == vendor || name == product || vendor == product ||
            serial == name || serial == vendor || serial == product)
            throw new ArgumentException("Each mapped field must use a separate CSV column.", nameof(mapping));

        if (mapRecord is not null)
        {
            var usedHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in mappingHeaders.Select(header => header.Trim()))
                if (!usedHeaders.Add(header))
                    throw new FormatException($"Duplicate CSV header '{header}'. Provenance preview requires unique headers.");
        }

        var sourceMapping = new CsvMapping(headers[name], headers[vendor], headers[product],
            serial is { } column ? headers[column] : null);
        return InventoryImport.Preview(project, Candidates());

        IEnumerable<(long Line, PeripheralCandidate? Candidate, ValidationIssue? Error)> Candidates()
        {
            while (records.MoveNext())
            {
                var (line, fields) = records.Current;
                if (fields is null)
                    yield return (line, null, new("csv", "Malformed CSV record."));
                else if (fields.Count != headers.Length)
                    yield return (line, null, new("csv", "The field count differs from the header."));
                else if (mapRecord is not null)
                {
                    var (candidate, error) = mapRecord(line, headers, fields, sourceMapping);
                    yield return (line, candidate, error);
                }
                else
                    yield return (line, new(fields[name], fields[vendor], fields[product],
                        serial is { } index ? fields[index] : null), null);
            }
        }
    }

    private static string[] ReadHeader(IEnumerator<(long Line, List<string>? Fields)> records)
    {
        if (!records.MoveNext())
            throw new FormatException("A CSV header is required.");
        var headers = records.Current.Fields ?? throw new FormatException("Malformed CSV header.");
        return headers.ToArray();
    }

    private static int ResolveColumn(string[] headers, string header)
    {
        var matches = Enumerable.Range(0, headers.Length)
            .Where(index => string.Equals(headers[index].Trim(), header, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? matches[0] :
            throw new ArgumentException($"CSV column '{header}' must match exactly one header.");
    }

    private enum FieldState { Start, Unquoted, Quoted, AfterQuote, Invalid }

    private static IEnumerable<(long Line, List<string>? Fields)> ReadRecords(
        TextReader reader, bool preserveTerminators)
    {
        var lines = preserveTerminators ? ReadPhysicalLines(reader) : ReadNormalizedLines(reader);
        long lineNumber = 0;
        long recordStart = 0;
        var fields = new List<string>();
        var field = new StringBuilder();
        var state = FieldState.Start;
        foreach (var (physicalLine, terminator) in lines)
        {
            lineNumber++;
            var line = lineNumber == 1 && physicalLine.StartsWith('\uFEFF') ? physicalLine[1..] : physicalLine;
            if (state != FieldState.Quoted)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                recordStart = lineNumber;
            }
            foreach (var character in line)
            {
                if (character == ',' && state != FieldState.Quoted)
                {
                    fields.Add(field.ToString());
                    field.Clear();
                    state = FieldState.Start;
                    continue;
                }

                switch (state)
                {
                    case FieldState.Start when character == '"':
                        state = FieldState.Quoted;
                        break;
                    case FieldState.Start:
                        field.Append(character);
                        state = FieldState.Unquoted;
                        break;
                    case FieldState.Unquoted when character != '"':
                    case FieldState.Quoted when character != '"':
                        field.Append(character);
                        break;
                    case FieldState.Quoted:
                        state = FieldState.AfterQuote;
                        break;
                    case FieldState.AfterQuote when character == '"':
                        field.Append('"');
                        state = FieldState.Quoted;
                        break;
                    default:
                        state = FieldState.Invalid;
                        break;
                }

                if (state == FieldState.Invalid)
                    break;
            }

            if (state == FieldState.Quoted)
            {
                field.Append(terminator);
                continue;
            }

            fields.Add(field.ToString());
            yield return (recordStart, state == FieldState.Invalid ? null : fields);
            fields = [];
            field.Clear();
            state = FieldState.Start;
        }

        if (state == FieldState.Quoted)
            yield return (recordStart, null);
    }

    private static IEnumerable<(string Line, string Terminator)> ReadNormalizedLines(TextReader reader)
    {
        while (reader.ReadLine() is { } line)
            yield return (line, "\n");
    }

    private static IEnumerable<(string Line, string Terminator)> ReadPhysicalLines(TextReader reader)
    {
        var line = new StringBuilder();
        for (var value = reader.Read(); value != -1; value = reader.Read())
        {
            var character = (char)value;
            if (character is not ('\r' or '\n'))
            {
                line.Append(character);
                continue;
            }

            var terminator = character == '\r' ? "\r" : "\n";
            if (character == '\r' && reader.Peek() == '\n')
            {
                reader.Read();
                terminator = "\r\n";
            }

            yield return (line.ToString(), terminator);
            line.Clear();
        }

        if (line.Length > 0)
            yield return (line.ToString(), "");
    }
}
