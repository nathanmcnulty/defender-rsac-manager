using System.Text.Json.Nodes;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using DeviceControl.Desktop.Hunting;
using DeviceControl.Desktop.Policies;
using DeviceControl.Formats.MacOS;
using DeviceControl.Hunting;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal static class Smoke
{
    private const string ProjectName = "Synthetic offline product smoke";
    private const string GroupId = "{11111111-1111-4111-8111-111111111111}";
    private const string RuleId = "{22222222-2222-4222-8222-222222222222}";
    private const string GroupsXml = $"""
        <Groups><Group Id="{GroupId}"><Name>Synthetic policy group</Name>
          <MatchType>MatchAny</MatchType><DescriptorIdList><PrimaryId>RemovableMediaDevices</PrimaryId></DescriptorIdList>
        </Group></Groups>
        """;
    private const string RulesXml = $$"""
        <PolicyRules><PolicyRule Id="{{RuleId}}"><Name>Block media</Name>
          <IncludedIdList><GroupId>{{GroupId}}</GroupId></IncludedIdList>
          <Entry Id="{33333333-3333-4333-8333-333333333333}"><Type>Deny</Type><Options>0</Options><AccessMask>18</AccessMask></Entry>
        </PolicyRule></PolicyRules>
        """;
    private const string MacJson = """
        {
          "groups": [{
            "$type": "device", "id": "44444444-4444-4444-8444-444444444444", "name": "Synthetic media",
            "query": { "$type": "all", "clauses": [{ "$type": "primaryId", "value": "removable_media_devices" }] }
          }],
          "rules": [{
            "id": "55555555-5555-4555-8555-555555555555", "name": "Synthetic restriction",
            "includeGroups": ["44444444-4444-4444-8444-444444444444"], "excludeGroups": [],
            "entries": [{ "$type": "removableMedia", "id": "66666666-6666-4666-8666-666666666666",
                          "enforcement": { "$type": "deny" }, "access": ["write"] }]
          }],
          "settings": { "global": { "defaultEnforcement": "allow" } }
        }
        """;
    private const string Csv = """
        unit,vid,pid,serial
        Selected,0A01,B001,SMOKE-1
        Duplicate,0a01,b001,SMOKE-1
        Invalid,wrong,B002,SMOKE-2
        Unselected,0A03,B003,SMOKE-3
        """;

    internal static bool NativePassed { get; private set; }

    internal static int RunFixtures()
    {
        try
        {
            RunWorkflows(new(), null).GetAwaiter().GetResult();
            Console.WriteLine("DESKTOP_SMOKE_OK");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"DESKTOP_SMOKE_FAILED: {error.Message}");
            return 1;
        }
    }

    internal static async Task RunNative(MainWindow window, IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            await RunWorkflows(window.Session, window);
            NativePassed = true;
            desktop.Shutdown(0);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"DESKTOP_SMOKE_FAILED: {error.Message}");
            desktop.Shutdown(1);
        }
    }

    private static async Task RunWorkflows(ProjectSession session, MainWindow? window)
    {
        var configured = Environment.GetEnvironmentVariable("DEVICECONTROL_SMOKE_PROJECT_DIR");
        if (configured is not null && !Path.IsPathFullyQualified(configured))
            throw new ArgumentException("DEVICECONTROL_SMOKE_PROJECT_DIR must be an absolute path.");
        using var temporary = configured is null ? new TemporaryWorkspace() : null;
        var root = configured ?? temporary!.Path;
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "offline-smoke.dcproject");
        var policies = new OfflinePolicies(session);

        var result = await HuntingQueries.Fixtures().RunAsync(HuntingPresets.PolicyImpact, CancellationToken.None);
        var deny = result.Rows.Single(row => row.Value("RemovableStoragePolicyVerdict") == "Deny");
        var media = MappingInput.FromHunting(DevicePlatform.Windows, deny).ToPeripheralCandidate()
            ?? throw new InvalidOperationException("Hunting fixture did not produce a Windows inventory candidate.");

        var reopeningExistingProject = File.Exists(file);
        if (!reopeningExistingProject)
        {
            Require(!Directory.EnumerateFileSystemEntries(root).Any(), "The smoke project directory must be dedicated and empty on first launch.");
            session.Create(file, ProjectName);
            var windows = session.AddGroup(Platform.Windows, "Windows inventory");
            var mac = session.AddGroup(Platform.MacOS, "Mac inventory");
            var windowsPolicy = policies.Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair,
                "Synthetic Windows policy", GroupsXml, RulesXml);
            var editor = OfflinePolicies.Read(windowsPolicy);
            var item = editor.Search(null).Single(row => row.Kind == PolicyItemKind.Group);
            policies.Edit(windowsPolicy, item, new("Renamed synthetic group", null, null));

            var profile = MacMobileConfig.Create(MacPolicy.Import(MacJson), "example.synthetic.smoke", "Synthetic macOS policy");
            var macPolicy = policies.Import(Platform.MacOS, PolicyFileFormat.MacMobileConfig,
                "Synthetic macOS policy", profile.Export(), null);
            Require(OfflinePolicies.Read(macPolicy).Report.CanExport, "Synthetic mobileconfig validation failed.");

            var preview = PreviewCsv(session.RequireProject());
            session.Apply(preview, [2, 3], Platform.Windows, windows.Id);
            var otherPreview = PreviewCsv(session.RequireProject());
            Require(otherPreview.Rows[0].Status == ImportStatus.Duplicate, "Existing inventory duplicate was missed.");
            session.Apply(otherPreview, [5], Platform.MacOS, mac.Id);
            var huntPreview = InventoryImport.Preview(session.RequireProject(),
                [new(media.Name, media.VendorId, media.ProductId, media.SerialNumber)]);
            session.Apply(huntPreview, [1], Platform.Windows, windows.Id);

            var target = policies.Targets(Platform.Windows).Single();
            var review = DenyDraftPreview.Create(result, deny.RowNumber, target.Target, target.Rules.Single(), DeniedOperation.Write);
            Require(review.OtherObservedMatches.Count == 0 && review.RowsMissingComparableIdentifier == 1 &&
                review.MediaReview is { Status: UsbStorReviewStatus.Corroborated, SameModelObservations: 1,
                    RepeatedObservations: 0, ConflictingObservations: 0, IncompleteObservations: 1 },
                "Hunting match review did not distinguish the same-model control and incomplete row.");
            policies.SaveDraft(review.Confirm(true), Platform.Windows);
            session.Save();
            Require(!session.IsDirty, "Saved project remained dirty.");
            session.Close();
        }

        var bytes = File.ReadAllBytes(file);
        session.Open(file);
        var project = session.RequireProject();
        Require(project.Name == ProjectName, "The smoke project has an unexpected identity.");
        Require(project.Groups.Length == 2 && project.Inventory.Length == 3, "Inventory or groups did not round trip.");
        var windowsGroup = project.Groups.Single(group => group.Platform == Platform.Windows);
        var macGroup = project.Groups.Single(group => group.Platform == Platform.MacOS);
        Require(windowsGroup.MemberIds.SequenceEqual(new[] { DeviceId("Selected"), DeviceId(media.Name) }) &&
            macGroup.MemberIds.SequenceEqual(new[] { DeviceId("Unselected") }), "Group memberships changed on reopening.");
        Require(Inventory.GetDetail(project, DeviceId("Selected"))?.Groups.Single().Id == windowsGroup.Id,
            "Inventory reverse membership did not round trip.");
        await CheckView<GroupsView>(window, 0);
        Marker("Groups");

        var storedWindows = project.Policies.Single(policy => policy.Platform == Platform.Windows);
        var storedEditor = OfflinePolicies.Read(storedWindows);
        var files = storedEditor.Export(PolicyFileFormat.WindowsXmlPair);
        Require(XDocument.Parse(files[0].Text).Root!.Elements("Group").Single().Attribute("Id")?.Value == GroupId &&
            storedEditor.Search("Renamed synthetic group").Count == 1 &&
            XDocument.DeepEquals(XDocument.Parse(files[1].Text), XDocument.Parse(RulesXml)),
            "Windows policy IDs, references or unrelated rule data changed.");
        var storedMac = project.Policies.Single(policy => policy.Platform == Platform.MacOS);
        var macFiles = OfflinePolicies.Read(storedMac).Export(PolicyFileFormat.MacMobileConfig);
        var reopenedProfile = MacMobileConfig.Import(macFiles.Single().Text);
        Require(JsonNode.DeepEquals(reopenedProfile.Policy.Snapshot(), JsonNode.Parse(MacJson)) &&
            XDocument.DeepEquals(XDocument.Parse(storedMac.Primary), XDocument.Parse(macFiles.Single().Text)),
            "macOS policy data or profile metadata changed.");
        await CheckView<PoliciesView>(window, 1);
        Marker("Policies");

        var draft = project.DenyDrafts.Single();
        var reopenedTarget = policies.Targets(Platform.Windows).Single();
        Require(draft.PolicyId == storedWindows.Id && draft.RuleId == RuleId &&
            reopenedTarget.Rules.Single().Id == draft.RuleId && draft.Operation == "Write" &&
            draft.ObservedPolicyName == "Block media" && draft.Source == deny.Source.Name &&
            draft.IdentifierKind == nameof(IdentifierKind.InstancePath) && draft.Product is null &&
            draft.RowNumber == deny.RowNumber && draft.MissingIdentifiers == 1,
            "Hunting draft evidence or its target references changed.");
        var policyDigest = OfflinePolicies.PolicyDigest(storedWindows);
        var evidenceDigest = OfflinePolicies.EvidenceDigest(deny);
        // Earlier fixtures contain a second observation of the selected device.
        // The .NET 8 project has no provenance. Preview 3 records policy and event evidence digests.
        var legacyProvenance = (session.FormatVersion, draft.Provenance) switch
        {
            (2, null) => true,
            (3, { MediaEvidence: null, ReviewBindingSha256: null, EventSha256: null } proof) =>
                proof.PolicySha256 == policyDigest && proof.EvidenceSha256 == evidenceDigest,
            _ => false
        };
        var legacyReview = reopeningExistingProject && legacyProvenance &&
            draft.Identifier == @"USBSTOR\SYNTHETIC-1" && draft.OtherMatches == 1;
        var currentReview = draft.Identifier == deny.Value("MediaInstanceId") && draft.OtherMatches == 0 &&
            draft.Provenance is { MediaEvidence: { SameModelObservations: 1, IncompleteObservations: 1 } } current &&
            current.PolicySha256 == policyDigest && current.EvidenceSha256 == evidenceDigest &&
            OfflinePolicies.HasReviewBinding(draft);
        Require(legacyReview || currentReview,
            $"Unexpected Hunting draft evidence after reopen (project format {session.FormatVersion}, matches {draft.OtherMatches}).");
        await CheckView<HuntingEditor>(window, 2);
        Marker("Hunting");

        var reopenedPreview = PreviewCsv(project);
        Require(reopenedPreview.Rows.Select(row => row.Status).SequenceEqual(
            new[] { ImportStatus.Duplicate, ImportStatus.Duplicate, ImportStatus.Invalid, ImportStatus.Duplicate }) &&
            reopenedPreview.Rows[0].Peripheral?.Id == DeviceId("Selected"),
            "Reopened CSV preview did not match existing inventory.");
        Marker("CSV");

        session.Close();
        window?.RefreshContext();
        Require(session.Current is null && bytes.SequenceEqual(File.ReadAllBytes(file)),
            "Project reopen changed the saved file.");
        Marker("ProjectReopen");

        Guid DeviceId(string name) => project.Inventory.Single(device => device.Name == name).Id;
    }

    private static ImportPreview PreviewCsv(Project project)
    {
        Require(CsvImport.ReadHeaders(new StringReader(Csv)).SequenceEqual(new[] { "unit", "vid", "pid", "serial" }),
            "CSV headers changed.");
        var preview = CsvImport.Preview(project, new StringReader(Csv), new("unit", "vid", "pid", "serial"));
        Require(preview.Rows.Length == 4 && preview.Rows[1].Status == ImportStatus.Duplicate &&
            preview.Rows[2].Status == ImportStatus.Invalid, "CSV preview did not identify rejected and duplicate rows.");
        return preview;
    }

    private static async Task CheckView<T>(MainWindow? window, int index) where T : Control
    {
        if (window is null)
            return;
        window.SelectPlatform(Platform.Windows);
        window.RefreshContext();
        window.SelectView(index);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Require(window.ActiveView is T { Bounds.Width: > 0, Bounds.Height: > 0 }, $"{typeof(T).Name} did not lay out.");
    }

    private static void Marker(string name) => Console.WriteLine($"DESKTOP_SMOKE_OK {name}");

    private static void Require(bool condition, string failure)
    {
        if (!condition)
            throw new InvalidOperationException(failure);
    }

    private sealed class TemporaryWorkspace : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("device-control-smoke-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
