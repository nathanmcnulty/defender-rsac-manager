using System.Runtime.InteropServices;
using Xunit;

namespace DeviceControl.Intune.Tests;

public sealed class OrchestrationTests : IDisposable
{
    private static readonly TenantScope Tenant = new("fixture-tenant");
    private static readonly ResourceKey Group = new(ResourceKind.WindowsReusableGroup, "source-group");
    private static readonly ResourceKey ProfileA = new(ResourceKind.WindowsProfile, "profile-a");
    private static readonly ResourceKey ProfileB = new(ResourceKind.WindowsProfile, "profile-b");
    private static readonly ResourceKey Mac = new(ResourceKind.MacCustomConfig, "mac-config");
    private static readonly Guid OperationId = Guid.Parse("9485c8c7-95ba-4172-a440-a5b87e869701");
    private readonly FixtureTransport transport = new();
    private readonly string directory = Path.Combine(AppContext.BaseDirectory, $"intune-test-{Guid.NewGuid():N}");

    private readonly IOperationJournal journal = new FixtureJournal();
    private IntuneWriteOrchestrator Service => new(transport, transport, journal);
    private static ChangeRequest GroupEdit => new(Tenant, Group, WriteMode.InPlace, [new("rule", "desired")]);
    private static ChangeRequest Clone => GroupEdit with
    {
        Mode = WriteMode.CloneForProfile,
        ProfileId = ProfileA.Id,
        ReferenceSlot = "selected",
        CloneName = "isolated"
    };

    [Fact]
    public async Task CloneBindsOnlySelectedSlotAndPreservesSourceAndProfileState()
    {
        var source = transport.States[Group];
        var profile = transport.States[ProfileA];
        var other = transport.States[ProfileB];
        var preview = await Service.PreviewAsync(Clone);
        Assert.Empty(transport.Writes);
        Assert.Equal(new SettingDiff("rule", "original", "desired"), Assert.Single(preview.Diff));
        Assert.Equal(profile, Assert.Single(preview.ImpactedResources));
        Assert.Equal(2, preview.ReferencingProfiles.Length);

        var result = await Service.ApplyAsync(preview, OperationId);
        Assert.Equal(ApplyStatus.Verified, result.Status);
        Assert.Equal(["create", "bind"], transport.Writes);
        Assert.Equal(profile.Version, transport.LastPrecondition);
        Assert.Equal(source, transport.States[Group]);
        Assert.Equal(other, transport.States[ProfileB]);
        var updated = transport.States[ProfileA];
        Assert.Equal(profile.ReusableReferences.SetItem("selected", result.CreatedGroupId!).ToArray(),
            updated.ReusableReferences.ToArray());
        Assert.Equal(profile, updated with { ReusableReferences = profile.ReusableReferences });
        var clone = transport.States[new(ResourceKind.WindowsReusableGroup, result.CreatedGroupId!)];
        Assert.Equal("keep", clone.Settings["untouched"]);
        Assert.Equal(source.ScopeTags, clone.ScopeTags);
        Assert.Equal(source.Metadata, clone.Metadata);
    }

    [Theory]
    [InlineData(ResourceKind.WindowsReusableGroup, "source-group", "rule", "group-1", 2)]
    [InlineData(ResourceKind.WindowsProfile, "profile-a", "audit", "a-1", 1)]
    [InlineData(ResourceKind.MacCustomConfig, "mac-config", "payload", null, 1)]
    public Task InPlaceSnapshotsAndVerifiesNarrowUpdate(ResourceKind kind, string id, string setting,
        string? version, int impacted) =>
        VerifyInPlaceUpdate(journal, kind, id, setting, version, impacted);

    [LinuxX64Theory]
    [InlineData(ResourceKind.WindowsReusableGroup, "source-group", "rule", "group-1", 2)]
    [InlineData(ResourceKind.WindowsProfile, "profile-a", "audit", "a-1", 1)]
    [InlineData(ResourceKind.MacCustomConfig, "mac-config", "payload", null, 1)]
    public Task NativeJournalSnapshotsAndVerifiesNarrowUpdate(ResourceKind kind, string id, string setting,
        string? version, int impacted) =>
        VerifyInPlaceUpdate(new FileOperationJournal(directory), kind, id, setting, version, impacted);

    private async Task VerifyInPlaceUpdate(IOperationJournal operationJournal, ResourceKind kind, string id,
        string setting, string? version, int impacted)
    {
        var service = new IntuneWriteOrchestrator(transport, transport, operationJournal);
        var target = new ResourceKey(kind, id);
        var original = transport.States[target];
        var preview = await service.PreviewAsync(new(Tenant, target, WriteMode.InPlace, [new(setting, null)]));
        Assert.Equal(impacted, preview.ImpactedResources.Length);
        transport.BeforeWrite = () =>
        {
            var saved = operationJournal.ReadAsync(OperationId, default).GetAwaiter().GetResult();
            Assert.NotNull(saved);
            Assert.Equal(original.Settings.ToArray(), saved.Before.Settings.ToArray());
            Assert.Equal(original.Assignments.ToArray(), saved.Before.Assignments.ToArray());
            Assert.Equal(impacted == 2 ? 2 : 0, saved.ReferencingProfiles.Length);
        };

        Assert.Equal(ApplyStatus.Verified, (await service.ApplyAsync(preview, OperationId)).Status);
        Assert.Equal(version, transport.LastPrecondition);
        Assert.Equal($"update:{kind}", Assert.Single(transport.Writes));
        var actual = transport.States[target];
        Assert.Equal(original.Settings.Remove(setting).ToArray(), actual.Settings.ToArray());
        Assert.Equal(original, actual with { Settings = original.Settings, Version = original.Version });
    }

    [Theory]
    [InlineData("version")]
    [InlineData("assignment")]
    [InlineData("new profile")]
    public async Task DriftBlocksWrites(string drift)
    {
        var preview = await Service.PreviewAsync(GroupEdit);
        var profile = transport.States[ProfileB];
        var group = transport.States[Group];
        switch (drift)
        {
            case "version":
                transport.States[Group] = group with { Version = "changed" };
                break;
            case "assignment":
                transport.States[ProfileB] = profile with { Assignments = profile.Assignments.Clear() };
                break;
            case "new profile":
                var key = ProfileB with { Id = "unexpected-profile" };
                transport.States.Add(key, profile with { Key = key });
                break;
        }
        Assert.Equal(ApplyStatus.Drift, (await Service.ApplyAsync(preview, OperationId)).Status);
        Assert.Empty(transport.Writes);
        Assert.Null(await journal.ReadAsync(OperationId, default));
    }

    [Fact]
    public async Task WritePreconditionRejectsRaceAfterReread()
    {
        var preview = await Service.PreviewAsync(GroupEdit);
        transport.BeforeWrite = () => transport.States[Group] = transport.States[Group] with { Version = "raced" };
        Assert.Equal(ApplyStatus.Stopped, (await Service.ApplyAsync(preview, OperationId)).Status);
        Assert.Equal("group-1", transport.LastPrecondition);
        Assert.Equal("original", transport.States[Group].Settings["rule"]);
    }

    [Theory]
    [InlineData("creation failed", "unresolved")]
    [InlineData("lost response", "verified")]
    [InlineData("bad clone", "unresolved")]
    [InlineData("profile drift", "verified")]
    public async Task CloneStopsBeforeBindingAndReconcilesReadOnly(string failure, string resolution)
    {
        transport.RejectCreate = failure == "creation failed";
        transport.LoseCreateResponse = failure == "lost response";
        transport.CorruptReadBack = failure == "bad clone";
        if (failure == "profile drift")
            transport.AfterCreate = () => transport.States[ProfileA] = transport.States[ProfileA] with { Version = "raced" };

        var preview = await Service.PreviewAsync(Clone);
        Assert.Equal(ApplyStatus.Stopped, (await Service.ApplyAsync(preview, OperationId)).Status);
        Assert.Equal(ApplyStatus.AlreadyRecorded, (await Service.ApplyAsync(preview, OperationId)).Status);
        Assert.Equal(ReconciliationStatus.UnknownOperation,
            (await Service.ReconcileCloneAsync(new("other-tenant"), OperationId)).Status);
        var reconciliation = await Service.ReconcileCloneAsync(Tenant, OperationId);
        Assert.Equal(resolution == "verified" ? ReconciliationStatus.VerifiedClone : ReconciliationStatus.Unresolved,
            reconciliation.Status);
        Assert.Equal("create", Assert.Single(transport.Writes));
        Assert.Equal(Group.Id, transport.States[ProfileA].ReusableReferences["selected"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CloneDriftDuringBindingStopsVerification(bool settingsDrift)
    {
        transport.AfterBinding = key =>
        {
            var clone = transport.States[key];
            transport.States[key] = settingsDrift
                ? clone with { Settings = clone.Settings.SetItem("rule", "unexpected") }
                : clone with { ScopeTags = clone.ScopeTags.Add("unexpected") };
        };

        var result = await Service.ApplyAsync(await Service.PreviewAsync(Clone), OperationId);
        Assert.Equal(ApplyStatus.Stopped, result.Status);
        Assert.Equal(result.CreatedGroupId, transport.States[ProfileA].ReusableReferences["selected"]);
        Assert.Equal(["create", "bind"], transport.Writes);
    }

    [Fact]
    public async Task CancellationAfterCreateDispatchStopsAndAllowsReadOnlyReconciliation()
    {
        using var cancellation = new CancellationTokenSource();
        transport.AfterCreate = cancellation.Cancel;
        var preview = await Service.PreviewAsync(Clone);

        Assert.Equal(ApplyStatus.Stopped, (await Service.ApplyAsync(preview, OperationId, cancellation.Token)).Status);
        Assert.Equal(ApplyStatus.AlreadyRecorded, (await Service.ApplyAsync(preview, OperationId)).Status);
        Assert.Equal(ReconciliationStatus.VerifiedClone, (await Service.ReconcileCloneAsync(Tenant, OperationId)).Status);
        Assert.Equal("create", Assert.Single(transport.Writes));
    }

    [Fact]
    public async Task BindingFailureStopsAndMultipleOperationMatchesRemainUnresolved()
    {
        transport.RejectBinding = true;
        var result = await Service.ApplyAsync(await Service.PreviewAsync(Clone), OperationId);
        Assert.Equal(ApplyStatus.Stopped, result.Status);
        Assert.Equal(["create", "bind"], transport.Writes);
        Assert.Equal(Group.Id, transport.States[ProfileA].ReusableReferences["selected"]);

        var clone = transport.States[new(ResourceKind.WindowsReusableGroup, result.CreatedGroupId!)];
        var extra = clone.Key with { Id = "duplicate" };
        transport.States.Add(extra, clone with { Key = extra });
        transport.AddCorrelation(OperationId, extra);
        Assert.Equal(ReconciliationStatus.Unresolved, (await Service.ReconcileCloneAsync(Tenant, OperationId)).Status);
        Assert.Equal(["create", "bind"], transport.Writes);
    }

    [Fact]
    public async Task ReadBackDetectsLostAssignment()
    {
        transport.CorruptReadBack = true;
        var request = new ChangeRequest(Tenant, Mac, WriteMode.InPlace, [new("payload", "new synthetic payload")]);
        Assert.Equal(ApplyStatus.Stopped, (await Service.ApplyAsync(await Service.PreviewAsync(request), OperationId)).Status);
        Assert.Equal("update:MacCustomConfig", Assert.Single(transport.Writes));
    }

    [Fact]
    public async Task WrongTenantOrReferenceAndInvalidModesFailClosed()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.PreviewAsync(Clone with { Tenant = new("wrong") }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.PreviewAsync(Clone with { ReferenceSlot = "other" }));
        await Assert.ThrowsAsync<ArgumentException>(() => Service.PreviewAsync(Clone with { Target = Mac }));
        Assert.Empty(transport.Writes);
    }

    [Fact]
    public async Task NoOpDoesNotWriteOrSnapshot()
    {
        var request = GroupEdit with { Edits = [new("rule", "original"), new("missing", null)] };
        Assert.Equal(ApplyStatus.NoChanges, (await Service.ApplyAsync(await Service.PreviewAsync(request), OperationId)).Status);
        Assert.Empty(transport.Writes);
        Assert.Null(await journal.ReadAsync(OperationId, default));
    }

    [Fact]
    public async Task StaleNoOpReturnsDriftWithoutWritingOrSnapshotting()
    {
        var preview = await Service.PreviewAsync(GroupEdit with { Edits = [new("rule", "original")] });
        var group = transport.States[Group];
        transport.States[Group] = group with { Settings = group.Settings.SetItem("rule", "drifted") };

        Assert.Equal(ApplyStatus.Drift, (await Service.ApplyAsync(preview, OperationId)).Status);
        Assert.Empty(transport.Writes);
        Assert.Null(await journal.ReadAsync(OperationId, default));
    }

    [LinuxX64Fact]
    public async Task JournalRejectsVolatileFilesystemBeforeMutation()
    {
        var service = new IntuneWriteOrchestrator(transport, transport, new FileOperationJournal(Path.Combine("/dev/shm", $"intune-test-{Guid.NewGuid():N}")));
        var preview = await service.PreviewAsync(Clone);
        var failure = await Assert.ThrowsAsync<IOException>(() => service.ApplyAsync(preview, OperationId));
        Assert.Contains("filesystems", failure.Message);
        Assert.Empty(transport.Writes);
    }

    [LinuxX64Fact]
    public async Task SnapshotFailurePreventsMutation()
    {
        await File.WriteAllTextAsync(directory, "fixture path conflict");
        var service = new IntuneWriteOrchestrator(transport, transport, new FileOperationJournal(directory));
        var preview = await service.PreviewAsync(Clone);
        await Assert.ThrowsAnyAsync<IOException>(() => service.ApplyAsync(preview, OperationId));
        Assert.Empty(transport.Writes);
    }

    [LinuxX64Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrOrdinaryProcFdDirectoryPreventsMutation(bool exists)
    {
        Directory.CreateDirectory(directory);
        var procFd = Path.Combine(directory, "proc", "self", "fd");
        if (exists)
            Directory.CreateDirectory(procFd);

        var journalPath = Path.Combine(directory, "journal");
        var journal = new FileOperationJournal(journalPath, procFd);
        var service = new IntuneWriteOrchestrator(transport, transport, journal);
        var preview = await service.PreviewAsync(Clone);

        var failure = await Assert.ThrowsAsync<IOException>(() => service.ApplyAsync(preview, OperationId));
        Assert.Contains("procfs", failure.Message);
        Assert.Empty(transport.Writes);
        Assert.False(Directory.Exists(journalPath));
        if (exists)
            Assert.Empty(Directory.EnumerateFileSystemEntries(procFd));
    }

    [LinuxX64Fact]
    public async Task IncompleteClaimBlocksCreateAfterRestart()
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, $"{OperationId:N}.claim"), "");
        var service = new IntuneWriteOrchestrator(transport, transport, new FileOperationJournal(directory));
        var preview = await service.PreviewAsync(Clone);
        Assert.Equal(ApplyStatus.AlreadyRecorded, (await service.ApplyAsync(preview, OperationId)).Status);
        Assert.Empty(transport.Writes);
    }

    [LinuxX64Fact]
    public async Task JournalGrantsExactlyOneClaimAcrossConcurrentInstances()
    {
        var preview = await Service.PreviewAsync(Clone);
        var snapshot = new OperationSnapshot(OperationId, Clone, preview.Before, preview.ReferencingProfiles, preview.Clone);
        var nested = Path.Combine(directory, "new", "journal");
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => new FileOperationJournal(nested).TrySaveAsync(snapshot, default))));
        Assert.Single(outcomes, saved => saved);
        Assert.Equal(OperationId, (await new FileOperationJournal(nested).ReadAsync(OperationId, default))?.OperationId);
        Assert.Single(Directory.GetFiles(nested, "*.json"));
        Assert.Single(Directory.GetFiles(nested, "*.claim"));
        Assert.Empty(Directory.GetFiles(nested, "*.tmp"));
    }

    [UnsupportedJournalPlatformFact]
    public async Task JournalRejectsUnsupportedPlatformBeforeMutation()
    {
        var service = new IntuneWriteOrchestrator(transport, transport, new FileOperationJournal(directory));
        var preview = await service.PreviewAsync(Clone);

        var failure = await Assert.ThrowsAsync<PlatformNotSupportedException>(() => service.ApplyAsync(preview, OperationId));
        Assert.Contains("Linux x64", failure.Message);
        Assert.Empty(transport.Writes);
        Assert.False(Path.Exists(directory));
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
        else
            File.Delete(directory);
    }

    private sealed class FixtureJournal : IOperationJournal
    {
        private readonly Dictionary<Guid, OperationSnapshot> snapshots = new();

        public Task<bool> TrySaveAsync(OperationSnapshot operation, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(snapshots.TryAdd(operation.OperationId, operation));
        }

        public Task<OperationSnapshot?> ReadAsync(Guid operationId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(snapshots.GetValueOrDefault(operationId));
        }
    }

    private static bool IsLinuxX64 =>
        OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    private sealed class LinuxX64FactAttribute : FactAttribute
    {
        public LinuxX64FactAttribute()
        {
            if (!IsLinuxX64)
                Skip = "Requires the native Linux x64 file journal.";
        }
    }

    private sealed class LinuxX64TheoryAttribute : TheoryAttribute
    {
        public LinuxX64TheoryAttribute()
        {
            if (!IsLinuxX64)
                Skip = "Requires the native Linux x64 file journal.";
        }
    }

    private sealed class UnsupportedJournalPlatformFactAttribute : FactAttribute
    {
        public UnsupportedJournalPlatformFactAttribute()
        {
            if (IsLinuxX64)
                Skip = "Requires a platform outside the Linux x64 file journal support boundary.";
        }
    }
}
