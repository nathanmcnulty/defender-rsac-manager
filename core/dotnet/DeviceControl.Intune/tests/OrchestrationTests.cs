using System.Runtime.InteropServices;
using static DeviceControl.Intune.Tests.FixtureTransport;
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
    public Task CloneBindsOnlySelectedSlotAndPreservesSourceAndProfileState() => VerifyCloneBinding(journal);

    [LinuxX64Fact]
    public Task NativeJournalRecordsCloneThatBindsOnlySelectedSlot() => VerifyCloneBinding(new FileOperationJournal(directory));

    private async Task VerifyCloneBinding(IOperationJournal operationJournal)
    {
        var service = new IntuneWriteOrchestrator(transport, transport, operationJournal);
        var source = transport.States[Group];
        var profile = transport.States[ProfileA];
        var other = transport.States[ProfileB];
        var preview = await service.PreviewAsync(Clone);
        Assert.Empty(transport.Writes);
        Assert.Equal(new SettingDiff("rule", "original", "desired"), Assert.Single(preview.Diff));
        Assert.Equal(profile, Assert.Single(preview.ImpactedResources));
        Assert.Equal(2, preview.ReferencingProfiles.Length);
        Assert.False(preview.Clone!.Metadata.ContainsKey(ReferenceCount));

        var result = await service.ApplyAsync(preview, OperationId);
        var (status, detail, createdGroupId) = result;
        Assert.Equal(new ApplyResult(status, detail, createdGroupId), result);
        Assert.Equal(ApplyStatus.Verified, status);
        Assert.Equal(["create", "bind"], transport.Writes);
        Assert.Equal(profile.Version, transport.LastPrecondition);
        var currentSource = transport.States[Group];
        Assert.Equal(source.Metadata.SetItem(ReferenceCount, "1").ToArray(), currentSource.Metadata.ToArray());
        Assert.Equal(source, currentSource with { Metadata = source.Metadata });
        Assert.Equal(other, transport.States[ProfileB]);
        var updated = transport.States[ProfileA];
        Assert.Equal(profile.ReusableReferences.SetItem("selected", result.CreatedGroupId!).ToArray(),
            updated.ReusableReferences.ToArray());
        Assert.Equal(profile, updated with { ReusableReferences = profile.ReusableReferences });
        var clone = transport.States[new(ResourceKind.WindowsReusableGroup, result.CreatedGroupId!)];
        Assert.Equal("keep", clone.Settings["untouched"]);
        Assert.Equal(source.ScopeTags, clone.ScopeTags);
        Assert.Equal(source.Metadata.SetItem(ReferenceCount, "1").ToArray(), clone.Metadata.ToArray());
        Assert.Equal(new(ReconciliationStatus.VerifiedClone, result.CreatedGroupId),
            await service.ReconcileCloneAsync(Tenant, OperationId));
        Assert.Equal(ApplyStatus.AlreadyRecorded, (await service.ApplyAsync(preview, OperationId)).Status);
        Assert.Equal(["create", "bind"], transport.Writes);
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

    [Theory]
    [InlineData("3", 2)]
    [InlineData("2", 1)]
    [InlineData("1", 2)]
    [InlineData("0", 2)]
    [InlineData("2", 0)]
    [InlineData(null, 2)]
    [InlineData("invalid", 2)]
    [InlineData("2", -1)] // Two rows for the same consumer.
    public async Task IncompleteConsumerEvidenceBlocksPreviewAndApply(string? declaredCount, int listedCount)
    {
        var clone = await Service.PreviewAsync(Clone);
        var inPlace = await Service.PreviewAsync(GroupEdit);
        var source = transport.States[Group];
        transport.States[Group] = source with
        {
            Metadata = declaredCount is null ? source.Metadata.Remove(ReferenceCount)
                : source.Metadata.SetItem(ReferenceCount, declaredCount)
        };
        transport.ProjectReferences = (_, profiles) =>
            listedCount < 0 ? [profiles[0], profiles[0]] : profiles.Take(listedCount).ToArray();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.PreviewAsync(Clone));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.PreviewAsync(GroupEdit));
        foreach (var preview in new[] { clone, inPlace })
        {
            if (listedCount < 0)
                await Assert.ThrowsAsync<InvalidOperationException>(() => Service.ApplyAsync(preview, OperationId));
            else
                Assert.Equal(ApplyStatus.Drift, (await Service.ApplyAsync(preview, OperationId)).Status);
        }
        Assert.Empty(transport.Writes);
        Assert.Null(await journal.ReadAsync(OperationId, default));
    }

    [Fact]
    public async Task WritePreconditionRejectsRaceAfterReread()
    {
        var preview = await Service.PreviewAsync(GroupEdit);
        transport.BeforeWrite = () => transport.States[Group] = transport.States[Group] with { Version = "raced" };
        Assert.Equal(new ApplyResult(ApplyStatus.Stopped,
            "Could not verify settings update. Operation recorded for investigation.")
        {
            StopStage = ApplyStopStage.SettingsUpdate,
            StopReason = ApplyStopReason.AdapterFailure
        }, await Service.ApplyAsync(preview, OperationId));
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

    [Theory]
    [InlineData(false, "count")]
    [InlineData(false, "identity")]
    [InlineData(false, "unexpected consumer")]
    [InlineData(true, "count")]
    [InlineData(true, "identity")]
    [InlineData(true, "unexpected consumer")]
    public async Task CloneStageRejectsCountAndIdentityDrift(bool afterBinding, string drift)
    {
        var key = new ResourceKey(ResourceKind.WindowsReusableGroup, $"clone-{OperationId:N}");
        void IntroduceDrift()
        {
            var clone = transport.States[key];
            switch (drift)
            {
                case "count":
                    transport.States[key] = clone with { Metadata = clone.Metadata.SetItem(ReferenceCount, "2") };
                    break;
                case "identity":
                    transport.States[key] = clone with { Key = Group };
                    break;
                case "unexpected consumer":
                    var other = transport.States[ProfileB];
                    transport.ProjectReferences = (id, profiles) => id == key.Id
                        ? [other with { ReusableReferences = other.ReusableReferences.Add("extra", key.Id) }]
                        : profiles;
                    break;
            }
        }

        if (afterBinding)
            transport.AfterBinding = _ => IntroduceDrift();
        else
            transport.AfterCreate = IntroduceDrift;

        var preview = await Service.PreviewAsync(Clone);
        var result = await Service.ApplyAsync(preview, OperationId);
        Assert.Equal(ApplyStatus.Stopped, result.Status);
        Assert.Equal(key.Id, result.CreatedGroupId);
        Assert.Equal(afterBinding ? ApplyStopStage.BoundCloneReadBack : ApplyStopStage.CloneReadBack, result.StopStage);
        Assert.Equal(drift == "identity" ? ApplyStopReason.AdapterFailure : ApplyStopReason.ReadBackMismatch,
            result.StopReason);
        var stage = afterBinding ? "bound clone read-back" : "clone read-back";
        var expectedDetail = drift == "identity" ? $"Could not verify {stage}. Operation recorded for investigation."
            : $"{char.ToUpperInvariant(stage[0])}{stage[1..]} differed from the planned state.";
        Assert.Equal(expectedDetail, result.Detail);
        Assert.Equal(ApplyStatus.AlreadyRecorded, (await Service.ApplyAsync(preview, OperationId)).Status);
        Assert.Equal(ReconciliationStatus.Unresolved, (await Service.ReconcileCloneAsync(Tenant, OperationId)).Status);
        Assert.Equal(afterBinding ? new[] { "create", "bind" } : ["create"], transport.Writes);
    }

    [Fact]
    public async Task LostSourceConsumerEvidenceAfterCreateStopsBeforeBinding()
    {
        transport.AfterCreate = () => transport.ProjectReferences = (id, profiles) =>
            id == Group.Id ? profiles.Take(1).ToArray() : profiles;
        var preview = await Service.PreviewAsync(Clone);

        var result = await Service.ApplyAsync(preview, OperationId);
        Assert.Equal(ApplyStatus.Stopped, result.Status);
        Assert.Equal(ApplyStopStage.PreBindingDriftCheck, result.StopStage);
        Assert.Equal(ApplyStopReason.DriftDetected, result.StopReason);
        Assert.Equal(ApplyStatus.AlreadyRecorded, (await Service.ApplyAsync(preview, OperationId)).Status);
        Assert.Equal("create", Assert.Single(transport.Writes));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceDriftDuringBindingStopsVerification(bool tenantDrift)
    {
        transport.AfterBinding = _ =>
        {
            var source = transport.States[Group];
            transport.States[Group] = tenantDrift
                ? source with { Tenant = new("other-tenant") }
                : source with { Settings = source.Settings.SetItem("rule", "unexpected") };
        };

        var preview = await Service.PreviewAsync(Clone);
        var result = await Service.ApplyAsync(preview, OperationId);
        Assert.Equal(ApplyStatus.Stopped, result.Status);
        Assert.Equal(result.CreatedGroupId, transport.States[ProfileA].ReusableReferences["selected"]);
        Assert.Equal(ApplyStatus.AlreadyRecorded, (await Service.ApplyAsync(preview, OperationId)).Status);
        Assert.Equal(["create", "bind"], transport.Writes);
    }

    [Theory]
    [InlineData(false, "1")]
    [InlineData(true, "2")]
    public async Task BindVerifiesExpectedSourceConsumerCount(bool keepsAnotherSlot, string expectedCount)
    {
        if (keepsAnotherSlot)
        {
            var profile = transport.States[ProfileA];
            transport.States[ProfileA] = profile with
            {
                ReusableReferences = profile.ReusableReferences.SetItem("other", Group.Id)
            };
        }
        transport.AfterBinding = _ =>
        {
            var current = transport.States[Group];
            transport.States[Group] = current with { Version = "group-2" };
        };

        var result = await Service.ApplyAsync(await Service.PreviewAsync(Clone), OperationId);
        Assert.Equal(ApplyStatus.Verified, result.Status);
        Assert.Equal(expectedCount, transport.States[Group].Metadata[ReferenceCount]);
        Assert.Equal(["create", "bind"], transport.Writes);
    }

    [Fact]
    public async Task CancellationAfterCreateDispatchStopsAndAllowsReadOnlyReconciliation()
    {
        using var cancellation = new CancellationTokenSource();
        transport.AfterCreate = cancellation.Cancel;
        var preview = await Service.PreviewAsync(Clone);

        Assert.Equal(new ApplyResult(ApplyStatus.Stopped,
            "Could not verify clone creation. Operation recorded for investigation.")
        {
            StopStage = ApplyStopStage.CloneCreation,
            StopReason = ApplyStopReason.CallerCancellation
        }, await Service.ApplyAsync(preview, OperationId, cancellation.Token));
        Assert.Equal(ApplyStatus.AlreadyRecorded, (await Service.ApplyAsync(preview, OperationId)).Status);
        Assert.Equal(ReconciliationStatus.VerifiedClone, (await Service.ReconcileCloneAsync(Tenant, OperationId)).Status);
        Assert.Equal("create", Assert.Single(transport.Writes));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationAfterBindingPreservesKnownClone(bool callerCancelled)
    {
        using var caller = new CancellationTokenSource();
        using var adapter = new CancellationTokenSource();
        transport.AfterBinding = _ =>
        {
            if (callerCancelled)
                caller.Cancel();
            else
            {
                adapter.Cancel();
                adapter.Token.ThrowIfCancellationRequested();
            }
        };
        var preview = await Service.PreviewAsync(Clone);

        var result = await Service.ApplyAsync(preview, OperationId, caller.Token);
        Assert.Equal(ApplyStatus.Stopped, result.Status);
        Assert.Equal(callerCancelled ? ApplyStopStage.ProfileReadBack : ApplyStopStage.ProfileReferenceUpdate,
            result.StopStage);
        Assert.Equal(callerCancelled ? ApplyStopReason.CallerCancellation : ApplyStopReason.AdapterFailure,
            result.StopReason);
        Assert.Equal($"clone-{OperationId:N}", result.CreatedGroupId);
        Assert.Equal(ApplyStatus.AlreadyRecorded, (await Service.ApplyAsync(preview, OperationId)).Status);
        Assert.Equal(["create", "bind"], transport.Writes);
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
        Assert.Equal(new ApplyResult(ApplyStatus.Stopped, "Settings read-back differed from the planned state.")
        {
            StopStage = ApplyStopStage.SettingsReadBack,
            StopReason = ApplyStopReason.ReadBackMismatch
        }, await Service.ApplyAsync(await Service.PreviewAsync(request), OperationId));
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

    [Fact]
    public async Task JournalReadsExistingCloneSnapshot()
    {
        Directory.CreateDirectory(directory);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "journal-clone.json"),
            Path.Combine(directory, $"{OperationId:N}.json"));

        var snapshot = Assert.IsType<OperationSnapshot>(
            await new FileOperationJournal(directory).ReadAsync(OperationId, default));
        Assert.Equal(OperationId, snapshot.OperationId);
        var request = snapshot.Request;
        Assert.Equal(new ChangeRequest(Tenant, Group, WriteMode.CloneForProfile, request.Edits,
            "profile-a", "selected", "isolated"), request);
        Assert.Equal(new SettingEdit[] { new("Rule", "desired"), new("obsolete", null) }, request.Edits);

        var before = snapshot.Before;
        Assert.Equal((Tenant, Group, "source", "group-1"), (before.Tenant, before.Key, before.Name, before.Version));
        Assert.Equal(new[] { "Rule", "obsolete", "rule" }, before.Settings.Keys);
        Assert.Equal(new[] { "original", "remove", "keep" }, before.Settings.Values);
        Assert.False(before.Settings.ContainsKey("RULE"));
        Assert.Empty(before.Assignments);
        Assert.Equal(new[] { "Tag", "tag" }, before.ScopeTags);
        Assert.Empty(before.ReusableReferences);
        Assert.Equal(new KeyValuePair<string, string>(ReferenceCount, "1"), Assert.Single(before.Metadata));

        var profile = Assert.Single(snapshot.ReferencingProfiles);
        Assert.Equal((Tenant, ProfileA, "profile", "profile-1"), (profile.Tenant, profile.Key, profile.Name, profile.Version));
        Assert.Equal(new KeyValuePair<string, string>("audit", "enabled"), Assert.Single(profile.Settings));
        Assert.Equal(new KeyValuePair<string, string>("assignment-a", "included"), Assert.Single(profile.Assignments));
        Assert.Equal("profile-tag", Assert.Single(profile.ScopeTags));
        Assert.Equal(new[] { "other", "selected" }, profile.ReusableReferences.Keys);
        Assert.Equal(new[] { "other-group", "source-group" }, profile.ReusableReferences.Values);
        Assert.Equal(new KeyValuePair<string, string>("platform", "windows"), Assert.Single(profile.Metadata));

        var planned = Assert.IsType<CloneSpec>(snapshot.PlannedClone);
        Assert.Equal("isolated", planned.Name);
        Assert.Equal(new[] { "Rule", "rule" }, planned.Settings.Keys);
        Assert.Equal(new[] { "desired", "keep" }, planned.Settings.Values);
        Assert.Equal(new[] { "Tag", "tag" }, planned.ScopeTags);
        Assert.Empty(planned.Metadata);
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
