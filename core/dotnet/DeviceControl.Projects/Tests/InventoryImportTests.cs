using Xunit;

namespace DeviceControl.Projects.Tests;

public sealed class InventoryImportTests
{
    [Fact]
    public void MappingIssueRejectsValidCandidateAtItsPhysicalLine()
    {
        var project = CreateProject();
        const string csv = "Label,VID,PID\r\n\r\n\"First\r\nDevice\",1234,0002\r\nNext,1234,0002";
        using var reader = new StringReader(csv);
        var issue = new ValidationIssue("Label", "Mapping rejected the record.");

        var preview = CsvImport.Preview(project, reader, new("Label", "VID", "PID"),
            (line, _, fields, _) => (new(fields[0], fields[1], fields[2]), line == 3 ? issue : null));

        Assert.Collection(preview.Rows, row =>
        {
            Assert.Equal(3L, row.Line);
            Assert.Equal(ImportStatus.Invalid, row.Status);
            Assert.Null(row.Peripheral);
            Assert.Same(issue, Assert.Single(row.Issues));
        }, row =>
        {
            Assert.Equal(5L, row.Line);
            Assert.Equal(ImportStatus.Ready, row.Status);
        });
        var error = Assert.Throws<ArgumentException>(() => Apply(project, preview, 3));
        Assert.Equal("selectedLines", error.ParamName);
        Assert.Contains("row 3 is invalid", error.Message);
    }

    [Fact]
    public void EmptySelectionReturnsOriginalProject()
    {
        var project = CreateProject();
        var preview = InventoryImport.Preview(project, [new PeripheralCandidate("New device", "1234", "0002")]);

        Assert.Same(project, Apply(project, preview));
        Assert.Throws<ProjectConflictException>(() => Apply(project with { Name = "Edited" }, preview));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExistingDeviceOnlyChangesProjectWhenAddedToGroup(bool alreadyMember)
    {
        var project = CreateProject(alreadyMember);
        var device = Assert.Single(project.Inventory);
        var preview = InventoryImport.Preview(project,
            [new PeripheralCandidate("Duplicate", device.VendorId, device.ProductId)]);
        Assert.Equal(ImportStatus.Duplicate, Assert.Single(preview.Rows).Status);

        var result = Apply(project, preview, 1, 1);

        if (alreadyMember)
            Assert.Same(project, result);
        else
        {
            Assert.NotSame(project, result);
            Assert.Same(device, Assert.Single(result.Inventory));
            Assert.Equal(device.Id, Assert.Single(Assert.Single(result.Groups).MemberIds));
            Assert.Empty(Assert.Single(project.Groups).MemberIds);
        }
    }

    [Theory]
    [InlineData(2L, "row 2 is invalid")]
    [InlineData(3L, "selected rows are absent")]
    public void NoOpSelectionStillRejectsInvalidOrAbsentLines(long selectedLine, string expectedMessage)
    {
        var project = CreateProject(alreadyMember: true);
        var preview = InventoryImport.Preview(project,
            [new PeripheralCandidate("Duplicate", "1234", "0001"), new("", "1234", "0002")]);

        var error = Assert.Throws<ArgumentException>(() => Apply(project, preview, 1, selectedLine));

        Assert.Equal("selectedLines", error.ParamName);
        Assert.Contains(expectedMessage, error.Message);
    }

    private static Project CreateProject(bool alreadyMember = false)
    {
        var device = new Peripheral(Guid.NewGuid(), "Existing device", "1234", "0001");
        var group = new PeripheralGroup(Guid.NewGuid(), "Test group", Platform.Windows,
            alreadyMember ? [device.Id] : []);
        return Project.Create("Test") with { Inventory = [device], Groups = [group] };
    }

    private static Project Apply(Project project, ImportPreview preview, params long[] lines) =>
        InventoryImport.Apply(project, preview, lines, Platform.Windows, project.Groups[0].Id);
}
