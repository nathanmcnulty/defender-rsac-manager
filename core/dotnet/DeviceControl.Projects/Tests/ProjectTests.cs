using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Xunit;

namespace DeviceControl.Projects.Tests;

public sealed class ProjectTests : IDisposable
{
    private static readonly CsvMapping Mapping = new("Label", "VID", "PID", "Serial");
    private static readonly Guid GroupId = Guid.NewGuid();
    private readonly string directory = Directory.CreateTempSubdirectory("device-control-tests-").FullName;

    [Fact]
    public void PreviewReportsInvalidAndDuplicateRowsAndAppliesOnlySelection()
    {
        var project = MakeProject() with { Inventory = [new(Guid.NewGuid(), "Existing", "0abc", "0001", "Z")] };
        using var csv = new StringReader(
            "\uFEFFVID,Serial,PID,Label\r\n\r\n0ABC,Z,0001,Duplicate\r\n" +
            "1234,A,5678,\"New, \"\"quoted\"\"\r\nname\"\r\n1234,a,5678,Duplicate again\r\n" +
            "bad,B,5678,Invalid\r\n\"1234\"extra,C,5678,Malformed\r\n1234,D,5678\r\n\r\n1234,E,5678,Unselected");
        var preview = CsvImport.Preview(project, csv, Mapping);

        Assert.Equal(new long[] { 3, 4, 6, 7, 8, 9, 11 }, preview.Rows.Select(row => row.Line));
        Assert.Equal(new[] { ImportStatus.Duplicate, ImportStatus.Ready, ImportStatus.Duplicate,
            ImportStatus.Invalid, ImportStatus.Invalid, ImportStatus.Invalid, ImportStatus.Ready },
            preview.Rows.Select(row => row.Status));
        Assert.Null(preview.Rows[0].DuplicateOfLine);
        Assert.Equal(4L, preview.Rows[2].DuplicateOfLine);
        Assert.Throws<ArgumentException>(() => InventoryImport.Apply(project, preview, [4, 7], Platform.Windows, GroupId));
        Assert.Throws<ArgumentException>(() => InventoryImport.Apply(project, preview, [12], Platform.Windows, GroupId));
        Assert.Throws<ProjectConflictException>(() =>
            InventoryImport.Apply(project with { Name = "Edited" }, preview, [4], Platform.Windows, GroupId));

        var result = InventoryImport.Apply(project, preview, [3, 6, 6], Platform.Windows, GroupId);
        Assert.Equal(2, result.Inventory.Length);
        Assert.Contains("New, \"quoted\"", result.Inventory[1].Name);
        Assert.Equal(result.Inventory.Select(device => device.Id), result.Groups[0].MemberIds);
        Assert.Empty(result.Groups[1].MemberIds);
        Assert.Empty(project.Groups[0].MemberIds);
        Assert.Single(project.Inventory);

        result = Inventory.SetMembership(result, Platform.MacOS, GroupId, [result.Inventory[1].Id]);
        Assert.Equal(2, result.Groups[0].MemberIds.Length);
        Assert.Single(result.Groups[1].MemberIds);
        Assert.Equal(2, Inventory.GetDetail(result, result.Inventory[1].Id)!.Groups.Length);
        Assert.Empty(ProjectValidation.Validate(result));
    }

    [Fact]
    public void CsvKeepsPhysicalLineNumbersThroughBlankAndUnterminatedQuotedLines()
    {
        using var csv = new StringReader("Label,VID,PID,Serial\n\n\"First\n\nrecord\",1234,0001,Z\n\n\"Unterminated");
        var preview = CsvImport.Preview(MakeProject(), csv, Mapping);
        Assert.Equal(new long[] { 3, 7 }, preview.Rows.Select(row => row.Line));
        Assert.Equal("First\n\nrecord", preview.Rows[0].Peripheral!.Name);
        Assert.Equal(ImportStatus.Invalid, preview.Rows[1].Status);
    }

    [Fact]
    public void MapsUnambiguousHeaders()
    {
        Assert.Equal(new[] { "Label", "VID", "PID" },
            CsvImport.ReadHeaders(new StringReader("\uFEFF\"Label\", VID,PID")));
        Assert.Throws<ArgumentException>(() => CsvImport.Preview(MakeProject(),
            new StringReader("Label,VID,PID,VID,Serial"), Mapping));
        Assert.Throws<ArgumentException>(() => CsvImport.Preview(MakeProject(),
            new StringReader("Label,VID,PID"), new("Label", "VID", "VID")));
    }

    [Fact]
    public void RecordMappingChecksHeadersBeforeReadingRows()
    {
        var project = MakeProject();
        var duplicate = Assert.Throws<FormatException>(() => CsvImport.Preview(project,
            new StringReader("Label,VID,PID,Serial,Notes,Notes"), Mapping,
            (_, _, _, _) => throw new InvalidOperationException("Unexpected record mapping.")));
        Assert.Contains("Duplicate CSV header 'Notes'", duplicate.Message);

        var mapped = Assert.Throws<ArgumentException>(() => CsvImport.Preview(project,
            new StringReader("Label,VID,PID,Serial,\" vid \""), Mapping,
            (_, _, _, _) => throw new InvalidOperationException("Unexpected record mapping.")));
        Assert.Equal("CSV column 'VID' must match exactly one header.", mapped.Message);
    }

    [Fact]
    public void SourceNeutralPreviewUsesTheSameValidationAndDuplicateRules()
    {
        var project = MakeProject();
        PeripheralCandidate[] candidates =
        [
            new("Hunting name", " 00ab ", "0001", "S"),
            new("Different name", "00AB", "0001", "s"),
            new("Invalid VID", "00000", "0001")
        ];
        var preview = InventoryImport.Preview(project, candidates);

        Assert.Equal(1L, preview.Rows[1].DuplicateOfLine);
        Assert.Equal(ImportStatus.Invalid, preview.Rows[2].Status);
        var result = InventoryImport.Apply(project, preview, [2], Platform.MacOS, GroupId);
        Assert.Equal("00AB", Assert.Single(result.Inventory).VendorId);
        Assert.Empty(result.Groups[0].MemberIds);
        Assert.Single(result.Groups[1].MemberIds);
    }

    [Fact]
    public void ValidatesDetailsAndGroupReferencesIndependentlyOfStorage()
    {
        var invalid = new Peripheral(Guid.NewGuid(), " ", "no", "FFFF", " ");
        var project = MakeProject() with { Inventory = [invalid] };
        project = project with { Groups = project.Groups.SetItem(0, project.Groups[0] with { MemberIds = [Guid.NewGuid()] }) };
        Assert.Equal(new[] { "name", "vendorId", "serialNumber" },
            Inventory.GetDetail(project, invalid.Id)!.Issues.Select(issue => issue.Path));
        Assert.Contains(ProjectValidation.Validate(project), issue => issue.Path == "groups[0].memberIds");
        Assert.Null(Inventory.GetDetail(project, Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => Inventory.SetMembership(project, Platform.MacOS, GroupId, [Guid.NewGuid()]));
    }

    [Fact]
    public void StaleSnapshotCannotSaveAnAppliedPreview()
    {
        var store = MakeStore();
        store.Create(MakeProject());
        var snapshot = store.Load();
        var preview = CsvImport.Preview(snapshot.Project, new StringReader(Fixture(1)), Mapping);
        var updated = InventoryImport.Apply(snapshot.Project, preview, [2], Platform.Windows, GroupId);
        var otherStore = new ProjectStore(store.Path);
        var other = otherStore.Load();
        var saved = otherStore.Save(other, other.Project with { Name = "Concurrent edit" });
        Assert.Throws<ProjectConflictException>(() => store.Save(snapshot, updated));
        Assert.Equal(saved.Revision, store.Load().Revision);
        Assert.Empty(store.Load().Project.Inventory);
    }

    [Fact]
    public void SavePreservesAnInPlaceEditDuringStaging()
    {
        var store = MakeStore();
        var snapshot = store.Create(MakeProject() with { Name = "Original project" });
        var externalText = File.ReadAllText(store.Path).Replace("Original project", "External project", StringComparison.Ordinal);
        var editor = new ProjectStore(store.Path)
        {
            BeforeSavePublication = () =>
            {
                Assert.Single(Directory.EnumerateFiles(directory, ".device-control-*.tmp"));
                File.WriteAllText(store.Path, externalText);
            }
        };

        Assert.Throws<ProjectConflictException>(() =>
            editor.Save(snapshot, snapshot.Project with { Name = "Local project" }));
        Assert.Equal(externalText, File.ReadAllText(store.Path));
        Assert.Equal("External project", store.Load().Project.Name);
        Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
    }

    [Fact]
    public async Task ConcurrentWritersCannotBothCommitDifferentEdits()
    {
        var store = MakeStore();
        var original = store.Create(MakeProject());
        using var start = new Barrier(2);
        Task<bool> Write(string name) => Task.Run(() =>
        {
            start.SignalAndWait();
            try
            {
                new ProjectStore(store.Path).Save(original, original.Project with { Name = name });
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        });

        var outcomes = await Task.WhenAll(Write("First"), Write("Second"));
        Assert.Single(outcomes, success => success);
        Assert.Contains(store.Load().Project.Name, new[] { "First", "Second" });
        Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
    }

    [Theory]
    [InlineData("\"version\": 2", "\"version\": 4", typeof(NotSupportedException))]
    [InlineData("\"version\": 2", "\"version\": 2, \"version\": 2", typeof(JsonException))]
    [InlineData("\"platform\": \"windows\"", "\"platform\": \"windows\", \"future\": true", typeof(JsonException))]
    [InlineData("\"platform\": \"windows\",", "", typeof(JsonException))]
    [InlineData("\"platform\": \"windows\"", "\"platform\": \"Windows, MacOS\"", typeof(JsonException))]
    [InlineData("\"platform\": \"windows\"", "\"platform\": \"Windows, Windows\"", typeof(JsonException))]
    [InlineData("\"platform\": \"windows\"", "\"platform\": \"0\"", typeof(JsonException))]
    [InlineData("\"platform\": \"windows\"", "\"platform\": \"1\"", typeof(JsonException))]
    [InlineData("\"platform\": \"windows\"", "\"platform\": 0", typeof(JsonException))]
    [InlineData("\"platform\": \"windows\"", "\"platform\": 1", typeof(JsonException))]
    public void UnsupportedOrAmbiguousDocumentsCannotBeOverwritten(string from, string to, Type error)
    {
        var store = MakeStore();
        var snapshot = store.Create(MakeProject());
        var edited = File.ReadAllText(store.Path).Replace(from, to, StringComparison.Ordinal);
        File.WriteAllText(store.Path, edited);
        Assert.Throws(error, () => store.Load());
        Assert.Throws<ProjectConflictException>(() => store.Save(snapshot, snapshot.Project));
        Assert.Throws<IOException>(() => store.Create(MakeProject()));
        Assert.Equal(edited, File.ReadAllText(store.Path));
        Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
    }

    [Theory]
    [InlineData("policies", "[]")]
    [InlineData("policies", "null")]
    [InlineData("denyDrafts", "[]")]
    [InlineData("denyDrafts", "null")]
    public void RejectsVersionOneWithVersionTwoFields(string field, string value)
    {
        var store = MakeStore();
        var snapshot = store.Create(MakeProject());
        var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(store.Path))!;
        document["version"] = 1;
        var project = document["project"]!.AsObject();
        project.Remove("policies");
        project.Remove("denyDrafts");
        project[field] = System.Text.Json.Nodes.JsonNode.Parse(value);
        var edited = document.ToJsonString();
        File.WriteAllText(store.Path, edited);

        Assert.Throws<JsonException>(() => store.Load());
        Assert.Throws<ProjectConflictException>(() => store.Save(snapshot, snapshot.Project));
        Assert.Equal(edited, File.ReadAllText(store.Path));
    }

    [Fact]
    public void UpgradesVersionOneWithoutLosingInventoryOrMembership()
    {
        var store = MakeStore();
        var original = store.Create(MakeProject()).Project;
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(store.Path))!;
        legacy["version"] = 1;
        legacy["project"]!.AsObject().Remove("policies");
        legacy["project"]!.AsObject().Remove("denyDrafts");
        File.WriteAllText(store.Path, legacy.ToJsonString());

        var loaded = store.Load();
        Assert.Equal(1, loaded.FormatVersion);
        Assert.Equal(original.Inventory.AsEnumerable(), loaded.Project.Inventory.AsEnumerable());
        Assert.Equal(original.Groups.Select(group => group.Id), loaded.Project.Groups.Select(group => group.Id));
        Assert.Equal(original.Groups.SelectMany(group => group.MemberIds), loaded.Project.Groups.SelectMany(group => group.MemberIds));
        Assert.Empty(loaded.Project.Policies);
        Assert.Empty(loaded.Project.DenyDrafts);
        var saved = store.Save(loaded, loaded.Project with { Name = "Upgraded project" });
        Assert.Equal(2, saved.FormatVersion);
        Assert.Contains("\"version\": 2", File.ReadAllText(store.Path));
    }

    [Fact]
    public void OnlyReviewedEvidenceRequiresVersionThreeAndLegacyDraftsStayUnattributed()
    {
        var store = MakeStore();
        var policy = new ProjectPolicy(Guid.NewGuid(), "Policy", Platform.Windows, "Xml", "payload", null);
        var legacy = new ProjectDenyDraft(policy.Id, "rule", "Block", "Write", "SerialNumber", "123",
            null, "fixture", 1, 0, 0);
        var original = store.Create(MakeProject() with { Policies = [policy], DenyDrafts = [legacy] });
        Assert.Equal(2, original.FormatVersion);
        var bytes = File.ReadAllBytes(store.Path);
        Assert.DoesNotContain("provenance", Encoding.UTF8.GetString(bytes));
        var reopened = store.Load();
        Assert.Equal(bytes, File.ReadAllBytes(store.Path));
        Assert.Equal(legacy, Assert.Single(reopened.Project.DenyDrafts));
        var reviewed = legacy with { Provenance = new(new string('A', 64), new string('B', 64)) };
        var saved = store.Save(reopened, reopened.Project with { DenyDrafts = [legacy, reviewed] });
        Assert.Equal(3, saved.FormatVersion);
        Assert.Equal(new[] { legacy, reviewed }, store.Load().Project.DenyDrafts.AsEnumerable());

        var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(store.Path))!;
        var draft = document["project"]!["denyDrafts"]![1]!;
        draft["provenance"]!["policySha256"] = "invalid";
        File.WriteAllText(store.Path, document.ToJsonString());
        Assert.Throws<ProjectValidationException>(() => store.Load());
        document["version"] = 2;
        draft["provenance"] = null;
        File.WriteAllText(store.Path, document.ToJsonString());
        Assert.Throws<JsonException>(() => store.Load());
    }

    [Fact]
    public void ReadsExistingPlatformNamesAndKeepsTheirWireFormat()
    {
        var store = MakeStore();
        store.Create(MakeProject());
        var json = File.ReadAllText(store.Path);
        Assert.Contains("\"platform\": \"windows\"", json);
        Assert.Contains("\"platform\": \"macOS\"", json);
        File.WriteAllText(store.Path, json
            .Replace("\"platform\": \"windows\"", "\"platform\": \"Windows\"")
            .Replace("\"platform\": \"macOS\"", "\"platform\": \"MacOS\""));

        var loaded = store.Load();
        Assert.Equal(new[] { Platform.Windows, Platform.MacOS }, loaded.Project.Groups.Select(group => group.Platform));
        store.Save(loaded, loaded.Project);
        Assert.Equal(json, File.ReadAllText(store.Path));
    }

    [Fact]
    public void UnixProjectSessionRejectsLeafSymlinks()
    {
        if (OperatingSystem.IsWindows())
            return;

        var store = MakeStore();
        store.Create(MakeProject());
        var alias = new ProjectStore(Path.Combine(directory, "alias.project.json"));
        File.CreateSymbolicLink(alias.Path, store.Path);

        Assert.ThrowsAny<IOException>(() => alias.Load());
        Assert.Equal(store.Path, new FileInfo(alias.Path).LinkTarget);
        Assert.False(File.Exists(alias.Path + ".lock"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnixSaveRejectsLeafSwappedForSymlinkWithIdenticalBytes(bool duringStaging)
    {
        if (OperatingSystem.IsWindows())
            return;

        var store = MakeStore();
        var snapshot = store.Create(MakeProject());
        var originalBytes = File.ReadAllBytes(store.Path);
        var originalMode = File.GetUnixFileMode(store.Path);
        var target = Path.Combine(directory, "original.project.json");
        var editor = new ProjectStore(store.Path) { BeforeSavePublication = duringStaging ? SwapLeaf : null };
        if (!duringStaging)
            SwapLeaf();

        Assert.ThrowsAny<IOException>(() => editor.Save(snapshot, snapshot.Project with { Name = "Changed" }));
        Assert.Equal(target, new FileInfo(store.Path).LinkTarget);
        Assert.Equal(originalBytes, File.ReadAllBytes(target));
        Assert.Equal(originalMode, File.GetUnixFileMode(target));
        Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));

        void SwapLeaf()
        {
            File.Move(store.Path, target);
            File.CreateSymbolicLink(store.Path, target);
        }
    }

    [Fact]
    public void UnixSaveRejectsDifferentInodeWithIdenticalBytes()
    {
        if (OperatingSystem.IsWindows())
            return;

        var store = MakeStore();
        var snapshot = store.Create(MakeProject());
        var original = Path.Combine(directory, "original.project.json");
        File.Move(store.Path, original);
        File.Copy(original, store.Path);

        Assert.Throws<ProjectConflictException>(() => store.Save(snapshot, snapshot.Project with { Name = "Changed" }));
        Assert.Equal(File.ReadAllBytes(original), File.ReadAllBytes(store.Path));
        Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
    }

    [Fact]
    public void UnixStagingRejectsOwnershipTransfer()
    {
        if (OperatingSystem.IsWindows())
            return;

        var store = MakeStore();
        store.Create(MakeProject());
        using var staging = UnixProjectFile.Open(store.Path);
        var before = UnixProjectFile.Stat(staging.SafeFileHandle);
        var differentOwner = before.Owner with { User = before.Owner.User ^ 1u };

        Assert.Throws<IOException>(() => UnixProjectFile.PreserveOwnership(staging.SafeFileHandle, differentOwner));
        Assert.Equal(before, UnixProjectFile.Stat(staging.SafeFileHandle));
    }

    [Fact]
    public void UnixProjectPublicationPreservesADestinationCreatedAfterStaging()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;

        var staging = Path.Combine(directory, "staged");
        var destination = Path.Combine(directory, "new.dcproject");
        File.WriteAllText(staging, "staged project");
        Assert.False(File.Exists(destination));

        using (var competingWriter = new FileStream(destination, FileMode.CreateNew))
            competingWriter.Write("competing project"u8);

        Assert.Throws<IOException>(() => UnixProjectFile.PublishNew(staging, destination));
        Assert.Equal("competing project", File.ReadAllText(destination));
        Assert.Equal("staged project", File.ReadAllText(staging));

        File.Delete(destination);
        UnixProjectFile.PublishNew(staging, destination);
        Assert.False(File.Exists(staging));
        Assert.Equal("staged project", File.ReadAllText(destination));
    }

    [Fact]
    public void UnixProjectIsCreatedPrivateAndSavePreservesOwnerOnlyMode()
    {
        if (OperatingSystem.IsWindows())
            return;

        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var store = MakeStore();
        var initial = store.Create(MakeProject());
        Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(store.Path) & ~privateMode);

        File.SetUnixFileMode(store.Path, privateMode);
        var before = UnixProjectFile.StatLeaf(store.Path);
        var saved = store.Save(initial, initial.Project with { Name = "Private edit" });
        var after = UnixProjectFile.StatLeaf(store.Path);
        Assert.Equal(privateMode, File.GetUnixFileMode(store.Path));
        Assert.Equal(before.Owner, after.Owner);
        Assert.NotEqual(before.FileIdentity, after.FileIdentity);
        Assert.Equal(saved.Revision, store.Load().Revision);
    }

    [NativeAclFact("macos")]
    [SupportedOSPlatform("macos")]
    public void MacOSStagingRejectsInheritedAclAtCreation()
    {
        RunMacOSTool("/bin/chmod", "+a", "everyone allow read,file_inherit,only_inherit", directory);
        var ordinary = Path.Combine(directory, "ordinary.txt");
        File.WriteAllText(ordinary, "");
        Assert.Contains("everyone", RunMacOSTool("/bin/ls", "-le", ordinary));

        var staging = Path.Combine(directory, "staging.tmp");
        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = ProjectStore.CreateMacOSTemporaryFile(staging, privateMode))
        {
            Assert.Equal(0, stream.Length);
            Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(stream.SafeFileHandle) & ~privateMode);
            Assert.DoesNotContain("everyone", RunMacOSTool("/bin/ls", "-le", staging));
        }

        var store = MakeStore();
        var initial = store.Create(MakeProject());
        Assert.DoesNotContain("everyone", RunMacOSTool("/bin/ls", "-le", store.Path));
        store.Save(initial, initial.Project with { Name = "Private edit" });
        Assert.DoesNotContain("everyone", RunMacOSTool("/bin/ls", "-le", store.Path));
    }

    [NativeAclFact("macos")]
    [SupportedOSPlatform("macos")]
    public void MacOSReplacementPreservesExplicitAcl()
    {
        var store = MakeStore();
        var initial = store.Create(MakeProject());
        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(store.Path, privateMode);
        RunMacOSTool("/bin/chmod", "+a", "everyone allow read", store.Path);
        var expected = RunMacOSTool("/bin/ls", "-le", store.Path).Split('\n').Skip(1).ToArray();
        Assert.Contains(expected, line => line.Contains("everyone allow read", StringComparison.Ordinal));

        var saved = store.Save(initial, initial.Project with { Name = "Explicit ACL edit" });

        Assert.Equal(expected, RunMacOSTool("/bin/ls", "-le", store.Path).Split('\n').Skip(1).ToArray());
        Assert.Equal(privateMode, File.GetUnixFileMode(store.Path));
        Assert.Equal(saved.Revision, store.Load().Revision);
    }

    private static string RunMacOSTool(string tool, params string[] arguments)
    {
        var start = new ProcessStartInfo(tool)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output;
    }

    [NativeAclFact("windows")]
    [SupportedOSPlatform("windows")]
    public void WindowsCanSaveFileCopyOfSavedProject()
    {
        var source = MakeStore();
        var created = source.Create(MakeProject());
        source.Save(created, created.Project with { Name = "Saved source" });
        var originalBytes = File.ReadAllBytes(source.Path);
        var copy = new ProjectStore(Path.Combine(directory, "copied.project.json"));
        File.Copy(source.Path, copy.Path);
        var initial = copy.Load();
        var file = new FileInfo(copy.Path);
        var before = file.GetAccessControl();
        var expected = new RawSecurityDescriptor(before.GetSecurityDescriptorBinaryForm(), 0);

        var saved = copy.Save(initial, initial.Project with { Name = "Copied edit" });

        var after = file.GetAccessControl();
        var actual = new RawSecurityDescriptor(after.GetSecurityDescriptorBinaryForm(), 0);
        // Use boolean assertions so a failure never prints identities or ACE data.
        Assert.True(Equals(expected.Owner, actual.Owner), "Owner changed.");
        Assert.True(Equals(expected.Group, actual.Group), "Group changed.");
        Assert.Equal(before.AreAccessRulesProtected, after.AreAccessRulesProtected);
        Assert.Equal(before.AreAccessRulesCanonical, after.AreAccessRulesCanonical);
        Assert.Equal(expected.ControlFlags | (actual.ControlFlags & ControlFlags.DiscretionaryAclAutoInherited),
            actual.ControlFlags);
        Assert.Equal(expected.DiscretionaryAcl!.Revision, actual.DiscretionaryAcl!.Revision);
        Assert.True(expected.DiscretionaryAcl.Cast<GenericAce>().SequenceEqual(actual.DiscretionaryAcl.Cast<GenericAce>()),
            "Ordered DACL entries changed.");
        Assert.Equal(saved.Revision, copy.Load().Revision);
        Assert.Equal("Copied edit", copy.Load().Project.Name);
        Assert.Equal(originalBytes, File.ReadAllBytes(source.Path));
    }

    [NativeAclFact("windows")]
    [SupportedOSPlatform("windows")]
    public void WindowsCopiedProjectSaveCannotReplaceFileOpenWithoutDeleteSharing()
    {
        var source = MakeStore();
        source.Create(MakeProject());
        var copy = new ProjectStore(Path.Combine(directory, "locked-copy.project.json"));
        File.Copy(source.Path, copy.Path);
        var initial = copy.Load();
        var originalBytes = File.ReadAllBytes(copy.Path);

        using (File.Open(copy.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var failure = Assert.Throws<IOException>(() =>
                copy.Save(initial, initial.Project with { Name = "Blocked edit" }));
            Assert.Equal("Could not publish the project file.", failure.Message);
            Assert.Equal(originalBytes, File.ReadAllBytes(copy.Path));
            Assert.Empty(Directory.EnumerateFiles(directory, ".device-control-*.tmp"));
        }

        var saved = copy.Save(initial, initial.Project with { Name = "Retried edit" });
        Assert.Equal(saved.Revision, copy.Load().Revision);
    }

    [NativeAclFact("windows")]
    [SupportedOSPlatform("windows")]
    public void WindowsInheritedGrantRemainsRevocableAfterSave()
    {
        var store = MakeStore();
        store.Create(MakeProject());
        var projectBytes = File.ReadAllBytes(store.Path);
        File.Delete(store.Path);
        var parent = new DirectoryInfo(directory);
        var parentSecurity = parent.GetAccessControl(AccessControlSections.Access);
        var reader = new SecurityIdentifier(WellKnownSidType.AnonymousSid, null);
        var grant = new FileSystemAccessRule(reader, FileSystemRights.ReadData,
            InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow);
        parentSecurity.AddAccessRule(grant);
        parent.SetAccessControl(parentSecurity);

        File.WriteAllBytes(store.Path, projectBytes);
        var file = new FileInfo(store.Path);
        var initial = store.Load();
        AssertInheritedReadGrant(file, reader);
        var copy = new ProjectStore(Path.Combine(directory, "inherited-copy.project.json"));
        File.Copy(store.Path, copy.Path);
        var copiedFile = new FileInfo(copy.Path);
        AssertInheritedReadGrant(copiedFile, reader);

        var saved = store.Save(initial, initial.Project with { Name = "Inherited edit" });
        var copied = copy.Load();
        var savedCopy = copy.Save(copied, copied.Project with { Name = "Inherited copy edit" });
        AssertInheritedReadGrant(file, reader);
        AssertInheritedReadGrant(copiedFile, reader);
        parentSecurity.RemoveAccessRuleSpecific(grant);
        parent.SetAccessControl(parentSecurity);

        Assert.Empty(ReadGrantsFor(file.GetAccessControl(AccessControlSections.Access), reader));
        Assert.Empty(ReadGrantsFor(copiedFile.GetAccessControl(AccessControlSections.Access), reader));
        parentSecurity.AddAccessRule(grant);
        parent.SetAccessControl(parentSecurity);
        AssertInheritedReadGrant(file, reader);
        AssertInheritedReadGrant(copiedFile, reader);
        Assert.Equal(saved.Revision, store.Load().Revision);
        Assert.Equal(savedCopy.Revision, copy.Load().Revision);
    }

    [SupportedOSPlatform("windows")]
    private static void AssertInheritedReadGrant(FileInfo file, SecurityIdentifier sid)
    {
        var security = file.GetAccessControl(AccessControlSections.Access);
        Assert.False(security.AreAccessRulesProtected);
        Assert.True(Assert.Single(ReadGrantsFor(security, sid)).IsInherited);
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<FileSystemAccessRule> ReadGrantsFor(FileSecurity security, SecurityIdentifier sid) =>
        security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(rule => rule.IdentityReference.Equals(sid) &&
                rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & FileSystemRights.ReadData) != 0);

    [NativeAclFact("windows")]
    [SupportedOSPlatform("windows")]
    public void WindowsProtectedProjectPreservesOwnerGroupAndOrderedAces()
    {
        const AccessControlSections sections =
            AccessControlSections.Access | AccessControlSections.Owner | AccessControlSections.Group;
        var store = MakeStore();
        var initial = store.Create(MakeProject());
        var file = new FileInfo(store.Path);
        var before = file.GetAccessControl(sections);
        var expected = new RawSecurityDescriptor(before.GetSecurityDescriptorBinaryForm(), 0);

        var saved = store.Save(initial, initial.Project with { Name = "Protected edit" });

        var after = file.GetAccessControl(sections);
        var actual = new RawSecurityDescriptor(after.GetSecurityDescriptorBinaryForm(), 0);
        Assert.True(after.AreAccessRulesProtected);
        Assert.True(after.AreAccessRulesCanonical);
        Assert.Equal(expected.Owner, actual.Owner);
        Assert.Equal(expected.Group, actual.Group);
        Assert.Equal(expected.ControlFlags, actual.ControlFlags &
            ~(ControlFlags.DiscretionaryAclAutoInherited & ~expected.ControlFlags));
        Assert.Equal(expected.DiscretionaryAcl!.Cast<GenericAce>(), actual.DiscretionaryAcl!.Cast<GenericAce>());
        Assert.Equal(saved.Revision, store.Load().Revision);
    }

    [NativeAclFact("windows")]
    [SupportedOSPlatform("windows")]
    public void WindowsProjectIsCreatedPrivateAndSaveKeepsCustomAccessRules()
    {
        var store = MakeStore();
        var initial = store.Create(MakeProject());
        var file = new FileInfo(store.Path);
        var security = file.GetAccessControl(AccessControlSections.Access);
        using var identity = WindowsIdentity.GetCurrent();
        var ownerRule = Assert.Single(security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>());
        Assert.Equal(identity.User, ownerRule.IdentityReference);
        Assert.True(security.AreAccessRulesProtected);

        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        security.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(security);
        var expected = file.GetAccessControl(AccessControlSections.Access)
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access);

        var saved = store.Save(initial, initial.Project with { Name = "Private edit" });
        Assert.Equal(expected, file.GetAccessControl(AccessControlSections.Access)
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        Assert.Equal(saved.Revision, store.Load().Revision);
    }

    [Fact]
    public void TenThousandPeripheralFixtureCanPreviewApplySaveReloadAndSearch()
    {
        const int count = 10_000;
        var store = MakeStore();
        var initial = store.Create(MakeProject());
        using var csv = new StringReader(Fixture(count));
        var preview = CsvImport.Preview(initial.Project, csv, Mapping);
        Assert.Equal(count, preview.Rows.Length);
        Assert.All(preview.Rows, row => Assert.Equal(ImportStatus.Ready, row.Status));
        var updated = InventoryImport.Apply(initial.Project, preview, preview.Rows.Select(row => row.Line), Platform.MacOS, GroupId);
        store.Save(initial, updated);

        var loaded = store.Load().Project;
        Assert.Equal(count, loaded.Inventory.Length);
        Assert.Equal(count, loaded.Groups[1].MemberIds.Length);
        Assert.Empty(loaded.Groups[0].MemberIds);
        var match = Assert.Single(Inventory.Search(loaded, "serial-09999"));
        var detail = Inventory.GetDetail(loaded, match.Id)!;
        Assert.Empty(detail.Issues);
        Assert.Equal(Platform.MacOS, Assert.Single(detail.Groups).Platform);
    }

    private static string Fixture(int count)
    {
        var csv = new StringBuilder("Label,VID,PID,Serial\n");
        for (var index = 0; index < count; index++)
            csv.AppendLine(FormattableString.Invariant($"Peripheral {index:D5},1234,5678,SERIAL-{index:D5}"));
        return csv.ToString();
    }

    private ProjectStore MakeStore() => new(Path.Combine(directory, "test.project.json"));

    private static Project MakeProject() => Project.Create("Test") with
    {
        Groups = [new(GroupId, "Windows", Platform.Windows, []), new(GroupId, "macOS", Platform.MacOS, [])]
    };

    public void Dispose() => Directory.Delete(directory, recursive: true);
}

internal sealed class NativeAclFactAttribute : FactAttribute
{
    public NativeAclFactAttribute(string platform)
    {
        if (!OperatingSystem.IsOSPlatform(platform))
            Skip = $"Requires {platform}.";
    }
}
