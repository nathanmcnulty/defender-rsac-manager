using Xunit;

namespace DeviceControl.Projects.Tests;

public sealed class CsvProvenanceTests
{
    private static readonly CsvMapping Mapping = new("Label", "VID", "PID");

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    [InlineData("\r")]
    public void ProvenanceMappingReceivesOriginalDecodedFields(string terminator)
    {
        var csv = "\uFEFF\"Label\",VID,PID,Notes\r\n \r" +
            $"\"Device, \"\"quoted\"\"{terminator}name\",1234,0001,\"first{terminator}{terminator}last\"\n" +
            "\"bad\"suffix,1234,0001,ignored\r\nToo few,1234,0001\r" +
            "Next,1234,0002,\r\n\"Unterminated\r";
        var records = new List<(long Line, string[] Values)>();

        var preview = CsvImport.Preview(Project.Create("Test"), new StringReader(csv), Mapping,
            (line, headers, values, mapping) =>
            {
                Assert.Equal(new[] { "Label", "VID", "PID", "Notes" }, headers);
                Assert.Equal(Mapping, mapping);
                records.Add((line, values.ToArray()));
                return (new(values[0], values[1], values[2]), null);
            });

        Assert.Equal(new long[] { 3, 9 }, records.Select(record => record.Line));
        Assert.Equal(new[] { $"Device, \"quoted\"{terminator}name", "1234", "0001",
            $"first{terminator}{terminator}last" }, records[0].Values);
        Assert.Equal(new[] { "Next", "1234", "0002", "" }, records[1].Values);
        Assert.Equal(new long[] { 3, 7, 8, 9, 10 }, preview.Rows.Select(row => row.Line));
        Assert.Equal(new[] { ImportStatus.Ready, ImportStatus.Invalid, ImportStatus.Invalid,
            ImportStatus.Ready, ImportStatus.Invalid }, preview.Rows.Select(row => row.Status));
    }

    [Fact]
    public void HeaderPickerSpellingMapsToOriginalSourceHeader()
    {
        const string csv = "\"Device\r\nLabel\",VID,PID\r\nExample,1234,0001";
        var headers = CsvImport.ReadHeaders(new StringReader(csv));
        Assert.Equal("Device\nLabel", headers[0]);

        var preview = CsvImport.Preview(Project.Create("Test"), new StringReader(csv),
            Mapping with { Name = headers[0] }, (_, sourceHeaders, values, sourceMapping) =>
            {
                Assert.Equal("Device\r\nLabel", sourceHeaders[0]);
                Assert.Equal(sourceHeaders[0], sourceMapping.Name);
                return (new(values[0], values[1], values[2]), null);
            });

        Assert.Equal(ImportStatus.Ready, Assert.Single(preview.Rows).Status);
    }

    [Fact]
    public void IndependentInventoryKeepsLfNormalization()
    {
        var preview = CsvImport.Preview(Project.Create("Test"),
            new StringReader("Label,VID,PID\r\n\"A\r\nB\rC\nD\",1234,0001"), Mapping);

        Assert.Equal("A\nB\nC\nD", Assert.Single(preview.Rows).Peripheral!.Name);
    }
}
