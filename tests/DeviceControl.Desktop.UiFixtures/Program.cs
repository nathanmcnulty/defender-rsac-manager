using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Input;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DeviceControl.Desktop;
using DeviceControl.Desktop.Hunting;
using DeviceControl.Desktop.Policies;
using DeviceControl.Formats.MacOS;
using DeviceControl.Hunting;
using DeviceControl.Projects;

internal sealed partial class FixtureApp : Application
{
    private const string FirstId = "11111111-1111-4111-8111-111111111111";
    private const string SecondId = "22222222-2222-4222-8222-222222222222";
    private const string FirstWindowsId = "{" + FirstId + "}";
    private const string SecondWindowsId = "{" + SecondId + "}";
    private const string WindowsGroups = $$"""
        <Groups>
          <Group Id="{{FirstWindowsId}}"><Name>First</Name><MatchType>MatchAny</MatchType><DescriptorIdList><PrimaryId>RemovableMediaDevices</PrimaryId></DescriptorIdList></Group>
          <Group Id="{{SecondWindowsId}}"><Name>Second</Name><MatchType>MatchAny</MatchType><DescriptorIdList><PrimaryId>RemovableMediaDevices</PrimaryId></DescriptorIdList></Group>
        </Groups>
        """;
    private const string WindowsRules = $$"""
        <PolicyRules><PolicyRule Id="{33333333-3333-4333-8333-333333333333}">
          <Name>Synthetic Windows rule</Name><IncludedIdList><GroupId>{{FirstWindowsId}}</GroupId></IncludedIdList>
          <Entry Id="{44444444-4444-4444-8444-444444444444}"><Type>Deny</Type><Options>0</Options><AccessMask>18</AccessMask></Entry>
        </PolicyRule></PolicyRules>
        """;
    private const string MacJson = $$"""
        {
          "groups": [
            { "$type": "device", "id": "{{FirstId}}", "name": "First", "query": { "$type": "all", "clauses": [{ "$type": "primaryId", "value": "removable_media_devices" }] } },
            { "$type": "device", "id": "{{SecondId}}", "name": "Second", "query": { "$type": "all", "clauses": [{ "$type": "primaryId", "value": "removable_media_devices" }] } }
          ],
          "rules": [{
            "id": "33333333-3333-4333-8333-333333333333", "name": "Synthetic macOS rule", "includeGroups": ["{{FirstId}}"],
            "entries": [{ "$type": "removableMedia", "id": "44444444-4444-4444-8444-444444444444", "enforcement": { "$type": "deny" }, "access": ["write"] }]
          }],
          "settings": { "global": { "defaultEnforcement": "allow" } }
        }
        """;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--policy-export"])
        {
            ExercisePolicyExportArtifactRetention();
            ExercisePolicyHandoff();
            ExerciseMacStarterExport();
            return 0;
        }
        if (args is ["--hunting-csv-publication"])
        {
            ExerciseHuntingCsvPublication().GetAwaiter().GetResult();
            return 0;
        }
        return AppBuilder.Configure<FixtureApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }

    public override void Initialize()
    {
        Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        Styles.Add(new WorkspaceStyles());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            throw new InvalidOperationException("The UI fixtures need a desktop application lifetime.");
        var pickers = new ScriptedPicker();
        var window = new MainWindow(pickers.Open, pickers.Save, new PolicyExport(pickers.Move, pickers.MoveBackup),
            pickers.OpenIntune, pickers.OpenPolicy, pickers.NewProjectPath, () => Task.FromResult(pickers.HandoffParent));
        desktop.MainWindow = window;
        window.Opened += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            var root = CreateFixtureDirectory("device-control-ui-fixtures-");
            var exitCode = 0;
            try
            {
                switch (desktop.Args?.FirstOrDefault())
                {
                    case "--policy-selection":
                        await ExercisePolicySelection(desktop, window, pickers, root);
                        await ExerciseInventoryPolicyGroup(desktop, window, pickers, root);
                        await ExercisePolicyWorkingCopy(desktop, window, pickers, root);
                        break;
                    case "--windows-starter":
                        window.Width = 840;
                        window.Height = 600;
                        await ExerciseWindowsStarter(desktop, window, pickers, root);
                        break;
                    case "--mac-starter":
                        window.Width = 840;
                        window.Height = 600;
                        await ExerciseMacStarter(desktop, window, pickers, root);
                        break;
                    case "--reviewed-media-proposal":
                        window.Width = 840;
                        window.Height = 600;
                        await ExerciseSampleProject(desktop, window, pickers, root);
                        Console.WriteLine($"PROPOSAL_RECEIPT_ROOT {root}");
                        break;
                    case "--first-run":
                        await ExerciseFirstRun(desktop, window, pickers, root);
                        await ExerciseSampleProject(desktop, window, pickers, root);
                        break;
                    case "--project-create":
                        await ExerciseProjectCreate(desktop, window, pickers, root);
                        await ExerciseSaveCopy(window, pickers, root);
                        break;
                    case "--project-close":
                        await ExerciseClose(desktop, window, root, closeWindow: false);
                        break;
                    case "--window-close":
                        await ExerciseClose(desktop, window, root, closeWindow: true);
                        await ExerciseHuntingCsvWindowClose(desktop, root);
                        break;
                    case "--group-editor":
                        await ExerciseGroupEditor(desktop, window, root, group: true);
                        break;
                    case "--device-editor":
                        await ExerciseGroupEditor(desktop, window, root, group: false);
                        break;
                    default:
                        ExercisePolicyExportArtifactRetention();
                        ExercisePolicyHandoff();
                        ExerciseMacStarterExport();
                        await ExerciseHuntingCsvPublication();
                        await ExerciseKeyboardWorkflow(desktop, window, root);
                        await ExerciseFirstRun(desktop, window, pickers, root);
                        await ExerciseSampleProject(desktop, window, pickers, root);
                        await Exercise(desktop, window, pickers, root);
                        await ExerciseGroupsCsvRoundTrip(desktop, window, pickers, root);
                        await ExercisePolicyImport(window, pickers, root);
                        await ExercisePolicySelection(desktop, window, pickers, root);
                        await ExerciseInventoryPolicyGroup(desktop, window, pickers, root);
                        await ExercisePolicyWorkingCopy(desktop, window, pickers, root);
                        await ExerciseWindowsStarter(desktop, window, pickers, root);
                        await ExerciseMacStarter(desktop, window, pickers, root);
                        await ExerciseProjectOpen(desktop, window, pickers, root);
                        await ExerciseProjectCreate(desktop, window, pickers, root);
                        await ExerciseSaveCopy(window, pickers, root);
                        await ExerciseOfflineDenyDrafts(root, desktop, window);
                        await ExerciseClose(desktop, window, root, closeWindow: false);
                        await ExerciseClose(desktop, window, root, closeWindow: true);
                        await ExerciseHuntingCsvWindowClose(desktop, root);
                        await ExerciseGroupEditor(desktop, window, root, group: true);
                        await ExerciseGroupEditor(desktop, window, root, group: false);
                        break;
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                exitCode = 1;
            }
            finally
            {
                if (desktop.Args?.FirstOrDefault() is not ("--reviewed-media-proposal" or "--windows-starter"))
                    Directory.Delete(root, recursive: true);
                desktop.Shutdown(exitCode);
            }
        });
        base.OnFrameworkInitializationCompleted();
    }

    private static async Task ExerciseOfflineDenyDrafts(string root,
        IClassicDesktopStyleApplicationLifetime desktop, Window owner)
    {
        var session = new ProjectSession();
        var path = Path.Combine(root, "deny-drafts.dcproject");
        session.Create(path, "Offline deny drafts");
        var policies = new OfflinePolicies(session);
        var result = await HuntingQueries.Fixtures().RunAsync(HuntingPresets.PolicyImpact, CancellationToken.None);
        var deny = result.Rows.Single(row => row.Value("RemovableStoragePolicyVerdict") == "Deny");
        var ruleName = deny.Value("RemovableStoragePolicy");
        foreach (var (name, type, mask, canSave) in new[]
        {
            ("padded Deny", " Deny ", "18", true),
            ("high-bit Write", "Deny", "2147483666", true),
            ("high-bit Read only", " Deny ", "2147483657", false)
        })
        {
            var rules = WindowsRules.Replace("Synthetic Windows rule", ruleName)
                .Replace("<Type>Deny</Type>", $"<Type>{type}</Type>")
                .Replace("<AccessMask>18</AccessMask>", $"<AccessMask>{mask}</AccessMask>");
            var policy = policies.Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair, name, WindowsGroups, rules);
            Require(OfflinePolicies.Read(policy).Report.CanExport, $"{name}: Windows format validation failed.");
            var target = policies.Targets(Platform.Windows).SingleOrDefault(item => item.Target.PolicyId == policy.Id.ToString());
            Require(target is not null, $"{name}: valid Deny rule was missing from offline targets.");
            var review = DenyDraftPreview.Create(result, deny.RowNumber, target!.Target, target.Rules.Single(), DeniedOperation.Write);
            var draft = review.Confirm(true);

            if (canSave)
            {
                Require(policies.SaveDraft(draft, Platform.Windows), "The first draft was not added.");
                var afterFirst = session.Current;
                Require(!policies.SaveDraft(draft, Platform.Windows) && ReferenceEquals(afterFirst, session.Current),
                    "The same draft reported an addition or changed the project.");
            }
            else
            {
                var rejected = false;
                try
                {
                    policies.SaveDraft(draft, Platform.Windows);
                }
                catch (InvalidOperationException error) when (error.Message == "The selected rule has no deny entry for the reviewed operation.")
                {
                    rejected = true;
                }
                Require(rejected, $"{name}: saved a Write draft without a Write deny bit.");
            }
            Require(session.RequireProject().DenyDrafts.Any(item => item.PolicyId == policy.Id) == canSave,
                $"{name}: unexpected stored draft state.");
        }

        session.Save();
        Require(new ProjectStore(path).Load().Project.DenyDrafts.Length == 2, "The two confirmed Write drafts did not persist.");
        session.Open(path);
        LocalDenyDraft Review(DraftTarget selectedTarget, HuntingRow selected)
        {
            var rows = result.Rows.Select(row => row == deny ? selected : row).ToArray();
            var rerun = result with { Source = selected.Source, Rows = Array.AsReadOnly(rows) };
            return DenyDraftPreview.Create(rerun, selected.RowNumber, selectedTarget.Target,
                selectedTarget.Rules.Single(), DeniedOperation.Write).Confirm(true);
        }

        var originalTarget = policies.Targets(Platform.Windows).First();
        var repeated = deny with { Source = deny.Source with { RequestId = "new-request" }, RowNumber = 4 };
        Require(!policies.SaveDraft(Review(originalTarget, repeated), Platform.Windows) && !session.IsDirty,
            "A reordered event on a fresh request duplicated the saved review.");
        var originalPolicy = session.RequireProject().Policies[0];
        var group = OfflinePolicies.Read(originalPolicy).Search(null).First(item => item.Kind == PolicyItemKind.Group);
        policies.Edit(originalPolicy, group, new("Changed group", null, null));
        try
        {
            policies.SaveDraft(Review(originalTarget, deny), Platform.Windows);
            throw new InvalidOperationException("A review for an earlier policy revision was accepted.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("draft target changed")) { }

        var changedTarget = policies.Targets(Platform.Windows).First();
        Require(policies.SaveDraft(Review(changedTarget, deny), Platform.Windows),
            "Reviewing the revised policy was treated as a duplicate.");
        var project = session.RequireProject();
        session.Update(project with { DenyDrafts = project.DenyDrafts.Add(project.DenyDrafts[0] with { Provenance = null }) });

        var otherTarget = policies.Targets(Platform.Windows)[1];
        var raw = JsonNode.Parse(deny.Raw.GetRawText())!;
        raw["reportId"] = 42;
        var otherEvent = deny with { Raw = System.Text.Json.JsonSerializer.SerializeToElement(raw) };
        var query = deny.Source.Query with { Query = deny.Source.Query.Query + "\n// fixture-private-query" };
        var otherQuery = deny with { Source = deny.Source with { Query = query } };
        Require(policies.SaveDraft(Review(otherTarget, otherEvent), Platform.Windows) &&
            policies.SaveDraft(Review(otherTarget, otherQuery), Platform.Windows),
            "A distinct event or query at the same row was lost.");
        session.Save();
        var savedText = File.ReadAllText(path);
        Require(!savedText.Contains("fixture-private-query") && !savedText.Contains("synthetic-endpoint-1"),
            "The saved draft included raw query or event data.");
        var reopened = new MainWindow(pickOpenPath: () => Task.FromResult<string?>(path));
        reopened.Show(owner);
        try
        {
            Click(reopened, "_Open project");
            await WaitFor(() => Status(reopened, "Opened deny-drafts.dcproject"));
            reopened.SelectPlatform(Platform.Windows);
            reopened.SelectView(1);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Click(reopened, "View reviewed drafts");
            Window? dialog = null;
            await WaitFor(() => (dialog = desktop.Windows.SingleOrDefault(candidate =>
                candidate.Owner == reopened && candidate.Title == "Local reviewed drafts"))?.FocusManager?.GetFocusedElement()
                is Button { Content: "Close" });
            var draftsDialog = dialog ?? throw new InvalidOperationException("The reviewed drafts dialog did not open.");
            var list = draftsDialog.GetVisualDescendants().OfType<ListBox>()
                .Single(control => AutomationProperties.GetName(control) == "Reviewed local drafts");
            Require(Status(draftsDialog, $"Policy ID · {session.RequireProject().DenyDrafts[0].PolicyId}") &&
                Status(draftsDialog, "open Hunting") && Status(draftsDialog, "Review draft") &&
                list.ItemCount == 3 &&
                list.Items[0]?.ToString()?.Contains("Stale review") == true &&
                list.Items[1]?.ToString()?.Contains("Reviewed against current policy") == true &&
                list.Items[2]?.ToString()?.Contains("Policy revision unavailable") == true &&
                list.ItemTemplate?.Build(list.Items[0]) is SelectableTextBlock { TextWrapping: Avalonia.Media.TextWrapping.Wrap } text &&
                text.Text?.Contains("rows without comparable identifiers") == true,
                "The reopened policy draft did not expose its full wrapped details.");
            Click(draftsDialog, "Close");
            await WaitFor(() => !draftsDialog.IsVisible);
        }
        finally { reopened.Close(); }
        var mixedRules = new XElement("PolicyRules",
            Rule(1, "First eligible", " Deny "), Rule(2, "Allow only", "Allow"),
            Rule(3, " ", "Deny"), Rule(4, "Second eligible", "Allow", "Deny"));
        var mixed = policies.Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair, "Mixed rules", WindowsGroups, mixedRules.ToString());
        var invalid = policies.Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair, "Invalid rules", WindowsGroups,
            new XElement("PolicyRules", Rule(5, "Eligible looking", "Deny"), Rule(6, "Invalid sibling", "Unknown")).ToString());
        var allowOnly = policies.Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair, "Allow only", WindowsGroups,
            new XElement("PolicyRules", Rule(7, "Allow only", "Allow")).ToString());
        var targets = policies.Targets(Platform.Windows);
        Require(targets.Select(target => target.Target.PolicyId).SequenceEqual(session.RequireProject().Policies
            .Where(policy => policy != invalid && policy != allowOnly).Select(policy => policy.Id.ToString())),
            "Draft target enumeration changed project policy order or included an invalid or allow-only policy.");
        Require(targets.Single(target => target.Target.PolicyId == mixed.Id.ToString()).Rules.SequenceEqual(
            new[] { new AffectedDenyRule(RuleId(1), "First eligible"), new AffectedDenyRule(RuleId(4), "Second eligible") }),
            "Draft target enumeration changed rule order, IDs, names, or eligibility.");
        Require(policies.Targets(Platform.MacOS).Count == 0 && policies.Targets(null).Count == 0,
            "Windows draft targets leaked into another platform.");
        Console.WriteLine("UI_FIXTURE_OK OfflineDenyDrafts");

        static string RuleId(int id) => $"{{{id:x8}-3333-4333-8333-333333333333}}";

        static XElement Rule(int id, string name, params string[] entryTypes) => new("PolicyRule",
            new XAttribute("Id", RuleId(id)), new XElement("Name", name),
            entryTypes.Select((type, index) => new XElement("Entry",
                new XAttribute("Id", $"{{{id * 10 + index:x8}-4444-4444-8444-444444444444}}"),
                new XElement("Type", type), new XElement("Options", 0), new XElement("AccessMask", 18))));
    }

    private static string CreateFixtureDirectory(string prefix)
    {
        var directory = Directory.CreateTempSubdirectory(prefix).FullName;
        // The publisher reports resolved paths. The system temp directory may be an alias on macOS.
        return Path.GetDirectoryName(ExportDestinationPath.Resolve(Path.Combine(directory, "fixture")))!;
    }

    private static void ExercisePolicyHandoff()
    {
        var root = CreateFixtureDirectory("device-control-policy-handoff-");
        try
        {
            var baseline = new ProjectPolicy(Guid.NewGuid(), "Local tenant label should not be exported", Platform.Windows,
                PolicyFileFormat.WindowsXmlPair.ToString(), WindowsGroups, WindowsRules);
            var policy = baseline with
            {
                Primary = WindowsGroups.Replace("<Groups>", "<Groups extension='fixture-private-attribute'>"),
                Secondary = WindowsRules.Replace(FirstWindowsId, SecondWindowsId).Replace("</PolicyRules>",
                    "<Extra xmlns='urn:fixture'>fixture-private-element</Extra></PolicyRules>")
            };
            var editor = OfflinePolicies.Read(policy);
            var comparison = PolicyComparison.Compare(OfflinePolicies.Read(baseline), editor);
            var seen = new List<string>();
            var handoff = new PolicyHandoff(new PolicyExport((source, target) =>
            {
                seen.Add(Path.GetFileName(target));
                ExportFileMove.ToVacantPath(source, target);
            }));
            var folder = handoff.Publish(root, policy, editor, comparison, OfflinePolicies.PolicyDigest(baseline));
            Require(seen.SequenceEqual(new[] { "Groups.xml", "PolicyRules.xml", PolicyHandoff.ReportName, PolicyHandoff.ManifestName }),
                "The handoff published its manifest before the verified payloads.");
            var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, PolicyHandoff.ManifestName)))!;
            Require((string?)manifest["policyRevision"] == OfflinePolicies.PolicyDigest(policy) &&
                (string?)manifest["baselineRevision"] == OfflinePolicies.PolicyDigest(baseline) &&
                (string?)manifest["platform"] == "Windows" && !string.IsNullOrWhiteSpace((string?)manifest["appVersion"]),
                "The handoff omitted the platform, version or review revisions.");
            foreach (var file in manifest["files"]!.AsArray())
            {
                var bytes = File.ReadAllBytes(Path.Combine(folder, (string)file!["name"]!));
                Require(string.Equals((string?)file["sha256"], Convert.ToHexString(SHA256.HashData(bytes)),
                    StringComparison.OrdinalIgnoreCase), "A manifest checksum did not match the final file bytes.");
            }
            var report = File.ReadAllText(Path.Combine(folder, PolicyHandoff.ReportName));
            Require(report.Contains($"Baseline revision: `{OfflinePolicies.PolicyDigest(baseline)}`.", StringComparison.Ordinal) &&
                report.Contains("Included group references changed (1 added, 1 removed).", StringComparison.Ordinal) &&
                !report.Contains("Excluded group references changed", StringComparison.Ordinal) &&
                report.Contains("MpCmdRun.exe", StringComparison.Ordinal) &&
                report.Contains("Groups.xml uses the legacy Groups root", StringComparison.Ordinal) &&
                !report.Contains(baseline.Name, StringComparison.Ordinal) &&
                !report.Contains("Synthetic Windows rule", StringComparison.Ordinal) &&
                !report.Contains(FirstWindowsId, StringComparison.Ordinal) &&
                !report.Contains(SecondWindowsId, StringComparison.Ordinal),
                "The report lost useful review guidance or included a project label.");

            Require(report.Contains("Review the full XML in Groups.xml and PolicyRules.xml", StringComparison.Ordinal) &&
                !report.Contains("fixture-private-", StringComparison.Ordinal) &&
                File.ReadAllText(Path.Combine(folder, "Groups.xml")).Contains("fixture-private-attribute", StringComparison.Ordinal) &&
                File.ReadAllText(Path.Combine(folder, "PolicyRules.xml")).Contains("fixture-private-element", StringComparison.Ordinal),
                "The handoff did not flag XML outside the inspector while retaining it in the policy files.");

            var corrupted = new PolicyHandoff(new PolicyExport((source, target) =>
            {
                if (Path.GetFileName(target) == "PolicyRules.xml")
                    File.AppendAllText(source, "tampered");
                ExportFileMove.ToVacantPath(source, target);
            }));
            var error = ExpectExportFailure(() => corrupted.Publish(root, policy, editor));
            var incomplete = Directory.GetDirectories(root).Single(path => path != folder);
            Require(error.Message.Contains("Checksum verification failed", StringComparison.Ordinal) &&
                !File.Exists(Path.Combine(incomplete, PolicyHandoff.ManifestName)),
                "A handoff with corrupted output received a completion manifest.");

            var mac = new ProjectPolicy(Guid.NewGuid(), "Mac fixture", Platform.MacOS, PolicyFileFormat.MacJson.ToString(),
                MacJson, null);
            var macFolder = new PolicyHandoff(new PolicyExport()).Publish(root, mac, OfflinePolicies.Read(mac));
            Require(File.Exists(Path.Combine(macFolder, "DeviceControl.json")) &&
                File.ReadAllText(Path.Combine(macFolder, PolicyHandoff.ReportName)).Contains("mdatp device-control policy validate",
                    StringComparison.Ordinal), "The macOS handoff did not contain its JSON and native validation instructions.");

            foreach (var format in new[] { PolicyFileFormat.MacJson, PolicyFileFormat.MacMobileConfig })
            {
                var macBaseline = MacWithJson(MacJson);
                var denied = MacWithJson(MacJson.Replace("\"allow\"", "\"deny\"", StringComparison.Ordinal));
                var unspecified = MacWithJson(MacJson.Replace("\"global\": { \"defaultEnforcement\": \"allow\" }", "", StringComparison.Ordinal));
                var macEditor = OfflinePolicies.Read(denied);
                var defaultChange = PolicyComparison.Compare(OfflinePolicies.Read(macBaseline), macEditor);
                Require(defaultChange.Changes.Count == 0 &&
                    PolicyComparisonWindow.Format(defaultChange).Contains("Default enforcement: Allow → Deny", StringComparison.Ordinal),
                    "A settings-only macOS comparison did not explain the default enforcement change.");
                var unspecifiedEditor = OfflinePolicies.Read(unspecified);
                var omittedDefault = PolicyComparison.Compare(unspecifiedEditor, macEditor);
                Require(PolicyComparisonWindow.Format(omittedDefault).Contains("Default enforcement: Unspecified → Deny", StringComparison.Ordinal),
                    "An omitted macOS default was presented as explicitly configured.");
                var unspecifiedFolder = handoff.Publish(root, unspecified, unspecifiedEditor);
                Require(File.ReadAllText(Path.Combine(unspecifiedFolder, PolicyHandoff.ReportName))
                    .Contains("macOS default enforcement: Unspecified.", StringComparison.Ordinal),
                    "The handoff did not distinguish an omitted macOS default from Allow or Deny.");
                var comparedFolder = handoff.Publish(root, denied, macEditor, defaultChange, OfflinePolicies.PolicyDigest(macBaseline));
                var comparedReport = File.ReadAllText(Path.Combine(comparedFolder, PolicyHandoff.ReportName));
                Require(comparedReport.Contains("macOS default enforcement: Deny.", StringComparison.Ordinal) &&
                    comparedReport.Contains("Default enforcement: Allow → Deny.", StringComparison.Ordinal),
                    "The macOS handoff did not report configured and compared default enforcement.");

                var auditJson = JsonNode.Parse(MacJson)!;
                var entries = auditJson["rules"]![0]!["entries"]!.AsArray();
                entries.Add(JsonNode.Parse("""
                    { "$type": "removableMedia", "access": ["read"],
                      "enforcement": { "$type": "auditAllow", "options": ["send_event"] } }
                    """));
                entries.Add(JsonNode.Parse("""
                    { "$type": "removableMedia", "access": ["write"],
                      "enforcement": { "$type": "auditDeny", "options": ["send_event", "show_notification"] } }
                    """));
                var auditBaseline = MacWithJson(auditJson.ToJsonString());
                var auditEditor = OfflinePolicies.Read(auditBaseline);
                var auditRule = auditEditor.Search(null).Single(item => item.Kind == PolicyItemKind.Rule);
                var auditFields = auditEditor.Read(auditRule).Inspection;
                Require(auditFields.Any(field => field.Label == "Audit allowed access" &&
                        field.Value.Contains("Removable media", StringComparison.Ordinal) &&
                        field.Value.Contains("Send event", StringComparison.Ordinal)) &&
                    auditFields.Any(field => field.Label == "Audit denied access" &&
                        field.Value.Contains("Send event, Show notification", StringComparison.Ordinal)),
                    "The macOS policy inspector did not explain the audit entries and their configured options.");
                entries[2]!["enforcement"]!["options"] = JsonNode.Parse("""["send_event"]""");
                var auditCandidate = MacWithJson(auditJson.ToJsonString());
                var auditComparison = PolicyComparison.Compare(auditEditor, OfflinePolicies.Read(auditCandidate));
                var auditReport = PolicyComparisonWindow.Format(auditComparison);
                Require(auditComparison.Changes.Count == 1 &&
                    auditReport.Contains("Options: Send event, Show notification →", StringComparison.Ordinal) &&
                    auditReport.Contains("Options: Send event", StringComparison.Ordinal),
                    "Compare did not explain an options-only macOS audit change.");

                var scopedJson = JsonNode.Parse(MacJson)!;
                var secondGroup = scopedJson["groups"]![1]!;
                secondGroup["query"] = JsonNode.Parse($$"""
                    { "$type": "and", "clauses": [
                        { "$type": "groupId", "value": "{{FirstId}}" },
                        { "$type": "not", "query": { "$type": "or", "clauses": [
                            { "$type": "vendorId", "value": "1234" },
                            { "$type": "encryption", "value": "apfs" }
                        ] } }
                    ] }
                    """);
                var groupEditor = OfflinePolicies.Read(MacWithJson(scopedJson.ToJsonString()));
                var groupItem = groupEditor.Search(null).Single(item => item.Id == SecondId);
                var matching = groupEditor.Read(groupItem).Inspection.Single(field => field.Label == "Matching");
                var expectedQuery = string.Join(Environment.NewLine, [
                    "All conditions (", $"  Policy group: First · {FirstId}", "  Negate (", "    Any condition (",
                    "      Vendor ID: 1234", "      Encryption: apfs", "    )", "  )", ")"
                ]);
                Require(groupEditor.Report.CanExport && matching.Value == expectedQuery && !matching.IsWarning,
                    "The macOS group inspector lost the nested scope or the named group reference.");
                secondGroup["query"]!["clauses"]![1]!["query"]!["clauses"]![0]!["value"] = "4321";
                var groupCompare = PolicyComparison.Compare(groupEditor, OfflinePolicies.Read(MacWithJson(scopedJson.ToJsonString())));
                var comparedScope = PolicyComparisonWindow.Format(groupCompare);
                Require(groupCompare.Changes.Count == 1 && comparedScope.Contains("Matching: All conditions (", StringComparison.Ordinal) &&
                    comparedScope.Contains("Vendor ID: 1234", StringComparison.Ordinal) &&
                    comparedScope.Contains("Vendor ID: 4321", StringComparison.Ordinal),
                    "Compare did not show a change within a nested macOS query.");

                var featureBaselineJson = JsonNode.Parse(MacJson)!;
                featureBaselineJson["settings"]!["features"] = JsonNode.Parse("""
                    { "appleDevice": { "disable": true }, "bluetoothDevice": { "disable": true },
                      "portableDevice": {}, "genericDevice": { "disable": false } }
                    """);
                var featureBaseline = MacWithJson(featureBaselineJson.ToJsonString());
                var featureCandidateJson = featureBaselineJson.DeepClone();
                var featureSwitches = featureCandidateJson["settings"]!["features"]!.AsObject();
                featureSwitches["appleDevice"]!["disable"] = false;
                featureSwitches.Remove("bluetoothDevice");
                featureSwitches["removableMedia"] = JsonNode.Parse("""{ "disable": true }""");
                var featureCandidate = MacWithJson(featureCandidateJson.ToJsonString());
                var featureCandidateEditor = OfflinePolicies.Read(featureCandidate);
                var featureCompare = PolicyComparison.Compare(OfflinePolicies.Read(featureBaseline), featureCandidateEditor);
                var comparedFeatures = PolicyComparisonWindow.Format(featureCompare);
                Require(featureCompare.Changes.Count == 0 &&
                    comparedFeatures.Contains("Apple devices: Disabled → Enabled", StringComparison.Ordinal) &&
                    comparedFeatures.Contains("Bluetooth devices: Disabled → Unspecified", StringComparison.Ordinal) &&
                    comparedFeatures.Contains("Removable media: Unspecified → Disabled", StringComparison.Ordinal) &&
                    !comparedFeatures.Contains("Portable devices", StringComparison.Ordinal) &&
                    !comparedFeatures.Contains("Generic devices", StringComparison.Ordinal),
                    "Compare did not distinguish explicit macOS feature settings from omitted or unchanged switches.");
                var featureFolder = handoff.Publish(root, featureCandidate, featureCandidateEditor,
                    featureCompare, OfflinePolicies.PolicyDigest(featureBaseline));
                var featureReport = File.ReadAllText(Path.Combine(featureFolder, PolicyHandoff.ReportName));
                Require(featureReport.Contains("Configured macOS features: Apple devices: Enabled, Removable media: Disabled, Generic devices: Enabled.", StringComparison.Ordinal) &&
                    featureReport.Contains("Bluetooth devices: Disabled → Unspecified.", StringComparison.Ordinal) &&
                    !featureReport.Contains("Portable devices", StringComparison.Ordinal),
                    "The macOS handoff omitted the configured feature switches or inferred a state from an empty setting.");

                ProjectPolicy MacWithJson(string json) => mac with
                {
                    Id = Guid.NewGuid(),
                    Format = format.ToString(),
                    Primary = format == PolicyFileFormat.MacJson ? json :
                        MacMobileConfig.Create(MacPolicy.Import(json), "example.synthetic.defaults", "Synthetic default").Export()
                };
            }

            var twoReferences = baseline with
            {
                Secondary = WindowsRules.Replace("</IncludedIdList>", $"<GroupId>{SecondWindowsId}</GroupId></IncludedIdList>")
            };
            var reordering = twoReferences with
            {
                Secondary = twoReferences.Secondary!.Replace($"<GroupId>{FirstWindowsId}</GroupId><GroupId>{SecondWindowsId}</GroupId>",
                    $"<GroupId>{SecondWindowsId}</GroupId><GroupId>{FirstWindowsId}</GroupId>")
            };
            var reorderedFolder = new PolicyHandoff(new PolicyExport()).Publish(root, reordering, OfflinePolicies.Read(reordering),
                PolicyComparison.Compare(OfflinePolicies.Read(twoReferences), OfflinePolicies.Read(reordering)),
                OfflinePolicies.PolicyDigest(twoReferences));
            var reorderedReport = File.ReadAllText(Path.Combine(reorderedFolder, PolicyHandoff.ReportName));
            Require(reorderedReport.Contains("Included group reference order changed.", StringComparison.Ordinal) &&
                !reorderedReport.Contains("group references changed (", StringComparison.Ordinal) &&
                !reorderedReport.Contains(FirstWindowsId, StringComparison.Ordinal) &&
                !reorderedReport.Contains(SecondWindowsId, StringComparison.Ordinal),
                "The report did not distinguish reordering from a changed reference without exposing group IDs.");

            const string originalUser = "S-1-5-21-101-102-103-1001";
            const string changedUser = "S-1-5-21-101-102-103-1002";
            const string computer = "S-1-5-21-201-202-203-1001";
            var scoped = WithEntryScope($"<Sid>{originalUser}</Sid><ComputerSid>{computer}</ComputerSid>");
            scoped = scoped with { Secondary = scoped.Secondary!.Replace("</PolicyRule>", """
                <Entry Id="{55555555-5555-4555-8555-555555555555}">
                  <Type>Allow</Type><Options>0</Options><AccessMask>9</AccessMask>
                </Entry></PolicyRule>
                """) };
            var changedScope = scoped with { Secondary = scoped.Secondary!.Replace(originalUser, changedUser) };
            var scopedEditor = OfflinePolicies.Read(scoped);
            var inspection = scopedEditor.Read(scopedEditor.Search(null).Single(item => item.Kind == PolicyItemKind.Rule)).Inspection;
            Require(inspection.Any(field => field.Label == "Deny" &&
                field.Value.Contains($"User or group ID: {originalUser}", StringComparison.Ordinal) &&
                field.Value.Contains($"Computer or group ID: {computer}", StringComparison.Ordinal)) &&
                inspection.Single(field => field.Label == "Allow").Value == "Device read, File read" &&
                !inspection.Any(field => field.IsWarning),
                "The inspector did not show configured Windows entry scope beside its operation.");
            var changedEditor = OfflinePolicies.Read(changedScope);
            var scopeComparison = PolicyComparison.Compare(scopedEditor, changedEditor);
            var scopeDetails = PolicyComparisonWindow.Format(scopeComparison);
            Require(scopeDetails.Contains(originalUser, StringComparison.Ordinal) && scopeDetails.Contains(changedUser, StringComparison.Ordinal),
                "The comparison hid the change to a Windows user or group ID.");
            var scopeFolder = handoff.Publish(root, changedScope, changedEditor, scopeComparison, OfflinePolicies.PolicyDigest(scoped));
            var scopeReport = File.ReadAllText(Path.Combine(scopeFolder, PolicyHandoff.ReportName));
            Require(scopeReport.Contains("Configured details changed.", StringComparison.Ordinal) &&
                !new[] { originalUser, changedUser, computer }.Any(id => scopeReport.Contains(id, StringComparison.Ordinal)),
                "The recipient report omitted the scope change or exposed the configured principal values.");

            foreach (var markup in new[]
            {
                "<Sid><Value>fixture-private</Value></Sid>",
                "<Sid xmlns='urn:fixture'>fixture-private</Sid>",
                "<Sid flag='fixture'>fixture-private</Sid>",
                "<Sid>fixture-private</Sid><Sid>fixture-private</Sid>",
                "<Sid> </Sid>",
                "<ComputerSid><![CDATA[fixture-private]]></ComputerSid>",
                "<Parameters><VendorExtension>fixture-private</VendorExtension></Parameters>"
            })
            {
                var uninterpreted = OfflinePolicies.Read(WithEntryScope(markup));
                var fields = uninterpreted.Read(uninterpreted.Search(null).Single(item => item.Kind == PolicyItemKind.Rule)).Inspection;
                Require(fields.Any(field => field.IsWarning) && !fields.Any(field => field.Value.Contains("fixture-private", StringComparison.Ordinal)),
                    "Unsupported entry scope was presented as an interpreted condition.");
            }

            ProjectPolicy WithEntryScope(string markup) => baseline with { Secondary = WindowsRules.Replace("</Entry>", markup + "</Entry>") };
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("UI_FIXTURE_OK PolicyHandoff");
    }

    private static string FindStage(string root, string prefix) =>
        OperatingSystem.IsWindows()
            ? Directory.EnumerateFiles(root, prefix + "*.tmp").Single()
            : Path.Combine(Directory.EnumerateDirectories(root, prefix + "*").Single(), "stage.tmp");

    private static IOException ExpectExportFailure(Action action)
    {
        try { action(); }
        catch (IOException error) { return error; }
        throw new InvalidOperationException("Expected publication to fail.");
    }

    private static void ExerciseExportMoveRaces(string mode, string exportText,
        Func<string, Action<string, string>?, Func<string, string, ExportFilePin>?,
            Action<string, string>?, string?> export)
    {
        var root = CreateFixtureDirectory("device-control-export-races-");
        byte[] unexpected = [0xFF, 0x00, 0x49];
        byte[] original = [0x01, 0xFE, 0x02];
        var expected = new UTF8Encoding(false).GetBytes(exportText);
        try
        {
            string NewDestination(string name, bool exists = true)
            {
                var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
                var file = Path.Combine(directory, "export");
                if (exists)
                    File.WriteAllBytes(file, original);
                return file;
            }

            var path = NewDestination("vacant", exists: false);
            Require(export(path, null, null, null) is null && File.ReadAllBytes(path).SequenceEqual(expected),
                "Vacant export changed UTF-8 encoding or reported a backup.");
            path = NewDestination("overwrite");
            var retained = export(path, null, null, null);
            Require(retained is not null && File.ReadAllBytes(retained).SequenceEqual(original) &&
                File.ReadAllBytes(path).SequenceEqual(expected), "Replacement changed UTF-8 encoding or lost the original.");

            path = NewDestination("stage-swap");
            var stagedCopy = path + ".staged-copy";
            string? stagePath = null;
            var error = ExpectExportFailure(() => export(path, (source, target) =>
            {
                stagePath = source;
                if (!OperatingSystem.IsWindows())
                    Require(File.GetUnixFileMode(Path.GetDirectoryName(source)!) ==
                        (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
                        "Staging directory permissions were not owner-only.");
                File.Move(source, stagedCopy);
                File.WriteAllBytes(source, unexpected);
                ExportFileMove.ToVacantPath(source, target);
            }, null, null));
            Require(error.Message.Contains("Could not verify the file moved") && error.Message.Contains(stagePath!) &&
                error.Message.Contains(path) && error.Message.Contains("Original retained at") &&
                File.ReadAllBytes(path).SequenceEqual(unexpected) && File.ReadAllBytes(stagedCopy).SequenceEqual(expected),
                "A late stage swap was accepted, lost bytes, or gave inaccurate recovery information.");

            path = NewDestination("backup-arrival-swap");
            string? backupPath = null;
            error = ExpectExportFailure(() => export(path, (_, _) =>
                throw new InvalidOperationException("Publication ran after an unverified backup move."),
                (source, backup) =>
                {
                    backupPath = backup;
                    var moved = ExportFileMove.ToBackup(source, backup);
                    File.Move(backup, path + ".original");
                    File.WriteAllBytes(backup, unexpected);
                    return moved;
                }, null));
            Require(!File.Exists(path) && error.Message.Contains(backupPath!) &&
                !error.Message.Contains("Original retained at") &&
                File.ReadAllBytes(backupPath!).SequenceEqual(unexpected) &&
                File.ReadAllBytes(path + ".original").SequenceEqual(original),
                "An unverified backup arrival was restored or misreported.");

            foreach (var scenario in new[] { "pre-restore", "during-restore", "after-restore", "blocked" })
            {
                path = NewDestination(scenario);
                backupPath = null;
                var saved = path + ".original";
                var restoreAttempted = false;
                error = ExpectExportFailure(() => export(path, (_, _) =>
                {
                    if (scenario == "pre-restore")
                    {
                        File.Move(backupPath!, saved);
                        File.WriteAllBytes(backupPath!, unexpected);
                    }
                    if (scenario == "blocked")
                        File.WriteAllBytes(path, unexpected);
                    throw new IOException("Injected publication failure.");
                }, (source, backup) =>
                {
                    backupPath = backup;
                    return ExportFileMove.ToBackup(source, backup);
                }, (backup, target) =>
                {
                    restoreAttempted = true;
                    if (scenario == "during-restore")
                    {
                        File.Move(backup, saved);
                        File.WriteAllBytes(backup, unexpected);
                    }
                    ExportFileMove.ToVacantPath(backup, target);
                    if (scenario == "after-restore")
                    {
                        File.Move(target, saved);
                        File.WriteAllBytes(target, unexpected);
                    }
                }));
                Require(error.Message.Contains("Injected publication failure") && error.Message.Contains(path) &&
                    error.Message.Contains(backupPath!), "Recovery omitted the failure or inspection paths.");
                if (scenario == "pre-restore")
                {
                    Require(!restoreAttempted && !File.Exists(path) &&
                        error.Message.Contains("Backup ownership could not be verified") &&
                        File.ReadAllBytes(backupPath!).SequenceEqual(unexpected), "Rollback moved a substituted backup.");
                }
                else
                {
                    Require(restoreAttempted && File.ReadAllBytes(path).SequenceEqual(unexpected),
                        "Rollback lost unexpected destination bytes.");
                }

                if (scenario == "blocked")
                    Require(error.Message.Contains("Original retained at") && File.ReadAllBytes(backupPath!).SequenceEqual(original),
                        "Blocked restoration failed to report the observed original backup.");
                else
                    Require(!error.Message.Contains("Original retained at") && File.ReadAllBytes(saved).SequenceEqual(original),
                        "Rollback lost or misreported the displaced original.");

                if (scenario is "during-restore" or "after-restore")
                    Require(error.Message.Contains("Could not verify the file moved") && !File.Exists(backupPath),
                        "Rollback accepted a substituted arrival or reported the old backup location.");
            }

            if (OperatingSystem.IsLinux() && Directory.Exists("/proc/self/fd"))
                ExerciseExportPins(mode, NewDestination("pins"), export);

            Console.WriteLine($"UI_FIXTURE_OK {mode}MoveRacesAndUtf8");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void ExerciseExportPins(string mode, string path,
        Func<string, Action<string, string>?, Func<string, string, ExportFilePin>?,
            Action<string, string>?, string?> export)
    {
        // Observe the kernel's open descriptors, including unlinked files. This
        // catches premature close without relying on the filesystem to reuse IDs.
        static int OpenCount(string file) => Directory.EnumerateFiles("/proc/self/fd")
            .Count(fd => new FileInfo(fd).LinkTarget == file);

        var original = Path.Combine(Path.GetDirectoryName(path)!, "selected-original");
        var displaced = Path.Combine(Path.GetDirectoryName(path)!, "displaced-file");
        string? staged = null;
        string? backup = null;
        var error = ExpectExportFailure(() => export(path, (source, _) =>
        {
            throw new InvalidOperationException($"Publication ran after backing up a changed original: '{source}'.");
        }, (source, target) =>
        {
            backup = target;
            Require(OpenCount(source) == 1, "The selected original was not pinned before backup.");
            staged = FindStage(Path.GetDirectoryName(path)!,
                mode == "PolicyExport" ? ".device-control-export-" : ".device-control-csv-");
            Require(OpenCount(staged) == 1, "The staged file was not pinned after its writer closed.");
            File.Move(source, original);
            File.Delete(original);
            File.WriteAllText(source, "displaced bytes");
            var pin = ExportFileMove.ToBackup(source, target);
            Require(OpenCount(original + " (deleted)") == 1 && OpenCount(target) == 1,
                "Backup lost the original or displaced-file pin.");
            return pin;
        }, (source, target) =>
        {
            Require(OpenCount(source) == 1 && OpenCount(original + " (deleted)") == 1,
                "A pin closed before rollback.");
            ExportFileMove.ToVacantPath(source, target);
            Require(OpenCount(target) == 1, "The displaced file was not pinned after restoration.");
            File.Move(target, displaced);
            File.Delete(displaced);
            File.WriteAllText(target, "restore replacement");
            Require(OpenCount(displaced + " (deleted)") == 1, "The displaced file was not pinned after unlink.");
        }));
        Require(error.Message.Contains("Could not verify the file moved") &&
            error.Message.Contains(backup!) && File.ReadAllText(path) == "restore replacement",
            "Restoration accepted or removed the replacement.");
        Require(staged is not null && OpenCount(staged) == 0 && OpenCount(original + " (deleted)") == 0 &&
            OpenCount(displaced + " (deleted)") == 0, "Export leaked a pin after failed restoration.");

        var published = path + ".published";
        error = ExpectExportFailure(() => export(published, (source, target) =>
        {
            staged = source;
            Require(OpenCount(source) == 1, "The staged file was not pinned before publication.");
            ExportFileMove.ToVacantPath(source, target);
            Require(OpenCount(target) == 1, "The staged file was not pinned after publication.");
            File.Delete(target);
            File.WriteAllText(target, "publication replacement");
            Require(OpenCount(target + " (deleted)") == 1, "The staged file was not pinned after unlink.");
        }, null, null));
        Require(error.Message.Contains("Could not verify the file moved") &&
            File.ReadAllText(published) == "publication replacement" && OpenCount(published + " (deleted)") == 0,
            "Publication accepted or removed the replacement, or leaked its staging pin.");
        Console.WriteLine($"UI_FIXTURE_OK {mode}PinnedMoveIdentity");
    }

    private static void ExercisePolicyExportArtifactRetention()
    {
        const string exportText = "<Policy>café 雪</Policy>";
        ExerciseExportMoveRaces("PolicyExport", exportText, (path, publish, backup, restore) =>
        {
            using var destination = PolicyExport.Destination.Capture(path, exportText);
            return new PolicyExport(publish, backup, restore).Publish([destination]).SingleOrDefault();
        });
        var root = CreateFixtureDirectory("device-control-policy-export-");
        try
        {
            var destination = Path.Combine(root, "Policy.xml");
            var preserved = Path.Combine(root, "PreservedOriginal.xml");
            var replacement = new byte[] { 0xFF, 0x00, 0x49 };
            File.WriteAllText(destination, "original");
            var export = new PolicyExport(publish: (stage, path) =>
            {
                var backup = Directory.EnumerateFiles(root, ".device-control-export-*.bak").Single();
                File.Move(backup, preserved);
                File.WriteAllBytes(backup, replacement);
                ExportFileMove.ToVacantPath(stage, path);
            });
            using var selected = PolicyExport.Destination.Capture(destination, "exported");
            var backupError = ExpectExportFailure(() => export.Publish([selected]));
            var retained = Directory.EnumerateFiles(root, ".device-control-export-*.bak").Single();
            Require(File.ReadAllText(destination) == "exported" && File.ReadAllText(preserved) == "original" &&
                File.ReadAllBytes(retained).SequenceEqual(replacement) &&
                backupError.Message.Contains(retained) && !backupError.Message.Contains("Original retained at"),
                "A replaced backup was removed or reported as the original.");

            var vacant = Path.Combine(root, "Vacant.xml");
            var movedStage = Path.Combine(root, "MovedStage.xml");
            export = new PolicyExport(publish: (stage, _) =>
            {
                File.Move(stage, movedStage);
                File.WriteAllBytes(stage, replacement);
                throw new IOException("Injected publication failure after staging path replacement.");
            });
            try
            {
                using var vacantDestination = PolicyExport.Destination.Capture(vacant, "staged");
                export.Publish([vacantDestination]);
                throw new InvalidOperationException("Expected the injected publication failure.");
            }
            catch (IOException error)
            {
                var stage = FindStage(root, ".device-control-export-");
                Require(error.Message.Contains("Injected publication failure") &&
                    error.Message.Contains($"Staging path left untouched: '{stage}'.") &&
                    File.ReadAllBytes(stage).SequenceEqual(replacement) &&
                    File.ReadAllText(movedStage) == "staged" && !File.Exists(vacant),
                    "Failed export changed a replacement at the staging path or failed to report it.");
            }
            Console.WriteLine("UI_FIXTURE_OK PolicyExportArtifactRetention");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task Exercise(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window, ScriptedPicker pickers, string root)
    {
        string At(string name) => Path.Combine(root, name);
        var projectPath = At("legacy.dcproject");
        new ProjectStore(projectPath).Create(Project.Create("Legacy fixture"));
        var legacy = JsonNode.Parse(File.ReadAllText(projectPath))!;
        legacy["version"] = 1;
        legacy["project"]!.AsObject().Remove("policies");
        legacy["project"]!.AsObject().Remove("denyDrafts");
        File.WriteAllText(projectPath, legacy.ToJsonString());
        var initialBytes = File.ReadAllBytes(projectPath);

        pickers.OpenPath = projectPath;
        Click(window, "_Open project");
        await WaitFor(() => Status(window, "Project format 1 · Upgrades on next save"));
        Require(initialBytes.SequenceEqual(File.ReadAllBytes(projectPath)), "Opening legacy project wrote it.");
        Console.WriteLine("UI_FIXTURE_OK LegacyOpen");

        window.SelectPlatform(Platform.Windows);
        window.SelectView(1);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var importFormat = window.ActiveView!.GetVisualDescendants().OfType<ComboBox>()
            .Single(control => AutomationProperties.GetName(control) == "Policy import format");
        Require(importFormat.ItemTemplate?.Build(PolicyFileFormat.WindowsXmlPair) is
            TextBlock { Text: "Windows XML (Groups and PolicyRules)" } &&
            Status(window, "Import a policy or create a Windows starter for removable media."),
            "The empty policy view did not explain the Windows authoring options.");
        var workflows = new OfflinePolicies(window.Session);
        const string windowsRuleName = " Synthetic Windows rule ";
        const string macRuleName = " Synthetic macOS rule ";
        workflows.Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair, "Synthetic Windows", WindowsGroups,
            WindowsRules.Replace("Synthetic Windows rule", windowsRuleName, StringComparison.Ordinal));
        var profile = MacMobileConfig.Create(
            MacPolicy.Import(MacJson.Replace("Synthetic macOS rule", macRuleName, StringComparison.Ordinal)),
            "example.synthetic.ui", "Synthetic macOS");
        workflows.Import(Platform.MacOS, PolicyFileFormat.MacMobileConfig, "Synthetic macOS", profile.Export(), null);
        window.RefreshContext();

        var windowsReferences = $"{FirstWindowsId}, {SecondWindowsId}";
        await EditReferences(Platform.Windows, windowsReferences);
        await EditReferences(Platform.MacOS, $"{FirstId}, {SecondId}");
        await EditReferences(Platform.Windows, $"{SecondWindowsId}\n{FirstWindowsId}");
        await EditReferences(Platform.MacOS, $"{SecondId}\n{FirstId}");
        Click(window, "_Save");
        await WaitFor(() => Status(window, "Saved legacy.dcproject"));
        var editedProject = new ProjectStore(projectPath).Load();
        Require(editedProject.FormatVersion == 2, "Saving did not upgrade the project.");
        foreach (var policy in editedProject.Project.Policies)
        {
            var rule = OfflinePolicies.Read(policy).Search(null).Single(item => item.Kind == PolicyItemKind.Rule);
            Require(rule.Name == (policy.Platform == Platform.Windows ? windowsRuleName : macRuleName),
                "Editing group references changed the untouched rule name.");
        }
        Click(window, "_Close project");
        await WaitFor(() => Status(window, "Project closed."));
        Click(window, "_Open project");
        await WaitFor(() => Status(window, "Project format 2"));

        window.SelectView(1);
        window.SelectPlatform(Platform.Windows);
        var groups = At("Groups.xml");
        var rules = At("Rules.xml");
        File.WriteAllText(groups, "original groups");
        File.WriteAllText(rules, "original rules");

        pickers.ExportPickerTitles.Clear();
        await Export("Policy export canceled. No files were written.", groups, null);
        Require(pickers.ExportPickerTitles.SequenceEqual(
            ["Export Groups.xml (1 of 2) — Windows · Synthetic Windows",
             "Export PolicyRules.xml (2 of 2) — Windows · Synthetic Windows"]),
            "The policy pickers did not identify both steps of a paired export.");
        Originals();
        pickers.Destinations = new([groups, rules]);
        Click(window, "Export files");
        await WaitFor(() => ReplacementConfirmation()?.FocusManager?.GetFocusedElement() is Button { Content: "Cancel" });
        var confirmation = ReplacementConfirmation()!;
        Require(Status(confirmation, "Windows · Synthetic Windows") && Status(confirmation, "Existing files will be moved to backup paths.") &&
            Status(confirmation, groups) && Status(confirmation, rules),
            "Policy replacement did not explain the affected paths and focus Cancel.");
        Click(confirmation, "Cancel");
        await WaitFor(() => Status(window, "Policy export canceled. No files were written."));
        Originals();
        Require(!Backups().Any(), "Declining consent created policy export backups.");
        Console.WriteLine("UI_FIXTURE_OK PolicyExportReplacementConsent");
        await Export("Choose distinct destinations", groups, groups);
        Originals();
        await Export("Choose distinct destinations", groups, At("GROUPS.XML"));
        Originals();
        if (!OperatingSystem.IsWindows())
        {
            var alias = At("alias");
            Directory.CreateSymbolicLink(alias, root);
            await Export("Choose distinct destinations", groups, Path.Combine(alias, "Groups.xml"));
            Originals();
            var leafAlias = At("alias.xml");
            File.CreateSymbolicLink(leafAlias, groups);
            await Export("Choose a regular file destination", groups, leafAlias);
            Originals();
        }
        Console.WriteLine("UI_FIXTURE_OK CancellationAndAliases");

        var hardLink = At("hardlink.xml");
        Require(CreateFileAlias(groups, hardLink),
            "Could not create a hard link for the identity fixture.");
        await Export("Choose distinct destinations", groups, hardLink);
        Originals();
        Require(File.ReadAllText(hardLink) == "original groups", "Hard-link collision changed the alias.");
        if (OperatingSystem.IsWindows())
        {
            var occupied = DriveInfo.GetDrives().Select(drive => char.ToUpperInvariant(drive.Name[0])).ToHashSet();
            var freeLetter = "ZYXWVUTSRQPONMLKJIHGFED".First(letter => !occupied.Contains(letter));
            var mappedDrive = $"{freeLetter}:";
            RunSubst(mappedDrive, root);
            try
            {
                await Export("Choose distinct destinations", groups, Path.Combine(mappedDrive + "\\", "Groups.xml"));
                await Export("Choose distinct destinations", At("New.xml"), Path.Combine(mappedDrive + "\\", "New.xml"));
                Originals();
                Require(!File.Exists(At("New.xml")), "Duplicate new paths created an output.");
            }
            finally { RunSubst(mappedDrive, "/D"); }
        }
        Console.WriteLine("UI_FIXTURE_OK FilesystemIdentity");

        var vacantGroups = At("VacantGroups.xml");
        var vacantRules = At("VacantRules.xml");
        var pendingRulesExport = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pickers.Destinations = new([vacantGroups]);
        pickers.PendingSave = pendingRulesExport.Task;
        Click(window, "Export files");
        await WaitFor(() => pickers.PendingSave is null);
        File.WriteAllBytes(vacantGroups, ScriptedPicker.ThirdPartyBytes);
        pendingRulesExport.SetResult(vacantRules);
        await WaitFor(() => Status(window, "Export destination changed after selection") ||
            Status(window, "Local policy files exported."));
        Require(Status(window, "Export destination changed after selection") &&
            File.ReadAllBytes(vacantGroups).SequenceEqual(ScriptedPicker.ThirdPartyBytes) &&
            !File.Exists(vacantRules), "An occupant introduced during the rules picker changed the export outcome.");
        Console.WriteLine("UI_FIXTURE_OK OccupantIntroducedDuringRulesPicker");

        // Change the second destination after its final revalidation, during the backup move.
        var displacedRules = At("DisplacedRules.xml");
        byte[] recoveryOccupant = [0xFF, 0x00, 0x49];
        foreach (var blockRestore in new[] { false, true })
        {
            var publicationAttempts = pickers.PublicationAttempts;
            pickers.BackupMove = (source, backup) =>
            {
                if (source == rules)
                {
                    File.Move(rules, displacedRules);
                    File.WriteAllBytes(rules, ScriptedPicker.ThirdPartyBytes);
                }
                var moved = ExportFileMove.ToBackup(source, backup);
                if (source == rules && blockRestore)
                    File.WriteAllBytes(rules, recoveryOccupant);
                return moved;
            };
            await Export(blockRestore ? "Recovery path for the unverified backup" : "The file moved during backup was restored",
                groups, rules);
            Require(Status(window, "Export destination changed during backup") &&
                pickers.PublicationAttempts == publicationAttempts &&
                File.ReadAllText(groups) == "original groups" && File.ReadAllText(displacedRules) == "original rules" &&
                Status(window, "Staging path left untouched"),
                "A changed backup source allowed publication, lost an original, or failed to report staged output.");
            var unexpectedFile = rules;
            if (blockRestore)
            {
                unexpectedFile = Backups().Single();
                Require(Status(window, "Rollback failed") && Status(window, Path.GetFileName(unexpectedFile)) &&
                    !Status(window, "Original retained at") && File.ReadAllBytes(rules).SequenceEqual(recoveryOccupant),
                    "Blocked recovery overwrote its occupant or misreported the unverified backup.");
            }
            else
            {
                Require(!Backups().Any(), "Restoring the unexpected file left a backup.");
            }
            Require(File.ReadAllBytes(unexpectedFile).SequenceEqual(ScriptedPicker.ThirdPartyBytes),
                "Recovery lost bytes from the unexpected file.");
            File.Delete(unexpectedFile);
            File.Move(displacedRules, rules, overwrite: blockRestore);
        }
        pickers.BackupMove = null;
        Console.WriteLine("UI_FIXTURE_OK BackupMoveRaceRecovery");

        pickers.FailName = Path.GetFileName(groups);
        await Export("Injected publication failure", groups, rules);
        Originals();
        Require(!Backups().Any(), "Failure before the first publication left a backup.");
        Console.WriteLine("UI_FIXTURE_OK BeforePublicationRollback");

        pickers.FailName = Path.GetFileName(rules);
        await Export("matched the staged file when inspected", groups, rules);
        Require(pickers.FirstPublicationObserved && File.ReadAllText(rules) == "original rules" &&
            File.ReadAllText(groups).Contains("<Groups>", StringComparison.Ordinal),
            "Partial-publication recovery changed the published output or failed to restore the second original.");
        RecoverGroups(Backups().Single());
        Console.WriteLine("UI_FIXTURE_OK PairPartialPublication");

        var displacedGroups = At($"DisplacedGroups-{Guid.NewGuid():N}.xml");
        pickers.FirstOutputMoveDestination = displacedGroups;
        await Export("Injected second publication failure", groups, rules);
        Originals();
        Require(!Backups().Any(), "Restoring two empty destinations left a backup.");
        Require(pickers.FirstPublicationObserved && pickers.DisplacedFirstOutputBytes is { } publishedBytes &&
            File.ReadAllBytes(displacedGroups).SequenceEqual(publishedBytes),
            "Rollback changed the displaced first publication.");
        pickers.FirstOutputMoveDestination = null;
        Console.WriteLine("UI_FIXTURE_OK VacantDestinationRollback");

        pickers.ReplaceFirstOutput = true;
        await Export("had a different file identity when inspected", groups, rules);
        var firstBackup = Backups().Single();
        Require(pickers.FirstPublicationObserved && File.ReadAllBytes(groups).SequenceEqual(ScriptedPicker.ThirdPartyBytes) &&
            File.ReadAllText(rules) == "original rules", "Rollback modified a third-party replacement or lost the second original.");
        RecoverGroups(firstBackup);
        pickers.ReplaceFirstOutput = false;
        Console.WriteLine("UI_FIXTURE_OK ConcurrentReplacementPreserved");

        pickers.BlockRollback = true;
        await Export("Rollback failed", groups, rules);
        var backups = Backups().ToArray();
        Require(backups.Length == 2, "Blocked rollback did not retain both originals.");
        var groupsBackup = backups.Single(path => File.ReadAllText(path) == "original groups");
        var rulesBackup = backups.Single(path => File.ReadAllText(path) == "original rules");
        Require(Status(window, "Original retained at") && Status(window, Path.GetFileName(rulesBackup)),
            "Rollback failure did not report the second original.");
        Directory.Delete(rules);
        File.Move(rulesBackup, rules);
        RecoverGroups(groupsBackup);
        pickers.FailName = null;
        pickers.BlockRollback = false;
        Console.WriteLine("UI_FIXTURE_OK RollbackFailureReported");

        await Export("Local policy files exported.", groups, rules);
        var successfulBackups = Backups().ToArray();
        Require(successfulBackups.Length == 2 &&
            successfulBackups.All(path => Status(window, $"Previous file moved to backup path '{path}'.")) &&
            successfulBackups.Select(File.ReadAllText).Order().SequenceEqual(new[] { "original groups", "original rules" }),
            "Successful replacement failed to preserve or report both previous files.");
        var windowsIds = XDocument.Load(rules).Descendants("IncludedIdList").Single().Elements("GroupId").Select(id => id.Value);
        Require(windowsIds.SequenceEqual(new[] { SecondWindowsId, FirstWindowsId }) &&
            XDocument.Load(groups).Descendants("Group").Count() == 2, "Windows references did not survive native XML export.");

        window.SelectPlatform(Platform.MacOS);
        var mobileconfig = At("Synthetic.mobileconfig");
        await Export("Local policy files exported.", mobileconfig);
        var mac = MacMobileConfig.Import(File.ReadAllText(mobileconfig));
        var macIds = mac.Policy.Snapshot()["rules"]![0]!["includeGroups"]!.AsArray().Select(id => id!.GetValue<string>());
        Require(macIds.SequenceEqual(new[] { SecondId, FirstId }), "macOS references did not survive native profile export.");
        Console.WriteLine("UI_FIXTURE_OK NativeReferenceExports");

        // Exercise CRLF compatibility using the same editor service with native output.
        foreach (var policy in window.Session.RequireProject().Policies)
        {
            var editor = OfflinePolicies.Read(policy);
            var rule = editor.Search(null).Single(item => item.Kind == PolicyItemKind.Rule);
            var detail = editor.Read(rule);
            var reversed = detail.Include!.Split(", ").Reverse().ToArray();
            editor.Apply(rule, new(rule.Name, string.Join("\r\n", reversed), detail.Exclude));
            var updated = editor.Search(null).Single(item => item.Kind == PolicyItemKind.Rule);
            Require(editor.Read(updated).Include == string.Join(", ", reversed) && editor.Export(editor.Report.Format!.Value).Count > 0,
                "Legacy newline-separated references failed.");
        }
        Console.WriteLine("UI_FIXTURE_OK LegacyReferenceSeparators");
        await ExerciseHuntingSource(window, At("non-executable-pwsh.txt"));
        await ExerciseLiveHuntingClient(window);
        await ExerciseHuntingQueryContext(window);

        window.SelectView(1);
        window.SelectPlatform(Platform.MacOS);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        const string intuneContextChanged = "Project or platform changed. Open the Intune preview again.";
        const string macPath = "/v1.0/deviceManagement/deviceConfigurations/mac-fixture";
        var originalXml = "\uFEFF" +
            profile.Export().Replace("<plist", "<!-- Preserve this fixture comment -->\r\n<plist", StringComparison.Ordinal);
        var utf16Input = At("Utf16Source.mobileconfig");
        File.WriteAllText(utf16Input, originalXml[1..].Replace("utf-8", "utf-16", StringComparison.Ordinal), Encoding.Unicode);
        var formatPicker = window.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => box.Items.Contains(PolicyFileFormat.MacMobileConfig));
        formatPicker.SelectedItem = PolicyFileFormat.MacMobileConfig;
        pickers.PolicySelection = _ => Task.FromResult<string?>(utf16Input);
        Click(window, "Import policy");
        await WaitFor(() => Status(window, "Policy imported into the local project."));
        var utf16Export = At("Utf16Export.mobileconfig");
        await Export("Local policy files exported.", utf16Export);
        var exportedPlist = XDocument.Load(utf16Export);
        Require(exportedPlist.Declaration?.Encoding == "utf-8" && exportedPlist.Root?.Name == "plist" &&
            exportedPlist.Nodes().OfType<XComment>().Single().Value.Contains("Preserve this fixture comment"),
            "UTF-16 policy picker import did not export a valid UTF-8 profile.");
        Console.WriteLine("UI_FIXTURE_OK Utf16PolicyPickerExport");

        var beforePreview = window.Session.RequireProject();
        var originalBytes = Encoding.UTF8.GetBytes(originalXml);
        var macFixture = JsonNode.Parse($$"""
            {
              "version": 1, "tenantId": "{{FirstId}}", "resourceId": "mac-fixture", "kind": "macCustomConfiguration",
              "responses": {
                "{{macPath}}": {
                  "id": "mac-fixture", "@odata.type": "#microsoft.graph.macOSCustomConfiguration",
                  "displayName": "Intune Mac fixture", "payloadName": "Fixture", "payloadFileName": "fixture.mobileconfig",
                  "payload": "{{Convert.ToBase64String(originalBytes)}}"
                },
                "{{macPath}}/assignments": { "value": [
                  { "id": "assignment-1", "target": { "@odata.type": "#microsoft.graph.groupAssignmentTarget", "groupId": "{{SecondId}}" } }
                ] }
              }
            }
            """)!;
        var macPreview = await OpenIntune(macFixture);
        Require(PreviewText(macPreview).Contains(FirstId) && PreviewText(macPreview).Contains(SecondId) &&
            PreviewText(macPreview).Contains("Unknown (not supplied)"), "macOS provenance or target metadata was missing.");
        Click(macPreview, "Close preview");
        await WaitFor(IntunePreviewReady);
        Require(ReferenceEquals(beforePreview, window.Session.Current), "Closing preview modified the project.");
        var pendingFixture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pickers.IntunePickerGate = pendingFixture.Task;
        var opening = OpenIntune(macFixture);
        var savedGroup = window.Session.AddGroup(Platform.MacOS, "Edit during Intune picker");
        window.RefreshContext();
        Click(window, "_Save");
        Require(!window.Session.IsDirty, "The edit during the Intune picker did not save.");
        var savedBeforePreview = File.ReadAllBytes(projectPath);
        pendingFixture.SetResult();
        macPreview = await opening;
        pickers.IntunePickerGate = Task.CompletedTask;
        var unsavedGroup = window.Session.AddGroup(Platform.MacOS, "Edit during Intune confirmation");
        Click(macPreview, "Confirm local macOS import");
        await WaitFor(() => Status(window, "macOS policy imported into the local project.") ||
            Status(window, intuneContextChanged));
        Require(Status(window, "macOS policy imported into the local project."),
            "The Intune confirmation rejected an edit in the same project session.");
        var imported = window.Session.RequireProject().Policies.Single(policy => policy.Name == "Intune Mac fixture");
        Require(window.Session.RequireProject().Groups.Contains(savedGroup) &&
            window.Session.RequireProject().Groups.Contains(unsavedGroup), "Intune import lost a same-session edit.");
        Require(imported.Primary == originalXml && window.Session.IsDirty &&
            savedBeforePreview.SequenceEqual(File.ReadAllBytes(projectPath)), "macOS import changed the source or saved implicitly.");
        Click(window, "_Save");
        await WaitFor(() => !window.Session.IsDirty);
        var savedBytes = File.ReadAllBytes(projectPath);
        Click(window, "_Close project");
        await WaitFor(() => Status(window, "Project closed."));
        Click(window, "_Open project");
        await WaitFor(() => Status(window, "Project format 2"));
        Require(window.Session.RequireProject().Policies.Single(policy => policy.Id == imported.Id).Primary == originalXml &&
            savedBytes.SequenceEqual(File.ReadAllBytes(projectPath)), "Reopening lost the original mobileconfig or wrote the project.");

        window.SelectView(1);
        window.SelectPlatform(Platform.MacOS);
        var sourcePolicy = window.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => box.Items.Any(item => item?.ToString() == imported.Name));
        sourcePolicy.SelectedItem = sourcePolicy.Items.Single(item => item?.ToString() == imported.Name);
        var sourceExport = At("IntuneSource.mobileconfig");
        await Export("Local policy files exported.", sourceExport);
        Require(originalBytes.SequenceEqual(File.ReadAllBytes(sourceExport)), "macOS export changed the source bytes.");

        window.SelectPlatform(Platform.Windows);
        const string profilePath = "/beta/deviceManagement/configurationPolicies/windows-fixture";
        const string groupPath = "/beta/deviceManagement/reusablePolicySettings/group-fixture";
        var windowsFixture = JsonNode.Parse($$"""
            {
              "version": 1, "tenantId": "{{FirstId}}", "resourceId": "windows-fixture", "kind": "windowsProfile",
              "confirmedTemplateId": "fixture-template",
              "responses": {
                "{{profilePath}}": { "id": "windows-fixture", "platforms": "windows10", "settingCount": 0,
                  "templateReference": { "templateId": "earlier-template", "templateId": "fixture-template" },
                  "roleScopeTagIds": ["scope-fixture"] },
                "{{profilePath}}/settings": { "value": [] },
                "{{profilePath}}/assignments": { "value": [
                  { "id": "assignment-2", "target": { "@odata.type": "#microsoft.graph.allDevicesAssignmentTarget" } }
                ] },
                "{{groupPath}}": { "id": "group-fixture", "settingDefinitionId": "fixture-definition",
                  "referencingConfigurationPolicyCount": 1, "settingInstance": {
                    "@odata.type": "#microsoft.graph.deviceManagementConfigurationSimpleSettingInstance",
                    "settingDefinitionId": "fixture-definition", "simpleSettingValue": {
                      "@odata.type": "#microsoft.graph.deviceManagementConfigurationStringSettingValue", "value": "native-value"
                    }
                  } },
                "{{groupPath}}/referencingConfigurationPolicies": { "value": [{ "id": "windows-fixture" }] }
              }
            }
            """)!;
        beforePreview = window.Session.RequireProject();
        var nativePreview = await OpenIntune(windowsFixture);
        Require(PreviewText(nativePreview).Contains("fixture-template") && PreviewText(nativePreview).Contains("scope-fixture") &&
            PreviewText(nativePreview).Contains("allDevicesAssignmentTarget"), "Windows profile target snapshot was incomplete.");
        RequirePreviewOnly(nativePreview);

        foreach (var duplicate in new[]
        {
            "\"version\": 2", "\"kind\": \"wrong-kind\"", $"\"tenantId\": \"{SecondId}\"",
            "\"resourceId\": \"wrong-resource\"", "\"confirmedTemplateId\": \"wrong-template\"",
            "\"responses\": {}", """ "tenant\u0049d": null """,
            "\"extension\": 0, \"extension\": 1"
        })
            await RejectDuplicate(windowsFixture, duplicate);

        windowsFixture["kind"] = "windowsReusableGroup";
        windowsFixture["resourceId"] = "group-fixture";
        windowsFixture["confirmedDefinitionId"] = "fixture-definition";
        nativePreview = await OpenIntune(windowsFixture);
        Require(PreviewText(nativePreview).Contains("Reported referencing profiles (1)") &&
            PreviewText(nativePreview).Contains("native-value") && PreviewText(nativePreview).Contains("windows-fixture"),
            "Reusable setting impact was incomplete.");
        RequirePreviewOnly(nativePreview);
        Require(ReferenceEquals(beforePreview, window.Session.Current) && !window.Session.IsDirty,
            "Windows preview modified the project.");

        await RejectDuplicate(windowsFixture, "\"confirmedDefinitionId\": \"wrong-definition\"");

        windowsFixture["confirmedDefinitionId"] = "sensitive-mismatched-definition";
        pickers.IntuneFixture = windowsFixture.ToJsonString();
        Click(window, "Preview Intune fixture (offline)");
        await WaitFor(() => Status(window, "Intune preview or import failed."));
        Require(!Status(window, "sensitive-mismatched-definition") && ReferenceEquals(beforePreview, window.Session.Current),
            "Rejected fixture exposed source data or modified the project.");

        window.SelectPlatform(Platform.MacOS);
        pendingFixture = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pickers.IntunePickerGate = pendingFixture.Task;
        pickers.IntuneFixture = macFixture.ToJsonString();
        Click(window, "Preview Intune fixture (offline)");
        window.SelectPlatform(Platform.Windows);
        pendingFixture.SetResult();
        pickers.IntunePickerGate = Task.CompletedTask;
        await WaitFor(() => Status(window, intuneContextChanged) || IntuneDialog() is not null);
        Require(IntuneDialog() is null && ReferenceEquals(beforePreview, window.Session.Current),
            "The Intune picker accepted a stale platform.");

        var copyPath = At("intune-copy.dcproject");
        File.Copy(projectPath, copyPath);
        window.SelectPlatform(Platform.MacOS);
        macPreview = await OpenIntune(macFixture);
        // Simulate switching projects while the modal confirmation is pending.
        window.Session.Open(copyPath);
        var copy = window.Session.RequireProject();
        Require(copy.Id == beforePreview.Id, "The Intune project copy must share the original project ID.");
        window.RefreshContext();
        Click(macPreview, "Confirm local macOS import");
        await WaitFor(() => !macPreview.IsVisible && window.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, "Preview Intune fixture (offline)")).IsEnabled);
        Require(Status(window, intuneContextChanged) && ReferenceEquals(copy, window.Session.Current) &&
            !window.Session.IsDirty && savedBytes.SequenceEqual(File.ReadAllBytes(copyPath)),
            "The Intune confirmation accepted a copy with the same project ID.");

        Click(window, "_Close project");
        await WaitFor(() => Status(window, "Project closed."));
        window.SelectView(1);
        macPreview = await OpenIntune(macFixture);
        Require(Status(macPreview, "Open a local project to enable macOS import."), "Missing project-free preview guidance.");
        RequirePreviewOnly(macPreview);
        Require(window.Session.Current is null, "Intune preview opened a project.");
        pickers.OpenPath = projectPath;
        Click(window, "_Open project");
        await WaitFor(() => Status(window, "Project format 2"));
        Console.WriteLine("UI_FIXTURE_OK OfflineIntunePreview");

        Window? IntuneDialog() => desktop.Windows.SingleOrDefault(candidate => candidate.Title == "Intune import preview");

        async Task RejectDuplicate(JsonNode fixture, string duplicate)
        {
            const string previewTitle = "Intune import preview";
            const string error = "Intune preview or import failed. Check the fixture format, active platform, and policy validation.";
            window.Report("Checking offline Intune fixture.");
            await WaitFor(IntunePreviewReady);
            pickers.IntuneFixture = "{" + duplicate + "," + fixture.ToJsonString()[1..];
            Click(window, "Preview Intune fixture (offline)");
            await WaitFor(() => Status(window, error) || desktop.Windows.Any(candidate => candidate.Title == previewTitle));
            Require(window.StatusText == error && desktop.Windows.All(candidate => candidate.Title != previewTitle) &&
                ReferenceEquals(beforePreview, window.Session.Current) && !window.Session.IsDirty,
                $"Expected fixed UI error for duplicate fixture metadata ({duplicate}).");
        }

        bool IntunePreviewReady() => window.GetVisualDescendants().OfType<Button>()
            .Any(button => Equals(button.Content, "Preview Intune fixture (offline)") && button.IsEffectivelyEnabled);

        async Task<Window> OpenIntune(JsonNode fixture)
        {
            await WaitFor(IntunePreviewReady);
            var previousStatus = window.StatusText;
            pickers.IntuneFixture = fixture.ToJsonString();
            Click(window, "Preview Intune fixture (offline)");
            Window? dialog = null;
            await WaitFor(() => (dialog = IntuneDialog()) is not null ||
                (window.StatusText != previousStatus && Status(window, intuneContextChanged)));
            Require(dialog is not null, "The Intune picker rejected an edit and Save in the same project session.");
            return dialog!;
        }

        static string PreviewText(Window dialog) => dialog.GetVisualDescendants().OfType<TextBox>().Single().Text!;

        static void RequirePreviewOnly(Window dialog)
        {
            Require(dialog.GetVisualDescendants().OfType<TextBox>().Single().IsReadOnly &&
                dialog.GetVisualDescendants().OfType<Button>().All(button => !Equals(button.Content, "Confirm local macOS import")),
                "A preview-only fixture allowed editing or import.");
            Click(dialog, "Close preview");
        }

        async Task EditReferences(Platform platform, string input)
        {
            window.SelectPlatform(platform);
            window.SelectView(1);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var itemList = window.ActiveView!.GetVisualDescendants().OfType<ListBox>().Single();
            itemList.SelectedItem = itemList.Items.Cast<object>().Single(item => item.ToString()!.StartsWith("Rule"));
            Click(window, "Edit selected item");
            Window? dialog = null;
            await WaitFor(() => (dialog = desktop.Windows.SingleOrDefault(candidate => candidate.Title == "Edit policy item")) is not null);
            const string includedIds = "Included group IDs (comma or newline separated)";
            var opened = dialog ?? throw new InvalidOperationException("The policy editor did not open.");
            var advanced = opened.GetVisualDescendants().OfType<Expander>()
                .Single(section => Equals(section.Header, "Advanced included group IDs"));
            advanced.IsExpanded = true;
            await WaitFor(() => opened.GetVisualDescendants().OfType<TextBox>().Any(box => box.PlaceholderText == includedIds));
            var references = opened.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == includedIds);
            Require(references.AcceptsReturn, "The reference field does not accept newlines.");
            references.Focus();
            references.SelectAll();
            references.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = input });
            Require(references.Text == input, "The reference field did not preserve typed or pasted input.");
            Click(dialog!, "Apply");
            await WaitFor(() => Status(window, "Policy item updated in the local project."));
        }

        async Task Export(string expected, params string?[] paths)
        {
            pickers.Destinations = new(paths);
            Click(window, "Export files");
            try
            {
                await WaitFor(() => ReplacementConfirmation() is not null ||
                    (pickers.Destinations.Count == 0 && Status(window, expected)));
                if (ReplacementConfirmation() is { } confirmation)
                {
                    var button = confirmation.GetVisualDescendants().OfType<Button>()
                        .Single(control => control.Content is "Replace file" or "Replace files");
                    Click(confirmation, (string)button.Content!);
                    await WaitFor(() => Status(window, expected));
                }
            }
            catch (TimeoutException error)
            {
                throw new InvalidOperationException(
                    $"Expected export status '{expected}'. Actual status: '{window.StatusText}'.", error);
            }
        }

        Window? ReplacementConfirmation() => desktop.Windows.SingleOrDefault(candidate =>
            candidate.IsVisible && candidate.Title == "Replace existing policy files?");

        IEnumerable<string> Backups() => Directory.EnumerateFiles(root, ".device-control-export-*.bak");

        void RecoverGroups(string backup)
        {
            Require(Status(window, "Original retained at") && Status(window, Path.GetFileName(backup)) &&
                File.ReadAllText(backup) == "original groups", "Rollback did not retain and report the original groups file.");
            File.Move(backup, groups, overwrite: true);
            Originals();
        }

        void Originals() => Require(File.ReadAllText(groups) == "original groups" && File.ReadAllText(rules) == "original rules",
            "Export changed an original file on cancellation or failure.");
    }

    private static async Task ExercisePolicyImport(MainWindow window, ScriptedPicker pickers, string root)
    {
        const string groupsTitle = "Choose Windows Groups XML";
        const string rulesTitle = "Choose Windows Policy Rules XML";
        const string contextChanged = "Project or platform changed. Start the policy import again.";
        var source = Path.Combine(root, "policy-import.dcproject");
        var replacement = Path.Combine(root, "policy-import-copy.dcproject");
        var groups = Path.Combine(root, "policy-groups.xml");
        var rules = Path.Combine(root, "policy-rules.xml");
        const string latin1Declaration = "<?xml version=\"1.0\" encoding=\"iso-8859-1\"?>";
        var groupsText = latin1Declaration + "\r\n<!-- Périphériques -->\r\n" + WindowsGroups;
        var rulesText = latin1Declaration + "\r\n" + WindowsRules.Replace("Synthetic Windows rule", "Café pilot");
        File.WriteAllText(groups, groupsText, Encoding.Latin1);
        File.WriteAllText(rules, rulesText, Encoding.Latin1);

        var setup = new ProjectSession();
        setup.Create(source, "Local policy fixture");
        var existing = new OfflinePolicies(setup).Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair,
            "Existing Windows policy", WindowsGroups, WindowsRules);
        setup.Save();
        File.Copy(source, replacement);
        var originalBytes = File.ReadAllBytes(source);

        Click(window, "_Close project");
        await Open(source);
        window.GetVisualDescendants().OfType<ListBox>()
            .Single(list => Equals(Avalonia.Automation.AutomationProperties.GetName(list), "Workspace navigation"))
            .SelectedItem = "Policies";
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        SelectWindowsFormat();
        var original = window.Session.RequireProject();

        var pendingGroups = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pickers.PolicySelection = title => title == groupsTitle ? pendingGroups.Task
            : throw new InvalidOperationException("A stale import opened the rules picker.");
        Click(window, "Import policy");
        window.SelectPlatform(Platform.MacOS);
        pendingGroups.SetResult(groups);
        await WaitFor(() => Status(window, contextChanged) || Status(window, "A stale import opened the rules picker."));
        Require(Status(window, contextChanged), "The import opened a second picker after the platform changed.");
        RequireUnchanged(original, source);

        SelectWindowsFormat();
        var pendingRules = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rulesRequested = false;
        pickers.PolicySelection = title =>
        {
            if (title == groupsTitle)
                return Task.FromResult<string?>(groups);
            Require(title == rulesTitle, $"Unexpected picker: {title}");
            rulesRequested = true;
            return pendingRules.Task;
        };
        Click(window, "Import policy");
        await WaitFor(() => rulesRequested);
        await Open(replacement);
        var copy = window.Session.RequireProject();
        Require(copy.Id == original.Id && copy.Policies.Single().Id == existing.Id,
            "The replacement must share the project and policy IDs.");
        pendingRules.SetResult(rules);
        await WaitFor(() => Status(window, contextChanged) || window.Session.IsDirty);
        Require(Status(window, contextChanged), "The completed Windows pair crossed project sessions.");
        RequireUnchanged(copy, replacement);

        pickers.PolicySelection = title => title == groupsTitle ? Task.FromResult<string?>(null)
            : throw new InvalidOperationException("Canceling groups opened the rules picker.");
        Click(window, "Import policy");
        Require(Status(window, contextChanged), "Canceling groups changed the status.");
        RequireUnchanged(copy, replacement);

        rulesRequested = false;
        pickers.PolicySelection = title =>
        {
            if (title == groupsTitle)
                return Task.FromResult<string?>(groups);
            Require(title == rulesTitle, $"Unexpected picker: {title}");
            rulesRequested = true;
            return Task.FromResult<string?>(null);
        };
        Click(window, "Import policy");
        await WaitFor(() => rulesRequested);
        Require(Status(window, contextChanged), "Canceling rules changed the status.");
        RequireUnchanged(copy, replacement);

        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pickers.PolicySelection = title => title == groupsTitle ? pending.Task : Task.FromResult<string?>(rules);
        Click(window, "Import policy");
        var added = window.Session.AddGroup(Platform.Windows, "Same-session edit");
        window.RefreshContext();
        pending.SetResult(groups);
        await WaitFor(() => Status(window, "Policy imported into the local project."));
        var updated = window.Session.RequireProject();
        Require(window.Session.IsDirty && updated.Groups.Contains(added) && updated.Policies.Length == 2 &&
            updated.Policies.Any(policy => policy.Id == existing.Id) &&
            updated.Policies.Any(policy => policy.Id != existing.Id && policy.Platform == Platform.Windows),
            "The Windows pair did not import alongside the existing policy and same-session edit.");
        var imported = updated.Policies.Single(policy => policy.Id != existing.Id);
        Require(imported.Primary == groupsText && imported.Secondary == rulesText,
            "The declared XML encoding or original source text was lost during import.");
        Require(originalBytes.SequenceEqual(File.ReadAllBytes(replacement)), "Import wrote the project before Save.");
        Click(window, "_Save");
        const string savedStatus = "Saved policy-import-copy.dcproject";
        if (window.StatusText != savedStatus)
        {
            throw new InvalidOperationException($"Expected '{savedStatus}', got '{window.StatusText}'. " +
                $"Session dirty: {window.Session.IsDirty}. " +
                $"Replacement bytes unchanged: {originalBytes.SequenceEqual(File.ReadAllBytes(replacement))}.");
        }
        var saved = new ProjectStore(replacement).Load().Project;
        Require(!window.Session.IsDirty && saved.Groups.Any(group => group.Id == added.Id && group.Name == added.Name) &&
            saved.Policies.SequenceEqual(updated.Policies) && originalBytes.SequenceEqual(File.ReadAllBytes(source)),
            "Save did not persist the Windows pair and the same-session edit to the selected project.");
        Console.WriteLine("UI_FIXTURE_OK PolicyImportContext");

        var invalidRules = Path.Combine(root, "invalid-utf8.xml");
        File.WriteAllText(invalidRules, WindowsRules.Replace("Synthetic Windows rule", "Café pilot"), Encoding.Latin1);
        pickers.PolicySelection = title => Task.FromResult<string?>(title == groupsTitle ? groups : invalidRules);
        Click(window, "Import policy");
        await WaitFor(() => Status(window, "encoding") || window.Session.IsDirty);
        Require(Status(window, "encoding") && ReferenceEquals(updated, window.Session.Current) && !window.Session.IsDirty,
            "Malformed UTF-8 in the Rules file changed the project.");

        window.SelectPlatform(Platform.MacOS);
        window.ActiveView!.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => box.ItemsSource is PolicyFileFormat[]).SelectedItem = PolicyFileFormat.MacJson;
        var invalidJson = Path.Combine(root, "invalid-utf8.json");
        var utf16Json = Path.Combine(root, "utf16.json");
        var jsonText = MacJson.Replace("Synthetic macOS rule", "Café pilot")
            .Replace("\"global\":", "\"features\": { \"removableMedia\": { \"disable\": true } }, \"global\":");
        File.WriteAllText(invalidJson, jsonText, Encoding.Latin1);
        File.WriteAllText(utf16Json, jsonText, Encoding.Unicode);

        var preImport = window.Session.RequireProject();
        pickers.PolicySelection = _ => Task.FromResult<string?>(invalidJson);
        Click(window, "Import policy");
        await WaitFor(() => Status(window, "Policy file contains invalid text encoding.") || window.Session.IsDirty);
        Require(Status(window, "Policy file contains invalid text encoding.") &&
            ReferenceEquals(preImport, window.Session.Current) && !window.Session.IsDirty,
            "Malformed UTF-8 JSON changed the project.");

        pickers.PolicySelection = _ => Task.FromResult<string?>(utf16Json);
        Click(window, "Import policy");
        await WaitFor(() => Status(window, "Policy imported into the local project."));
        Require(window.Session.RequireProject().Policies.Single(policy => policy.Platform == Platform.MacOS).Primary == jsonText,
            "The Unicode BOM or original JSON text was lost during import.");
        Require(window.ActiveView!.GetVisualDescendants().OfType<TextBlock>().Any(block =>
            block.Text?.Contains("macOS default enforcement: Allow", StringComparison.Ordinal) == true),
            "The Policies view did not show the configured macOS default enforcement.");
        Require(window.ActiveView!.GetVisualDescendants().OfType<TextBlock>().Any(block =>
            block.Text?.Contains("Configured macOS features: Removable media: Disabled", StringComparison.Ordinal) == true),
            "The Policies view did not show the explicitly disabled macOS feature.");
        Click(window, "_Save");
        await WaitFor(() => !window.Session.IsDirty);
        window.SelectPlatform(Platform.Windows);
        Console.WriteLine("UI_FIXTURE_OK PolicyImportEncoding");

        async Task Open(string path)
        {
            pickers.OpenPath = path;
            Click(window, "_Open project");
            await WaitFor(() => Status(window, $"Opened {Path.GetFileName(path)}"));
        }

        void SelectWindowsFormat()
        {
            window.SelectPlatform(Platform.Windows);
            window.ActiveView!.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => box.ItemsSource is PolicyFileFormat[]).SelectedItem = PolicyFileFormat.WindowsXmlPair;
        }

        void RequireUnchanged(Project expected, string path) =>
            Require(ReferenceEquals(expected, window.Session.Current) && !window.Session.IsDirty &&
                originalBytes.SequenceEqual(File.ReadAllBytes(path)), "A discarded import changed the project.");
    }

    private static async Task ExerciseInventoryPolicyGroup(IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window, ScriptedPicker pickers, string root)
    {
        var path = Path.Combine(root, "inventory-policy-group.dcproject");
        var setup = new ProjectSession();
        setup.Create(path, "Inventory policy group");
        var workflows = new OfflinePolicies(setup);
        var policy = workflows.Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair, "Inventory policy",
            WindowsGroups, WindowsRules);
        var project = setup.RequireProject();
        setup.Update(project with
        {
            Inventory =
            [
                new(Guid.NewGuid(), "A missing serial", "1234", "5678"),
                new(Guid.NewGuid(), "B pattern serial", "1234", "5678", "SERIAL*"),
                new(Guid.NewGuid(), "C literal serial", "12ab", "56cd", "Serial-01")
            ]
        });
        setup.Save();
        pickers.OpenPath = path;
        Click(window, "_Open project");
        await WaitFor(() => Status(window, $"Opened {Path.GetFileName(path)}"));
        window.SelectPlatform(Platform.Windows);
        window.SelectView(1);
        var before = window.Session.RequireProject();

        var dialog = await OpenGroupDialog();
        var chooser = dialog.GetVisualDescendants().OfType<ComboBox>().Single();
        var create = dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Create group"));
        Require(chooser.SelectedIndex == -1 && !create.IsEnabled, "A device was selected by default.");
        chooser.SelectedIndex = 0;
        Require(!create.IsEnabled, "A missing serial could create a broader match.");
        chooser.SelectedIndex = 1;
        Require(!create.IsEnabled, "A wildcard serial could create a broader match.");
        chooser.SelectedIndex = 2;
        Require(create.IsEnabled && Status(dialog, "All conditions must match") &&
            Status(dialog, "12AB_56CD") && Status(dialog, "Serial-01"), "Match preview is incomplete.");
        Click(dialog, "Cancel");
        Require(ReferenceEquals(before, window.Session.Current), "Cancelling changed the project.");

        dialog = await OpenGroupDialog();
        dialog.GetVisualDescendants().OfType<ComboBox>().Single().SelectedIndex = 2;
        dialog.GetVisualDescendants().OfType<TextBox>()
            .Single(input => AutomationProperties.GetName(input) == "Policy group name").Text = "Review & test";
        Click(dialog, "Create group");
        await WaitFor(() => Status(window, "Policy group created"));
        var after = window.Session.RequireProject();
        var edited = after.Policies.Single();
        var groups = XElement.Parse(edited.Primary).Elements("Group").ToArray();
        var appended = groups.Last();
        var descriptors = appended.Element("DescriptorIdList")!;
        Require(groups.Length == 3 && XNode.DeepEquals(XElement.Parse(WindowsGroups),
                new XElement("Groups", groups.Take(2))) &&
            appended.Element("Name")?.Value == "Review & test" && appended.Element("MatchType")?.Value == "MatchAll" &&
            descriptors.Elements().Count() == 3 && descriptors.Element("PrimaryId")?.Value == "RemovableMediaDevices" &&
            descriptors.Element("VID_PID")?.Value == "12AB_56CD" && descriptors.Element("SerialNumberId")?.Value == "Serial-01",
            "The new policy group differs from the confirmed match or changed an existing group.");
        Require(edited.Secondary == policy.Secondary && after.Inventory == before.Inventory &&
            OfflinePolicies.Read(edited).Report.CanExport, "Group creation changed rule bytes, inventory, or export validity.");
        window.Session.Save();
        var reopened = new ProjectSession();
        reopened.Open(path);
        Require(reopened.RequireProject().Policies.Single() == edited, "The group did not persist on reopen.");
        Console.WriteLine("DESKTOP_UI_OK Windows inventory policy group preview, cancellation, creation, save and reopen.");

        async Task<Window> OpenGroupDialog()
        {
            Click(window, "Create group from inventory");
            await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Create group from inventory"));
            return desktop.Windows.Single(candidate => candidate.Title == "Create group from inventory");
        }
    }

    private static async Task ExercisePolicySelection(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window,
        ScriptedPicker pickers, string root)
    {
        const string readOnlyReason = "Read-only. The selected item has no editable fields.";
        const string nameField = "Name";
        const string refsField = "Included group IDs (comma or newline separated)";
        var path = Path.Combine(root, "policy-selection.dcproject");
        var setup = new ProjectSession();
        setup.Create(path, "Policy editor selections");
        var workflows = new OfflinePolicies(setup);
        var groups = WindowsGroups.Replace("<Name>First", """<Name source="preserve">First""");
        var rules = WindowsRules.Replace("<Name>Synthetic Windows rule", """<Name source="preserve">Synthetic Windows rule""");
        var valid = workflows.Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair, "Editable policy", groups, rules);

        var invalidRules = XElement.Parse(rules);
        var firstRule = invalidRules.Element("PolicyRule")!;
        firstRule.Element("Entry")!.SetElementValue("Type", "Unknown");
        firstRule.Element("Entry")!.SetElementValue("Options", "invalid");
        firstRule.Element("Entry")!.SetElementValue("AccessMask", "0");
        var secondRule = new XElement(firstRule);
        secondRule.SetAttributeValue("Id", "{55555555-5555-4555-8555-555555555555}");
        secondRule.Element("Entry")!.SetAttributeValue("Id", "{66666666-6666-4666-8666-666666666666}");
        invalidRules.Add(secondRule);
        var invalidGroups = XElement.Parse(groups);
        var brokenGroup = invalidGroups.Elements("Group").First();
        const string unknownGroup = "{ABCDEF01-2345-6789-ABCD-EF0123456789}";
        brokenGroup.Element("DescriptorIdList")!.Add(new XElement("GroupId", unknownGroup));
        var invalid = workflows.Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair, "Invalid policy",
            invalidGroups.ToString(), invalidRules.ToString());
        var unreadable = valid with { Id = Guid.NewGuid(), Name = "Unreadable", Primary = "<Groups>" };
        var duplicate = valid with { Id = Guid.Parse(FirstId), Name = "Groups.xml" };
        var sibling = duplicate with { Id = Guid.Parse("11111111-1111-4111-8111-111111111112") };
        var initial = setup.RequireProject();
        setup.Update(initial with
        {
            Policies = initial.Policies.Add(unreadable).Add(duplicate).Add(sibling),
            DenyDrafts = [new(unreadable.Id, "rule", "Reviewed", "Write", "SerialNumber", "123", null, "Fixture", 1, 0, 0)]
        });
        setup.Save();

        pickers.OpenPath = path;
        Click(window, "_Open project");
        await WaitFor(() => Status(window, $"Opened {Path.GetFileName(path)}"));
        window.SelectPlatform(Platform.Windows);
        window.SelectView(1);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

        var view = window.ActiveView!;
        var chooser = view.GetVisualDescendants().OfType<ComboBox>()
            .Single(control => control.Items.Cast<object>().Any(item => item.ToString() == valid.Name));
        var items = view.GetVisualDescendants().OfType<ListBox>().Single();
        var edit = view.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Edit selected item"));
        var reason = view.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == readOnlyReason);
        var diagnostics = view.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Policy diagnostics");

        var targets = new OfflinePolicies(window.Session).Targets(Platform.Windows);
        var labels = chooser.Items.Cast<object>().Select(item => item.ToString()).ToArray();
        Require(targets.Select(target => target.Target.PolicyId).SequenceEqual(
                new[] { valid.Id.ToString(), duplicate.Id.ToString(), sibling.Id.ToString() }) &&
            labels.Distinct().Count() == labels.Length && labels.TakeLast(2).SequenceEqual(targets.Skip(1).Select(target => target.Label)),
            "An unreadable policy blocked valid targets or same-name policy labels were ambiguous across views.");
        var remove = view.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Remove invalid policy"));
        SelectPolicy(unreadable);
        Require(remove.IsVisible && !remove.IsEnabled && Status(window, "Reviewed drafts prevent removal"),
            "An unreadable policy with a linked draft offered removal or hid the reason.");
        SelectPolicy(valid);
        Require(!remove.IsVisible && !edit.IsEnabled && !reason.IsVisible && !diagnostics.IsVisible, "The empty selection was not reset.");
        SelectItem("Group · First · ");
        Require(!edit.IsEnabled && reason.IsVisible && AutomationProperties.GetHelpText(edit) == readOnlyReason,
            "The attributed group name did not expose a read-only reason.");
        Require(view.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text?.Contains("""<Name source="preserve">First""") == true),
            "The attributed group name was missing from the item details.");

        SelectItem("Group · Second · ");
        var dialog = await OpenEdit();
        Require(dialog.GetVisualDescendants().OfType<TextBox>().Single().PlaceholderText == nameField,
            "The plain group name was not editable.");
        Click(dialog, "Cancel");

        SelectItem("Rule · Synthetic Windows rule · ");
        Require(Status(window, $"First · {FirstWindowsId}") && Status(window, "Device write, File write") &&
            Status(window, "Offline checks passed") && Status(window, "Native validation pending"),
            "The inspector did not resolve group names, decode operations, or label the scope of validation.");
        dialog = await OpenEdit();
        await WaitFor(() => dialog.GetVisualDescendants().OfType<Expander>().Count() == 2);
        var advanced = dialog.GetVisualDescendants().OfType<Expander>().ToArray();
        Require(advanced.All(section => !section.IsExpanded) && Status(dialog, "First"),
            "The current named membership was hidden or advanced IDs were expanded by default.");
        foreach (var section in advanced)
            section.IsExpanded = true;
        await WaitFor(() => dialog.GetVisualDescendants().OfType<TextBox>().Any(field => field.PlaceholderText == refsField));
        var fields = dialog.GetVisualDescendants().OfType<TextBox>().ToArray();
        Require(fields.All(field => field.PlaceholderText != nameField) &&
            fields.Any(field => field.PlaceholderText == "Excluded group IDs (comma or newline separated)"),
            "The attributed rule name was offered for editing or an advanced reference field was missing.");
        var included = dialog.GetVisualDescendants().OfType<ComboBox>()
            .Single(control => AutomationProperties.GetName(control) == "Included groups");
        var changeMembership = dialog.GetVisualDescendants().OfType<Button>()
            .Single(control => AutomationProperties.GetName(control) == "Change included groups membership");
        var availableGroups = included.Items.Cast<PolicyItem>().ToArray();
        Require(availableGroups.Select(group => group.Name).SequenceEqual(new[] { "First", "Second" }),
            "The rule editor did not offer named groups from the selected policy.");
        included.SelectedItem = availableGroups[0];
        Require(Equals(changeMembership.Content, "Remove group"), "The selected included group was not removable.");
        changeMembership.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        included.SelectedItem = availableGroups[1];
        Require(Equals(changeMembership.Content, "Add group"), "The selected group was not available to add.");
        changeMembership.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(fields.Single(field => field.PlaceholderText == refsField).Text == SecondWindowsId,
            "Named editing and advanced group IDs did not stay synchronized.");
        Click(dialog, "Apply");
        await WaitFor(() => Status(window, "Policy item updated in the local project."));
        var changedRule = XElement.Parse(window.Session.RequireProject().Policies.Single(policy => policy.Id == valid.Id).Secondary!)
            .Element("PolicyRule")!;
        Require((string?)changedRule.Element("Name")?.Attribute("source") == "preserve" &&
            changedRule.Element("Name")!.Value == "Synthetic Windows rule" &&
            changedRule.Element("IncludedIdList")?.Element("GroupId")?.Value == SecondWindowsId,
            "Editing a rule reference did not preserve the attributed name or save the reference.");
        Require(items.SelectedItem?.ToString()?.StartsWith("Rule · Synthetic Windows rule · ", StringComparison.Ordinal) == true &&
            edit.IsVisible, "Editing a policy rule lost the item being inspected.");
        Require(Status(window, $"Second · {SecondWindowsId}"),
            "The inspector did not refresh the named rule reference after editing.");

        var candidateBeforeComparison = window.Session.RequireProject();
        Click(window, "Compare");
        await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Compare policies"));
        var comparison = desktop.Windows.Single(candidate => candidate.Title == "Compare policies");
        var baselines = comparison.GetVisualDescendants().OfType<ComboBox>().Single();
        var comparisonText = comparison.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Policy comparison");
        Require(baselines.SelectedItem is null && comparisonText.Text?.Contains("Choose a project policy", StringComparison.Ordinal) == true,
            "The comparison inferred a baseline before the user made a selection.");
        baselines.SelectedItem = baselines.Items.Cast<object>().Single(choice => choice.ToString() == labels[^2]);
        Require(comparisonText.Text?.Contains("Modified · Rule · Synthetic Windows rule", StringComparison.Ordinal) == true &&
            comparisonText.Text.Contains($"First · {FirstWindowsId}", StringComparison.Ordinal) &&
            comparisonText.Text.Contains($"Second · {SecondWindowsId}", StringComparison.Ordinal),
            "The comparison did not show the named group before and after the rule edit.");
        pickers.HandoffParent = root;
        try
        {
            Click(comparison, "Export compared handoff");
            await WaitFor(() => !comparison.IsVisible && Status(window, "Verified policy handoff"));
        }
        finally { pickers.HandoffParent = null; }
        var comparisonFolder = Directory.GetDirectories(root, "Policy-handoff-*").Single();
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(comparisonFolder, PolicyHandoff.ManifestName)))!;
        Require((string?)manifest["baselineRevision"] == OfflinePolicies.PolicyDigest(duplicate),
            "Exporting from the comparison lost the selected baseline.");
        Click(window, "Export handoff");
        await WaitFor(() => Status(window, "Handoff canceled"));
        Require(Directory.GetDirectories(root, "Policy-handoff-*").Length == 1 &&
            window.Session.RequireProject() == candidateBeforeComparison,
            "Comparing policies or canceling a handoff modified the project or wrote another handoff.");

        SelectPolicy(invalid);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var expected = OfflinePolicies.Read(invalid).Report.Diagnostics;
        var ruleIssues = expected.Where(issue => issue.Location.StartsWith("PolicyRules.xml/", StringComparison.Ordinal)).ToArray();
        Require(ruleIssues.Length == 6 && ruleIssues.Select(issue => issue.Message).Distinct().Count() == 3 &&
            ruleIssues.Select(issue => issue.Location).Distinct().Count() == 2,
            "The diagnostics fixture did not produce repeated messages at different locations.");
        var diagnosticPeer = ControlAutomationPeer.CreatePeerForElement(diagnostics);
        Require(diagnostics.IsVisible && diagnostics.Focus() && diagnosticPeer is IValueProvider { IsReadOnly: true, Value: { } accessibleDiagnostics } &&
            accessibleDiagnostics.Split(Environment.NewLine).SequenceEqual(expected.Select(issue => $"{issue.Location} · {issue.Message}")),
            "Policy diagnostics were unavailable to keyboard or automation, reordered, truncated, or missing locations.");
        var groupIssue = expected.Single(issue => issue.Message.StartsWith("Unknown group reference", StringComparison.Ordinal));
        diagnostics.CaretIndex = diagnostics.Text!.IndexOf(groupIssue.Location, StringComparison.Ordinal);
        Click(window, "Inspect affected item");
        Require(items.SelectedItem?.ToString()?.EndsWith((string)brokenGroup.Attribute("Id")!, StringComparison.Ordinal) == true,
            "The diagnostic did not select the brace-form group with an unresolved dependency.");
        var secondLocation = diagnostics.Text.IndexOf(ruleIssues.Last().Location, StringComparison.Ordinal);
        diagnostics.CaretIndex = secondLocation;
        Click(window, "Inspect affected item");
        Require(items.SelectedItem?.ToString()?.Contains("55555555-5555-4555-8555-555555555555", StringComparison.Ordinal) == true,
            "The diagnostic did not select the rule at the caret's issue location.");
        var beforeRemoval = window.Session.RequireProject();
        foreach (var action in new[] { "Cancel", "Remove from project" })
        {
            Click(window, "Remove invalid policy");
            await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Remove invalid policy?"));
            var confirmation = desktop.Windows.Single(candidate => candidate.Title == "Remove invalid policy?");
            Require(Status(confirmation, invalid.Id.ToString()), "Removal did not identify the selected policy.");
            Click(confirmation, action);
            await WaitFor(() => !confirmation.IsVisible);
            if (action == "Cancel")
                Require(window.Session.RequireProject() == beforeRemoval, "Canceling removal changed the project.");
        }
        await WaitFor(() => Status(window, "Policy removed from the project."));
        var afterRemoval = window.Session.RequireProject();
        Require(afterRemoval.Policies.SequenceEqual(beforeRemoval.Policies.Remove(invalid)) &&
            afterRemoval.DenyDrafts.SequenceEqual(beforeRemoval.DenyDrafts),
            "Removal changed another policy or draft.");
        SelectPolicy(valid);
        Require(!diagnostics.IsVisible && string.IsNullOrEmpty(diagnostics.Text) && !reason.IsVisible,
            "Changing policy did not clear previous diagnostics or the read-only reason.");
        Click(window, "_Save");
        await WaitFor(() => Status(window, $"Saved {Path.GetFileName(path)}"));
        chooser.SelectedItem = chooser.Items.Cast<OfflinePolicies.PolicyChoice>().Single(item => item.Policy.Id == sibling.Id);
        var id = view.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Single(block => AutomationProperties.GetName(block) == "Local policy ID");
        id.SelectAll();
        Require(id.Focus() && id.CanCopy && id.SelectedText.Contains(sibling.Id.ToString()), "Policy ID was not copyable.");
        Click(window, "Edit label");
        await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Edit local policy label"));
        var rename = desktop.Windows.Single(candidate => candidate.Title == "Edit local policy label");
        var input = rename.GetVisualDescendants().OfType<TextBox>().Single();
        input.Text = " ";
        Click(rename, "Apply");
        Require(rename.IsVisible && input.IsFocused && !window.Session.IsDirty, "A blank label was accepted.");
        input.Text = " Pilot fleet ";
        Click(rename, "Apply");
        await WaitFor(() => Status(window, "Local label updated"));
        Click(window, "_Save");
        Click(window, "_Open project");
        await WaitFor(() => Status(window, $"Opened {Path.GetFileName(path)}"));
        var renamed = sibling with { Name = "Pilot fleet" };
        SelectPolicy(renamed);
        Require(window.Session.RequireProject().Policies.Contains(duplicate) &&
            window.Session.RequireProject().Policies.Contains(renamed) &&
            OfflinePolicies.PolicyDigest(renamed) == OfflinePolicies.PolicyDigest(sibling) &&
            new OfflinePolicies(window.Session).Targets(Platform.Windows).Single(target =>
                target.Target.PolicyId == sibling.Id.ToString()).Label == renamed.Name,
            "The local label did not survive reopening or changed policy contents or draft identity.");

        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pickers.PendingSave = pending.Task;
        Click(window, "Export files");
        await WaitFor(() => pickers.PendingSave is null);
        Require(pickers.ExportPickerTitles.Last() == "Export Groups.xml (1 of 2) — Windows · Pilot fleet" &&
            pickers.SuggestedExportName == "Pilot-fleet-Groups.xml", "Export did not identify the relabeled policy.");
        SelectPolicy(valid);
        var abandoned = Path.Combine(root, "abandoned.xml");
        pending.SetResult(abandoned);
        await WaitFor(() => Status(window, "Start the export again"));
        Require(!File.Exists(abandoned), "A changed policy selection allowed export.");

        SelectPolicy(renamed);
        Click(window, "Edit label");
        await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Edit local policy label"));
        var staleLabel = desktop.Windows.Single(candidate => candidate.Title == "Edit local policy label");
        staleLabel.GetVisualDescendants().OfType<TextBox>().Single().Text = "Should not be installed";
        var sharedProject = window.Session.RequireProject();
        window.Session.SaveCopy(Path.Combine(root, "policy-label-copy.dcproject"));
        Require(ReferenceEquals(sharedProject, window.Session.Current), "Save a copy must exercise the same project reference.");
        window.RefreshContext();
        Click(staleLabel, "Apply");
        await WaitFor(() => Status(window, "Project or policy changed. Review the selection again."));
        Require(window.Session.RequireProject().Policies.Contains(renamed), "A pending label edit crossed a project copy.");

        SelectPolicy(renamed);
        pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pickers.PendingSave = pending.Task;
        var pickerCount = pickers.ExportPickerTitles.Count;
        Click(window, "Export files");
        await WaitFor(() => pickers.PendingSave is null);
        window.Session.SaveCopy(Path.Combine(root, "policy-export-copy.dcproject"));
        window.RefreshContext();
        pending.SetResult(abandoned);
        await WaitFor(() => Status(window, "Start the export again"));
        Require(!File.Exists(abandoned) && pickers.ExportPickerTitles.Count == pickerCount + 1,
            "A pending policy export crossed a project copy.");
        Console.WriteLine("UI_FIXTURE_OK PolicySelection");

        void SelectPolicy(ProjectPolicy policy) =>
            chooser.SelectedItem = chooser.Items.Cast<object>().Single(item => item.ToString() == policy.Name);

        void SelectItem(string prefix) =>
            items.SelectedItem = items.Items.Cast<object>().Single(item => item.ToString()!.StartsWith(prefix, StringComparison.Ordinal));

        async Task<Window> OpenEdit()
        {
            Require(edit.IsEnabled && !reason.IsVisible && string.IsNullOrEmpty(AutomationProperties.GetHelpText(edit)),
                "An editable selection retained the read-only state.");
            Click(window, "Edit selected item");
            Window? opened = null;
            await WaitFor(() => (opened = desktop.Windows.SingleOrDefault(candidate => candidate.Title == "Edit policy item")) is not null);
            return opened!;
        }
    }

    private static async Task ExerciseProjectOpen(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window,
        ScriptedPicker pickers, string root)
    {
        var source = Path.Combine(root, "open-source.dcproject");
        var target = Path.Combine(root, "open-target.dcproject");
        new ProjectStore(source).Create(Project.Create("Open source"));
        new ProjectStore(target).Create(Project.Create("Open target"));
        pickers.OpenPath = source;
        Click(window, "_Open project");
        await WaitFor(() => window.Session.Path == source);

        var pending = pickers.HoldNextOpen();
        Click(window, "_Open project");
        window.Session.AddGroup(Platform.Windows, "Edit during picker");
        window.RefreshContext();
        var edited = window.Session.RequireProject();
        pending.SetResult(target);
        await WaitFor(() => Confirmation() is not null || window.Session.Path == target);
        Require(Confirmation() is not null, "Project open silently discarded an edit made during the picker.");
        Click(Confirmation()!, "Cancel");
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Require(ReferenceEquals(edited, window.Session.Current) && window.Session.IsDirty,
            "Canceling discard did not retain the intervening edit.");

        pending = await StartDirtyOpen();
        pending.SetResult(null);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Require(Confirmation() is null && ReferenceEquals(edited, window.Session.Current) &&
            window.Session.IsDirty, "Canceling the picker did not retain the existing edit.");

        pending = await StartDirtyOpen();
        window.Session.AddGroup(Platform.Windows, "Edit after discard approval");
        window.RefreshContext();
        pending.SetResult(target);
        await WaitFor(() => Confirmation() is not null || window.Session.Path == target);
        Require(Confirmation() is not null, "Discard approval carried over to a later edit.");
        Click(Confirmation()!, "Cancel");
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

        pending = await StartDirtyOpen();
        pending.SetResult(target);
        await WaitFor(() => Confirmation() is not null || window.Session.Path == target);
        Require(Confirmation() is null && window.Session.Path == target,
            "Unchanged edits prompted for discard twice.");

        pending = pickers.HoldNextOpen();
        Click(window, "_Open project");
        Click(window, "_Close project");
        pickers.OpenPath = target;
        Click(window, "_Open project");
        await WaitFor(() => window.Session.Path == target);
        var reopened = window.Session.Current;
        pending.SetResult(source);
        await WaitFor(() => Status(window, "Project changed. Start the open again.") || window.Session.Path == source);
        Require(ReferenceEquals(reopened, window.Session.Current),
            "A pending picker replaced a reopened project session.");
        Console.WriteLine("UI_FIXTURE_OK ProjectOpenContext");

        Window? Confirmation() => desktop.Windows.SingleOrDefault(dialog => dialog.Title == "Unsaved project");

        async Task<TaskCompletionSource<string?>> StartDirtyOpen()
        {
            var selection = pickers.HoldNextOpen();
            Click(window, "_Open project");
            Click(Confirmation()!, "Discard changes");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            return selection;
        }
    }

    private static async Task ExerciseSampleProject(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window,
        ScriptedPicker pickers, string root)
    {
        window.SelectView(0);
        await Idle();
        var path = Path.Combine(root, "offline-sample.dcproject");
        var occupied = Path.Combine(root, "occupied-sample.dcproject");
        File.WriteAllText(occupied, "keep these bytes");
        pickers.NewProjectSelection = () => Task.FromResult<string?>(null);
        Click(window, "Try the offline sample");
        Require(window.Session.Current is null && !File.Exists(path), "Cancelling created or opened a sample.");

        pickers.NewProjectSelection = () => Task.FromResult<string?>(occupied);
        Click(window, "Try the offline sample");
        Require(window.Session.Current is null && File.ReadAllText(occupied) == "keep these bytes",
            "Creating a sample changed an occupied destination.");

        pickers.NewProjectSelection = () => Task.FromResult<string?>(path);
        Click(window, "Try the offline sample");
        await Idle();
        var sample = new ProjectStore(path).Load().Project;
        Require(window.ActivePlatform == Platform.Windows && sample.Name == "Offline sample" &&
            sample.Groups.Length == 2 && sample.Inventory.Length == 1 && sample.Policies.Length == 2 &&
            !window.Session.IsDirty, "The sample did not open with both platforms, policies and saved inventory.");
        var policies = new OfflinePolicies(window.Session);
        var target = policies.Targets(Platform.Windows).Single();
        var rule = target.Rules.Single();
        var results = await HuntingQueries.Fixtures().RunAsync(HuntingPresets.PolicyImpact, CancellationToken.None);
        var denied = results.Rows.Single(row => row.Value("RemovableStoragePolicyVerdict") == "Deny");
        var draft = DenyDraftPreview.Create(results, denied.RowNumber, target.Target, rule, DeniedOperation.Write);
        Require(draft.Rule.ObservedPolicyName == denied.Value("RemovableStoragePolicy"),
            "The sample policy did not match the built-in denied event.");

        window.SelectView(1);
        await Idle();
        var groupsXml = Path.Combine(root, "SampleGroups.xml");
        var rulesXml = Path.Combine(root, "SampleRules.xml");
        pickers.Destinations.Enqueue(groupsXml);
        pickers.Destinations.Enqueue(rulesXml);
        Click(window, "Export files");
        await WaitFor(() => Status(window, "Local policy files exported."));
        var editor = new PolicyEditorService(PolicyPlatform.Windows);
        editor.Import(PolicyFileFormat.WindowsXmlPair, File.ReadAllText(groupsXml), File.ReadAllText(rulesXml));
        Require(editor.Report.CanExport && editor.WindowsDenyRules.Single().Name == "Block media",
            "The sample Windows export lost the practice deny rule or group references.");

        window.SelectPlatform(Platform.MacOS);
        var macJson = Path.Combine(root, "SampleMac.json");
        pickers.Destinations.Enqueue(macJson);
        Click(window, "Export files");
        await WaitFor(() => File.Exists(macJson) && Status(window, "Local policy files exported."));
        var macPolicy = MacPolicy.Import(File.ReadAllText(macJson));
        Require(macPolicy.Snapshot()["rules"]!.AsArray().Count == 1, "The sample macOS export lost its rule.");

        window.SelectPlatform(Platform.Windows);
        window.SelectView(2);
        await Idle();
        var hunting = (HuntingEditor)window.ActiveView!;
        Click(window, "Policy impact preset");
        Click(window, "Run query");
        var resultRows = hunting.FindControl<ListBox>("RowsBox")!;
        await WaitFor(() => resultRows.ItemCount == 3);
        var jump = hunting.FindControl<Button>("GoToDraftButton")!;
        resultRows.SelectedIndex = 1;
        Require(!jump.IsVisible, "An allow event offered a deny draft.");
        resultRows.SelectedIndex = 0;
        Click(window, "Go to draft review");
        var targetPicker = hunting.FindControl<ComboBox>("TargetBox")!;
        await WaitFor(() => targetPicker.ItemCount == 1 && targetPicker.IsFocused);
        Require(window.Session.RequireProject().DenyDrafts.IsEmpty, "Jumping to review created a draft.");
        targetPicker.SelectedIndex = 0;
        hunting.FindControl<ComboBox>("RuleBox")!.SelectedIndex = 0;
        hunting.FindControl<ComboBox>("OperationBox")!.SelectedItem = DeniedOperation.Write;
        Click(window, "Review draft");
        hunting.FindControl<CheckBox>("ConfirmBox")!.IsChecked = true;
        Click(window, "Save local draft");
        var openTarget = hunting.FindControl<Button>("OpenDraftTargetButton")!;
        await WaitFor(() => openTarget.IsEffectivelyEnabled);
        Click(window, "_Save");
        Require(!window.Session.IsDirty && new ProjectStore(path).Load().Project.DenyDrafts.Length == 1,
            "Saving the sample project did not persist the reviewed draft.");
        Require(openTarget.IsEffectivelyEnabled && targetPicker.SelectedIndex == 0,
            "Saving the project cleared the current Hunting review.");
        Click(window, "Open target policy");
        await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Local reviewed drafts"));
        var reviewDialog = desktop.Windows.Single(candidate => candidate.Title == "Local reviewed drafts");
        var linkedPolicy = window.Session.RequireProject().DenyDrafts.Single().PolicyId;
        Require(window.ActiveView is PoliciesView && Status(reviewDialog, $"Policy ID · {linkedPolicy}") &&
            Status(reviewDialog, "Reviewed against current policy") && Status(reviewDialog, "record evidence"),
            "The saved draft did not link to the correct target and freshness details.");
        Click(reviewDialog, "Close");
        await WaitFor(() => !reviewDialog.IsVisible);
        await ExerciseReviewedMediaProposal(desktop, window, pickers, root, path);
        window.SelectView(2);
        Click(window, "Discovery preset");

        window.SelectView(0);
        await Idle();
        var groups = window.GetVisualDescendants().OfType<ListBox>()
            .Single(box => AutomationProperties.GetName(box) == "Groups on the active platform");
        groups.SelectedIndex = 0;
        Click(window, "Try practice CSV");
        var csv = desktop.Windows.OfType<CsvWindow>().Single();
        Require(Status(csv, "1 ready · 1 duplicate · 1 invalid") &&
            !csv.GetVisualDescendants().OfType<Expander>().Single().IsExpanded,
            "The practice CSV did not open directly into a preview with the mapping folded.");
        Click(csv, "Select ready rows");
        Click(csv, "Apply selected");
        await WaitFor(() => !csv.IsVisible && window.Session.IsDirty && Status(window, "CSV results for"));
        Click(window, "_Save");
        var saved = new ProjectStore(path).Load().Project;
        Require(saved.Inventory.Length == 2 &&
            saved.Groups.Single(group => group.Platform == Platform.Windows).MemberIds.Length == 2 &&
            saved.Groups.Single(group => group.Platform == Platform.MacOS).MemberIds.Length == 1,
            "The practice import was not persisted to the selected platform group only.");

        Click(window, "_Close project");
        await Idle();
        var late = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var latePath = Path.Combine(root, "late-sample.dcproject");
        pickers.NewProjectSelection = () => late.Task;
        Click(window, "Try the offline sample");
        pickers.OpenPath = path;
        window.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => AutomationProperties.GetName(box) == "Active platform").SelectedIndex = -1;
        Click(window, "_Open project");
        Require(window.Session.Current?.Id == saved.Id && window.ActivePlatform == Platform.Windows,
            "The sample did not reopen into its Windows practice workflow.");
        late.SetResult(latePath);
        await WaitFor(() => Status(window, "Project changed. Start the sample again."));
        Require(window.Session.Current?.Id == saved.Id && !File.Exists(latePath),
            "A late sample destination replaced an already-open project.");
        Click(window, "_Close project");
        window.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => AutomationProperties.GetName(box) == "Active platform").SelectedIndex = -1;
        Console.WriteLine("UI_FIXTURE_OK OfflineSampleProject");
    }

    private static async Task ExerciseFirstRun(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window,
        ScriptedPicker pickers, string root)
    {
        window.SelectView(0);
        await Idle();
        var path = Path.Combine(root, "first-run.dcproject");
        var pickerRequests = 0;
        pickers.NewProjectSelection = () =>
        {
            pickerRequests++;
            return Task.FromResult<string?>(path);
        };
        Require(VisibleText(window, "Get started") && Action("Try the offline sample").IsEnabled,
            "The first screen does not guide project setup.");
        var originalWidth = window.Width;
        var originalHeight = window.Height;
        window.Width = 820;
        window.Height = 560;
        window.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        await Idle();
        foreach (var label in new[] { "Try the offline sample", "_New project", "_Open project" })
        {
            var action = window.GetVisualDescendants().OfType<Button>()
                .Single(button => button.IsEffectivelyVisible && Equals(button.Content, label));
            var point = action.TranslatePoint(default, window);
            Require(point is { X: >= 0, Y: >= 0 } && action.Bounds is { Width: > 0, Height: > 0 } &&
                point.Value.X + action.Bounds.Width <= window.Bounds.Width &&
                point.Value.Y + action.Bounds.Height <= window.Bounds.Height,
                "A welcome action was clipped at the minimum window size.");
        }
        window.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Default;
        window.Width = originalWidth;
        window.Height = originalHeight;
        await Idle();

        Require(!window.GetVisualDescendants().OfType<Button>().Any(button =>
            button.IsEffectivelyVisible && Equals(button.Content, "_Close project")),
            "Project editing actions were visible on the welcome screen.");
        Click(window, "_New project");
        var dialog = Dialog("New local project");
        var name = dialog.GetVisualDescendants().OfType<TextBox>().Single();
        var saveLocation = dialog.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, "Choose save location"));
        Require(name.IsFocused && AutomationProperties.GetName(name) == "Project name" && saveLocation.IsDefault,
            "The project name field has no initial focus or the dialog has no default action.");
        name.Text = "   ";
        saveLocation.Focus();
        Click(dialog, "Choose save location");
        Require(dialog.IsVisible && pickerRequests == 0 && name.IsFocused &&
            VisibleText(dialog, "Enter a project name.") &&
            AutomationProperties.GetHelpText(name) == "Enter a project name.",
            "A blank name closed the dialog, requested a picker, or failed to show inline recovery.");
        name.Text = "First workspace";
        await WaitFor(() => !VisibleText(dialog, "Enter a project name."));
        Click(dialog, "Choose save location");
        await WaitFor(() => window.Session.Path == path);
        await Idle();
        Require(pickerRequests == 1 && window.ActivePlatform is null && !Action("_Add group").IsEnabled &&
            Action("_Add device").IsEnabled && Status(window, "Choose Windows or macOS in Active platform") &&
            Status(window, "Created first-run.dcproject."), "Creating a project did not guide explicit platform selection.");

        window.SelectPlatform(Platform.Windows);
        Require(Status(window, "No groups for Windows yet.") && Status(window, "The shared inventory is empty.") &&
            !Action("Import _CSV").IsEnabled, "Empty groups or inventory has no actionable guidance.");
        var groupSearch = Search("Search inventory groups");
        groupSearch.Text = "some other group";
        await Idle();
        Require(Status(window, "No groups for Windows yet.") && !VisibleText(window, "No groups match your search."),
            "A search in empty groups displayed a no-match state.");
        Click(window, "_Add group");
        dialog = Dialog("Add group");
        dialog.GetVisualDescendants().OfType<TextBox>().Single().Text = "First group";
        Click(dialog, "Add group");
        await WaitFor(() => Status(window, "Added “First group”."));
        var groups = List("Groups on the active platform");
        Require(string.IsNullOrEmpty(groupSearch.Text) && groups.SelectedItem is PeripheralGroup { Name: "First group" } &&
            Action("Import _CSV").IsEnabled && Action("_Save").IsEnabled &&
            Status(window, "Select Add device or Import CSV."), "An active filter hid the new group or its next action.");

        var deviceSearch = Search("Search name, VID:PID, or serial");
        deviceSearch.Text = "nonexistent";
        await Idle();
        Require(Status(window, "The shared inventory is empty.") && !VisibleText(window, "No devices match your search."),
            "A search in empty inventory displayed a no-match state.");
        deviceSearch.Clear();
        Click(window, "_Add device");
        dialog = Dialog("Add inventory device");
        var deviceFields = dialog.GetVisualDescendants().OfType<TextBox>().ToArray();
        deviceFields[0].Text = "First device";
        deviceFields[1].Text = "1234";
        deviceFields[2].Text = "5678";
        Click(dialog, "Apply");
        await WaitFor(() => Action("Add to group").IsEnabled);

        groupSearch.Text = "nonexistent";
        deviceSearch.Text = "nonexistent";
        await WaitFor(() => Status(window, "No groups match your search.") && Status(window, "No devices match your search."));
        groupSearch.Clear();
        deviceSearch.Clear();
        await WaitFor(() => Status(window, "Select a group to manage its devices or import a CSV.") &&
            Status(window, "Select a device to view its group memberships."));
        Require(!Action("Add to group").IsEnabled && !Action("Import _CSV").IsEnabled,
            "Group or membership actions were enabled without a selection.");
        groups.SelectedIndex = 0;
        Require(Status(window, "Select a device to add it to or remove it from the selected group."),
            "The selected group did not guide device selection.");
        List("Shared inventory").SelectedIndex = 0;
        Click(window, "Add to group");
        Require(Status(window, "Memberships · First group (Windows)"), "The selected device did not show its new membership.");

        Click(window, "_Save");
        await WaitFor(() => !window.Session.IsDirty && Status(window, "Saved first-run.dcproject"));
        Require(new ProjectStore(path).Load().Project.Groups.Single().MemberIds.Length == 1,
            "The group and its device membership were not saved.");
        var status = window.GetVisualDescendants().OfType<SelectableTextBlock>().Single(block => block.Text == window.StatusText);
        status.SelectAll();
        Require(status.CanCopy && status.SelectedText == window.StatusText &&
            AutomationProperties.GetLiveSetting(status) == AutomationLiveSetting.Polite,
            "The project status is not available to copy or announce.");
        Click(window, "_Close project");
        await WaitFor(() => VisibleText(window, "Get started"));
        window.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => AutomationProperties.GetName(box) == "Active platform").SelectedIndex = -1;
        Console.WriteLine("UI_FIXTURE_OK FirstRunGroups");

        Window Dialog(string title) => desktop.Windows.Single(dialog => dialog.Owner == window && dialog.Title == title);
        Button Action(string label) => window.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, label));
        TextBox Search(string label) => window.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == label);
        ListBox List(string label) => window.GetVisualDescendants().OfType<ListBox>()
            .Single(list => AutomationProperties.GetName(list) == label);
        static bool VisibleText(Window owner, string text) => owner.GetVisualDescendants().OfType<TextBlock>()
            .Any(block => block.IsEffectivelyVisible && Equals(block.Text, text));
    }

    private static async Task ExerciseProjectCreate(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window,
        ScriptedPicker pickers, string root)
    {
        var source = Path.Combine(root, "create-source.dcproject");
        var target = Path.Combine(root, "create-target.dcproject");
        new ProjectStore(source).Create(Project.Create("Create source"));
        pickers.OpenPath = source;
        Click(window, "_Open project");
        await WaitFor(() => window.Session.Path == source);

        var pending = await StartNew();
        var edited = Edit("Edit while the save picker is pending");
        pending.SetResult(target);
        await ExpectFreshDiscard();
        Click(Confirmation()!, "Cancel");
        await Idle();
        RequireRetained(edited, "Declining discard lost an intervening edit or created the file.");

        pending = await StartNew(approveDiscard: true);
        var laterEdit = Edit("Edit after initial discard approval");
        pending.SetResult(target);
        await ExpectFreshDiscard();
        Click(Confirmation()!, "Cancel");
        await Idle();
        RequireRetained(laterEdit, "Declining fresh discard lost a later edit or created the file.");

        pending = await StartNew(approveDiscard: true);
        pending.SetResult(null);
        await Idle();
        RequireRetained(laterEdit, "Canceling the picker lost existing edits.");

        pending = await StartNew(approveDiscard: true);
        Click(window, "_Save");
        await WaitFor(() => !window.Session.IsDirty && Status(window, "Saved create-source.dcproject"));
        Require(new ProjectStore(source).Load().Project.Groups.Length == 2, "Save lost edits during New.");
        var saved = window.Session.Current;
        var savedBytes = File.ReadAllBytes(source);
        pending.SetResult(source);
        await WaitFor(() => window.StatusText?.StartsWith("Saved ", StringComparison.Ordinal) == false);
        Require(ReferenceEquals(saved, window.Session.Current) && window.Session.Path == source &&
            !window.Session.IsDirty && savedBytes.SequenceEqual(File.ReadAllBytes(source)) && !File.Exists(target),
            "A failed create changed the saved session.");

        pending = await StartNew();
        Click(window, "_Close project");
        Click(window, "_Open project");
        await WaitFor(() => window.Session.Path == source);
        var reopened = window.Session.Current;
        pending.SetResult(target);
        await WaitFor(() => Status(window, "Project changed. Start the new project again.") || File.Exists(target));
        Require(ReferenceEquals(reopened, window.Session.Current) && NoDestination(),
            "A stale picker created a file or replaced a reopened project session.");

        pending = await StartNew();
        Edit("Edit approved after the picker");
        pending.SetResult(target);
        await ExpectFreshDiscard();
        Click(Confirmation()!, "Discard changes");
        await WaitFor(() => Status(window, "Created create-target.dcproject"));
        Require(window.Session.Path == target && !window.Session.IsDirty &&
            new ProjectStore(target).Load().Project.Name == "New fixture project",
            "Confirming fresh discard did not create the requested project.");

        var original = Edit("Edit before New");
        Click(window, "_New project");
        Click(Confirmation()!, "Cancel");
        await Idle();
        Require(ReferenceEquals(original, window.Session.Current) && NameDialog() is null,
            "Declining the initial discard opened the name dialog or replaced the project.");

        Click(window, "_New project");
        Click(Confirmation()!, "Discard changes");
        await WaitFor(() => NameDialog() is not null);
        Click(NameDialog()!, "Cancel");
        await Idle();
        Require(ReferenceEquals(original, window.Session.Current) && window.Session.IsDirty,
            "Canceling the name dialog lost the approved edits.");

        var ordinary = Path.Combine(root, "create-ordinary.dcproject");
        pending = await StartNew(approveDiscard: true);
        pending.SetResult(ordinary);
        await WaitFor(() => Confirmation() is not null || Status(window, "Created create-ordinary.dcproject"));
        Require(Confirmation() is null && window.Session.Path == ordinary && File.Exists(ordinary),
            "Ordinary New failed or asked twice about unchanged edits.");
        Console.WriteLine("UI_FIXTURE_OK ProjectCreateContext");

        Window? Confirmation() => desktop.Windows.SingleOrDefault(dialog => dialog.Title == "Unsaved project");
        Window? NameDialog() => desktop.Windows.SingleOrDefault(dialog => dialog.Title == "New local project");
        bool NoDestination() => !File.Exists(target) && !File.Exists(target + ".lock");
        static async Task Idle() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

        Project Edit(string name)
        {
            window.Session.AddGroup(Platform.Windows, name);
            window.RefreshContext();
            return window.Session.RequireProject();
        }

        async Task ExpectFreshDiscard()
        {
            await WaitFor(() => Confirmation() is not null || File.Exists(target));
            Require(Confirmation() is not null && NoDestination(),
                "New created the destination while a later edit still needed discard approval.");
        }

        void RequireRetained(Project expected, string message) =>
            Require(Confirmation() is null && ReferenceEquals(expected, window.Session.Current) &&
                window.Session.IsDirty && NoDestination(), message);

        async Task<TaskCompletionSource<string?>> StartNew(bool approveDiscard = false)
        {
            var selection = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pickerRequested = false;
            pickers.NewProjectSelection = () =>
            {
                pickerRequested = true;
                return selection.Task;
            };
            Click(window, "_New project");
            if (approveDiscard)
                Click(Confirmation()!, "Discard changes");
            await WaitFor(() => NameDialog() is not null);
            var dialog = NameDialog()!;
            dialog.GetVisualDescendants().OfType<TextBox>().Single().Text = "New fixture project";
            Click(dialog, "Choose save location");
            await WaitFor(() => pickerRequested);
            return selection;
        }
    }

    private static async Task ExerciseClose(IClassicDesktopStyleApplicationLifetime desktop, MainWindow fixtureWindow,
        string root, bool closeWindow)
    {
        var window = closeWindow ? new MainWindow() : fixtureWindow;
        if (closeWindow)
            window.Show();
        var path = Path.Combine(root, closeWindow ? "window-close.dcproject" : "project-close.dcproject");
        window.Session.Create(path, "Close fixture");
        Edit("Before confirmation");
        if (!closeWindow)
            window.SelectView(2);
        var view = window.ActiveView;
        RequestClose();
        var first = Confirmation();
        Edit("During confirmation");
        var edited = window.Session.RequireProject();
        Click(first, "Discard changes");
        await Idle();
        Require(window.IsVisible && ReferenceEquals(edited, window.Session.Current) && Prompts().Length == 1,
            "The first discard approval discarded a pending edit without fresh consent.");
        Click(Confirmation(), "Cancel");
        await Idle();
        Require(window.IsVisible && ReferenceEquals(edited, window.Session.Current) && window.Session.IsDirty &&
            ReferenceEquals(view, window.ActiveView), "Declining fresh consent lost the project, edit, or workspace.");

        RequestClose();
        var pending = Confirmation();
        window.Session.Open(path);
        Edit("After reopening the same path");
        var reopened = window.Session.RequireProject();
        Click(pending, "Discard changes");
        await Idle();
        Require(window.IsVisible && ReferenceEquals(reopened, window.Session.Current) && Prompts().Length == 0,
            "Discard approval from a previous open instance closed the replacement session.");

        RequestClose();
        if (closeWindow)
        {
            RequestClose();
            Require(Prompts().Length == 1, "Repeated window close opened multiple discard prompts.");
            window.Session.Save();
            RequestClose();
            Require(window.IsVisible && Prompts().Length == 1, "Repeated window close bypassed the pending prompt after Save.");
            Click(Confirmation(), "Cancel");
            await Idle();
            Require(window.IsVisible && Prompts().Length == 0, "Cancel did not keep the window after Save.");
            Edit("After saving");
            RequestClose();
        }
        Edit("During the final confirmation");
        Click(Confirmation(), "Discard changes");
        await Idle();
        Click(Confirmation(), "Discard changes");
        await WaitFor(() => closeWindow ? !window.IsVisible : window.Session.Current is null);
        if (!closeWindow)
            Require(window.GetVisualDescendants().OfType<Button>().Any(button => button.IsEffectivelyVisible &&
                Equals(button.Content, "Try the offline sample")), "Closing a project did not return to Get started.");
        Console.WriteLine($"UI_FIXTURE_OK {(closeWindow ? "WindowCloseContext" : "ProjectCloseContext")}");

        Window[] Prompts() => desktop.Windows.Where(dialog => dialog.Owner == window && dialog.Title == "Unsaved project").ToArray();
        Window Confirmation() => Prompts().Single();
        void RequestClose()
        {
            if (closeWindow)
                window.Close();
            else
                Click(window, "_Close project");
        }

        void Edit(string name)
        {
            window.Session.AddGroup(Platform.Windows, name);
            window.RefreshContext();
        }
    }

    private static async Task ExerciseGroupEditor(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window,
        string root, bool group)
    {
        var path = Path.Combine(root, group ? "group-editor.dcproject" : "device-editor.dcproject");
        window.Session.Create(path, "Editor fixture");
        window.SelectView(0);
        window.SelectPlatform(Platform.Windows);
        window.RefreshContext();
        var add = group ? "_Add group" : "_Add device";
        var title = group ? "Add group" : "Add inventory device";

        var stale = StartEditor(add, title);
        window.Session.Open(path);
        window.RefreshContext();
        var reopened = window.Session.RequireProject();
        await Apply(stale, "Stale");
        Require(ReferenceEquals(reopened, window.Session.Current) && !window.Session.IsDirty,
            $"{title} modified a replacement open instance.");

        var platformChanged = StartEditor(add, title);
        window.SelectPlatform(Platform.MacOS);
        await Apply(platformChanged, "Platform changed");
        if (group)
            Require(ReferenceEquals(reopened, window.Session.Current) && !window.Session.IsDirty,
                "Add group used a platform that was no longer active.");

        await Apply(StartEditor(add, title), "Normal add");
        await Apply(StartEditor(group ? "_Rename" : "_Edit device", group ? "Rename group" : "Edit inventory device"),
            "Normal edit");
        var project = window.Session.RequireProject();
        Require(group
                ? project.Groups.Single() is { Name: "Normal edit", Platform: Platform.MacOS }
                : project.Inventory.Length == 2 && project.Inventory.Any(device => device.Name == "Normal edit"),
            "A normal add/edit did not apply in the current context.");
        Console.WriteLine($"UI_FIXTURE_OK {(group ? "GroupEditorContext" : "DeviceEditorContext")}");

        Window StartEditor(string button, string dialogTitle)
        {
            Click(window, button);
            return desktop.Windows.Single(dialog => dialog.Owner == window && dialog.Title == dialogTitle);
        }

        async Task Apply(Window dialog, string name)
        {
            var fields = dialog.GetVisualDescendants().OfType<TextBox>().ToArray();
            fields[0].Text = name;
            if (!group)
            {
                fields[1].Text = "1234";
                fields[2].Text = "5678";
                if (name != "Normal edit")
                    fields[3].Text = name;
            }
            Click(dialog, group ? dialog.Title! : "Apply");
            await Idle();
        }
    }

    private static async Task Idle() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    private static async Task ExerciseGroupsCsvRoundTrip(IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window, ScriptedPicker pickers, string root)
    {
        var projectPath = Path.Combine(root, "groups-csv.dcproject");
        var csvPath = Path.Combine(root, "groups-csv.csv");
        const string inventoryCsv = """"
            asset_serial,product_code,asset_label,vendor_code
            WIN-01,00a1,Windows reader,12ab
            WIN-01,00a1,Duplicate reader,12ab
            BAD-01,00a2,Invalid reader,invalid
            "'-M""AC", 00a3 ,"Mác, ""reader""",12ab
            SKIP-01,00a4,Unselected reader,12ab
            """";
        File.WriteAllText(csvPath, inventoryCsv, System.Text.Encoding.Unicode);
        var markedPath = Path.Combine(root, "groups-hunting.csv");
        File.WriteAllText(markedPath, """
            asset_serial,product_code," asset_label ",vendor_code," devicecontrolhuntingsource "
            WIN-01,00a1,Windows reader,12ab,Hunting
            WIN-01,00a1,Duplicate reader,12ab,Hunting
            '-ABC,00a2,Escaped serial,12ab,
            MAC-01,00a3,Mac reader,12ab,Hunting
            SKIP-01,00a4,Unselected reader,12ab,Hunting
            """);
        var existing = new Peripheral(Guid.Parse("66666666-6666-4666-8666-666666666666"),
            "Existing device", "1234", "5678", "KEEP-01");
        var windowsGroup = new PeripheralGroup(Guid.Parse(FirstId), "Windows destination", Platform.Windows, [existing.Id]);
        var macGroup = new PeripheralGroup(Guid.Parse(SecondId), "Mac destination", Platform.MacOS, []);
        var unrelated = new PeripheralGroup(Guid.Parse("55555555-5555-4555-8555-555555555555"),
            "Unrelated group", Platform.Windows, [existing.Id]);
        var setup = new ProjectSession();
        setup.Create(projectPath, "Groups CSV fixture");
        setup.Update(setup.RequireProject() with { Inventory = [existing], Groups = [windowsGroup, macGroup, unrelated] });
        var policies = new OfflinePolicies(setup);
        var windowsPolicy = policies.Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair,
            "Existing Windows policy", WindowsGroups, WindowsRules);
        var macProfile = MacMobileConfig.Create(MacPolicy.Import(MacJson), "example.synthetic.csv", "Existing macOS policy");
        var macPolicy = policies.Import(Platform.MacOS, PolicyFileFormat.MacMobileConfig,
            "Existing macOS policy", macProfile.Export(), null);
        setup.Save();
        var original = setup.RequireProject();
        var originalBytes = File.ReadAllBytes(projectPath);

        Click(window, "_Close project");
        await WaitFor(() => Status(window, "Project closed."));
        await Open();
        List("Workspace navigation").SelectedItem = "Groups";
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        SelectGroup("Windows", windowsGroup);
        var markedDialog = await Preview("Windows", windowsGroup, "3 ready · 1 duplicate · 1 invalid", markedPath);
        Require(Status(markedDialog, "Hunting marker detected") &&
            Status(markedDialog, "The serial may have changed during spreadsheet export") &&
            Row(markedDialog, "Line 2 · Ready · Device: Windows reader · 12AB:00A1 · WIN-01").IsEnabled,
            "Marked Windows CSV did not preserve the valid row or reject the escaped serial.");
        Row(markedDialog, "Line 2 · Ready").IsChecked = true;
        var markedOrigin = Origin(markedDialog);
        markedOrigin.SelectedItem = "Independent inventory";
        Require(!ApplyButton(markedDialog).IsEnabled, "Changing origin left a selection ready to apply.");
        Click(markedDialog, "Preview rows");
        await WaitFor(() => Status(markedDialog, "The serial may have changed during spreadsheet export"));
        Require(Status(markedDialog, "3 ready · 1 duplicate · 1 invalid") &&
            Status(markedDialog, "The serial may have changed during spreadsheet export"),
            "The independent choice bypassed the marked Windows serial guard.");
        await Cancel(markedDialog);

        foreach (var (extraHeaders, marked, duplicate) in new[]
        {
            ("unused,unused", false, "unused"),
            ("unused,unused", true, "unused"),
            ("unused,\" UNUSED \"", false, "UNUSED")
        })
        {
            var markerHeader = marked ? ",DeviceControlHuntingSource" : "";
            var markerValue = marked ? ",Hunting" : "";
            var duplicatePath = Path.Combine(root, "groups-duplicate-headers.csv");
            File.WriteAllText(duplicatePath,
                $"asset_serial,product_code,asset_label,vendor_code,{extraHeaders}{markerHeader}\n" +
                $"\nWIN-01,00a1,Windows reader,12ab,extra,extra{markerValue}\n");
            pickers.OpenPath = duplicatePath;
            Click(window, "Import _CSV");
            var duplicateDialog = await MapHeaders("Windows", windowsGroup);
            Click(duplicateDialog, "Preview rows");
            await AssertDuplicateRejected();
            Origin(duplicateDialog).SelectedItem = "Independent inventory";
            Click(duplicateDialog, "Preview rows");
            if (marked)
                await AssertDuplicateRejected();
            else
            {
                Require(Status(duplicateDialog, "1 ready · 0 duplicate · 0 invalid"),
                    "Unmarked independent inventory rejected unmapped duplicate headers.");
                await WaitFor(() => duplicateDialog.GetVisualDescendants().OfType<CheckBox>().Any());
                Row(duplicateDialog, "Line 3 · Ready · Device: Windows reader").IsChecked = true;
                Require(ApplyButton(duplicateDialog).IsEnabled, "The independent row could not be selected for Apply.");
            }
            await Cancel(duplicateDialog);

            async Task AssertDuplicateRejected()
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Require(Status(duplicateDialog, $"Duplicate CSV header '{duplicate}'") &&
                    duplicateDialog.GetVisualDescendants().OfType<ListBox>().Single().ItemCount == 0 &&
                    !ApplyButton(duplicateDialog).IsEnabled,
                    "Ambiguous provenance headers did not block preview and Apply.");
            }
        }
        Console.WriteLine("UI_FIXTURE_OK GroupsCsvDuplicateHeaders");

        SelectGroup("macOS", macGroup);
        markedDialog = await Preview("macOS", macGroup, "0 ready · 0 duplicate · 5 invalid", markedPath);
        Require(Status(markedDialog, "require macOS field validation"), "Marked macOS CSV was not gated.");
        Origin(markedDialog).SelectedItem = "Independent inventory";
        Click(markedDialog, "Preview rows");
        Require(Status(markedDialog, "0 ready · 0 duplicate · 5 invalid") && !ApplyButton(markedDialog).IsEnabled,
            "The independent choice bypassed the marked macOS gate.");
        await Cancel(markedDialog);
        Console.WriteLine("UI_FIXTURE_OK GroupsCsvHuntingProvenance");

        SelectGroup("Windows", windowsGroup);
        await ExerciseBulkSelection();
        var copyPath = Path.Combine(root, "groups-csv-copy.dcproject");
        File.Copy(projectPath, copyPath);
        var pendingCsv = pickers.HoldNextOpen();
        Click(window, "Import _CSV");
        await Open(copyPath);
        var copy = window.Session.RequireProject();
        Require(copy.Id == original.Id && copy.Groups.Any(group => group.Id == windowsGroup.Id),
            "The replacement project must share the CSV destination IDs.");
        pendingCsv.SetResult(csvPath);
        const string contextChanged = "Project or platform changed. Start the CSV import again.";
        await WaitFor(() => Status(window, contextChanged) || desktop.Windows.OfType<CsvWindow>().Any());
        Require(!desktop.Windows.OfType<CsvWindow>().Any(), "A late CSV picker opened a dialog for the replacement project.");
        Require(ReferenceEquals(copy, window.Session.Current) && !window.Session.IsDirty &&
            originalBytes.SequenceEqual(File.ReadAllBytes(copyPath)), "The late CSV picker changed the replacement project.");

        SelectGroup("Windows", windowsGroup);
        var pendingProject = pickers.HoldNextOpen();
        Click(window, "_Open project");
        var staleDialog = await Preview("Windows", windowsGroup, "2 ready · 1 duplicate · 2 invalid");
        Row(staleDialog, "Line 2 · Ready").IsChecked = true;
        pendingProject.SetResult(projectPath);
        await WaitFor(() => Status(window, "Opened groups-csv.dcproject"));
        var replacement = window.Session.RequireProject();
        Click(staleDialog, "Apply selected");
        Require(staleDialog.IsVisible && Status(staleDialog, contextChanged),
            "Apply did not report that the import context had changed.");
        Require(ReferenceEquals(replacement, window.Session.Current) && !window.Session.IsDirty &&
            originalBytes.SequenceEqual(File.ReadAllBytes(projectPath)), "Stale CSV Apply changed the replacement project.");
        Click(staleDialog, "Preview rows");
        Require(Status(staleDialog, contextChanged) &&
            !staleDialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Apply selected")).IsEnabled,
            "The stale CSV dialog allowed a fresh preview against the replacement project.");
        Click(staleDialog, "Cancel");
        await WaitFor(() => !staleDialog.IsVisible);
        Console.WriteLine("UI_FIXTURE_OK GroupsCsvContext");

        SelectGroup("Windows", windowsGroup);
        pendingCsv = pickers.HoldNextOpen();
        Click(window, "Import _CSV");
        SelectGroup("Windows", unrelated);
        Click(window, "_Rename");
        var renameDialog = desktop.Windows.Single(dialog => dialog.Title == "Rename group");
        const string editedUnrelatedName = "Edited unrelated group";
        renameDialog.GetVisualDescendants().OfType<TextBox>().Single().Text = editedUnrelatedName;
        Click(renameDialog, "Rename group");
        await WaitFor(() => Status(window, "Group updated."));
        Click(window, "_Save");
        await WaitFor(() => Status(window, "Saved groups-csv.dcproject"));
        var editedBytes = File.ReadAllBytes(projectPath);

        pendingCsv.SetResult(csvPath);
        const string windowsSummary = "2 ready · 1 duplicate · 2 invalid";
        var dialog = await MapPreview("Windows", windowsGroup, windowsSummary);
        Row(dialog, "Line 2 · Ready · Device: Windows reader · 12AB:00A1 · WIN-01").IsChecked = true;
        Require(Row(dialog, "Line 3 · Duplicate").IsEnabled &&
            Status(dialog, "Reuses line 2"), "The CSV preview did not identify the earlier duplicate row.");

        var beforeRename = window.Session.RequireProject();
        var currentDestination = beforeRename.Groups.Single(group => group.Id == windowsGroup.Id);
        const string editedDestinationName = "Renamed Windows destination";
        window.Session.Update(beforeRename with
        {
            Groups = beforeRename.Groups.Replace(currentDestination, currentDestination with { Name = editedDestinationName })
        });
        var afterRename = window.Session.RequireProject();
        Click(dialog, "Apply selected");
        Require(dialog.IsVisible && Status(dialog, "The project changed. Generate a new import preview.") &&
            ReferenceEquals(afterRename, window.Session.Current),
            "A same-session edit after preview did not reject stale Apply without changing the project.");
        Click(dialog, "Preview rows");
        Require(Status(dialog, windowsSummary) && Status(dialog, $"Destination · Windows / {editedDestinationName}"),
            "A fresh preview did not use the current destination.");
        await ShowRow(dialog, 0);
        Row(dialog, "Line 2 · Ready").IsChecked = true;
        await Apply(dialog, $"CSV results for {editedDestinationName} · 1 new device · 1 membership added · 0 unchanged rows.");
        Console.WriteLine("UI_FIXTURE_OK GroupsCsvSameSessionEdits");

        SelectGroup("macOS", macGroup);
        dialog = await Preview("macOS", macGroup, "0 ready · 0 duplicate · 5 invalid");
        Require(Status(dialog, "require macOS field validation"), "Unclassified macOS CSV was not gated.");
        Origin(dialog).SelectedItem = "Independent inventory";
        Click(dialog, "Preview rows");
        Require(Status(dialog, "2 ready · 2 duplicate · 1 invalid"), "Explicit independent macOS CSV did not preview.");
        await ShowRow(dialog, 0);
        Require(Status(dialog, "Reuses existing inventory"), "The second preview did not identify existing inventory.");
        Row(dialog, "Line 2 · Duplicate · Device: Windows reader · 12AB:00A1 · WIN-01").IsChecked = true;
        await ShowRow(dialog, 3);
        Row(dialog, "Line 5 · Ready · Device: Mác, \"reader\" · 12AB:00A3 · '-M\"AC").IsChecked = true;
        await Apply(dialog, "CSV results for Mac destination · 1 new device · 2 memberships added · 0 unchanged rows.");
        Require(Status(window, "Unsaved changes") && editedBytes.SequenceEqual(File.ReadAllBytes(projectPath)),
            "Applying selected rows did not leave the file unchanged until Save.");

        Click(window, "_Save");
        await WaitFor(() => Status(window, "Saved groups-csv.dcproject"));
        Click(window, "_Close project");
        await WaitFor(() => Status(window, "Project closed."));
        await Open();

        SelectGroup("macOS", macGroup);
        var inventory = List("Shared inventory");
        Require(inventory.Items.Cast<Peripheral>().Select(device => device.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(new[] { "Existing device", "Mác, \"reader\"", "Windows reader" }),
            "Reopened inventory lost the existing device or included an invalid, duplicate, or unselected row.");
        var win = inventory.Items.Cast<Peripheral>().Single(device => device.Name == "Windows reader");
        var mac = inventory.Items.Cast<Peripheral>().Single(device => device.Name == "Mác, \"reader\"");
        Require(mac.SerialNumber == "'-M\"AC", "The decoded independent CSV serial changed during import.");
        inventory.SelectedItem = win;
        Require(Status(window, $"Memberships · {editedDestinationName} (Windows), Mac destination (macOS)"),
            "The reopened Groups view did not show both memberships for the shared device.");
        inventory.SelectedItem = mac;
        Require(Status(window, "Memberships · Mac destination (macOS)"),
            "The reopened Groups view did not show the macOS device membership.");

        var reopened = window.Session.RequireProject();
        var reopenedUnrelated = reopened.Groups.Single(group => group.Id == unrelated.Id);
        Require(reopened.Id == original.Id && reopened.Name == original.Name && reopened.Inventory.Contains(existing) &&
            reopened.Groups.Length == 3 && reopenedUnrelated.Name == editedUnrelatedName &&
            reopenedUnrelated.Platform == unrelated.Platform && reopenedUnrelated.MemberIds.SequenceEqual(unrelated.MemberIds),
            "CSV import changed unrelated project data.");
        Require(reopened.Groups.Single(group => group.Id == windowsGroup.Id).MemberIds.SequenceEqual(new[] { existing.Id, win.Id }) &&
            reopened.Groups.Single(group => group.Id == macGroup.Id).MemberIds.SequenceEqual(new[] { win.Id, mac.Id }),
            "The saved groups did not retain exactly the expected members.");
        Require(reopened.Policies.SequenceEqual(new[] { windowsPolicy, macPolicy }),
            "CSV import changed the existing Windows XML or macOS profile, including their rule references.");
        Console.WriteLine("UI_FIXTURE_OK GroupsCsvRoundTrip");
        SelectGroup("Windows", windowsGroup);
        var duplicateCsv = Path.Combine(root, "existing-group-device.csv");
        File.WriteAllText(duplicateCsv,
            "asset_serial,product_code,asset_label,vendor_code\nWIN-01,00a1,Windows reader,12ab\n");
        var beforeDuplicate = window.Session.RequireProject();
        var beforeDuplicateBytes = File.ReadAllBytes(projectPath);
        pickers.OpenPath = duplicateCsv;
        Click(window, "Import _CSV");
        dialog = await MapHeaders("Windows", reopened.Groups.Single(group => group.Id == windowsGroup.Id));
        Click(dialog, "Preview rows");
        Require(Status(dialog, "0 ready · 1 duplicate · 0 invalid"), "The existing group member was not a duplicate.");
        await ShowRow(dialog, 0);
        Row(dialog, "Line 2 · Duplicate").IsChecked = true;
        await Apply(dialog, $"CSV results for {editedDestinationName} · 0 new devices · 0 memberships added · 1 unchanged row.");
        Require(ReferenceEquals(beforeDuplicate, window.Session.Current) && !window.Session.IsDirty &&
            beforeDuplicateBytes.SequenceEqual(File.ReadAllBytes(projectPath)),
            "Applying an existing group member changed the project.");
        Console.WriteLine("UI_FIXTURE_OK GroupsCsvUnchangedSelection");
        await ExerciseSuggestedMapping();

        async Task ExerciseSuggestedMapping()
        {
            var path = Path.Combine(root, "suggested-columns.csv");
            var projectBefore = window.Session.RequireProject();
            var standard = await OpenImport("Product ID,serial number, Device Name ,Vendor\n00a1,PILOT-01,Pilot drive,12ab");
            Require(Equals(Picker(standard, "Name (required)").SelectedItem, "Device Name") &&
                Equals(Picker(standard, "Vendor ID (required)").SelectedItem, "Vendor") &&
                Equals(Picker(standard, "Product ID (required)").SelectedItem, "Product ID") &&
                Equals(Picker(standard, "Serial number (optional)").SelectedItem, "serial number") &&
                Equals(Origin(standard).SelectedItem, "Unclassified") &&
                standard.GetVisualDescendants().OfType<ListBox>().Single().ItemCount == 0 &&
                !ApplyButton(standard).IsEnabled && Status(standard, "Review the column mappings"),
                "Standard headers did not suggest columns with the original labels and an explicit preview.");
            Click(standard, "Preview rows");
            Require(Status(standard, "1 ready · 0 duplicate · 0 invalid") && !ApplyButton(standard).IsEnabled,
                "Suggested columns did not preview the device with no automatic selection.");
            await Cancel(standard);

            var ambiguous = await OpenImport("Name,Vendor,Vendor ID,Product,Serial,SERIAL\nPilot drive,12ab,5678,00a1,PILOT-01,ALT-01");
            Require(Picker(ambiguous, "Vendor ID (required)").SelectedIndex == -1 &&
                Picker(ambiguous, "Serial number (optional)").SelectedIndex == 0 &&
                Status(ambiguous, "Map the name, vendor ID and product ID"),
                "More than one matching column was selected automatically.");
            await Cancel(ambiguous);

            var marked = await OpenImport("Name,Vendor,Product,Serial,DeviceControlHuntingSource\nPilot drive,12ab,00a1,PILOT-01,Hunting");
            Require(Picker(marked, "Name (required)").SelectedIndex == -1 &&
                Equals(Origin(marked).SelectedItem, "Unclassified") && Status(marked, "Hunting marker detected"),
                "A marked Hunting file received inventory column suggestions or changed origin.");
            await Cancel(marked);
            Require(ReferenceEquals(projectBefore, window.Session.Current) && !window.Session.IsDirty,
                "Suggesting or previewing columns changed the project.");
            Console.WriteLine("UI_FIXTURE_OK GroupsCsvSuggestedMapping");

            async Task<CsvWindow> OpenImport(string contents)
            {
                File.WriteAllText(path, contents);
                pickers.OpenPath = path;
                Click(window, "Import _CSV");
                await WaitFor(() => desktop.Windows.OfType<CsvWindow>().Any());
                return desktop.Windows.OfType<CsvWindow>().Single();
            }
        }

        ListBox List(string name) => window.GetVisualDescendants().OfType<ListBox>()
            .Single(list => Avalonia.Automation.AutomationProperties.GetName(list) == name);

        void SelectGroup(string platform, PeripheralGroup group)
        {
            window.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => Avalonia.Automation.AutomationProperties.GetName(box) == "Active platform")
                .SelectedItem = platform;
            var groups = List("Groups on the active platform");
            groups.SelectedItem = groups.Items.Cast<PeripheralGroup>().Single(item => item.Id == group.Id);
        }

        async Task Open(string? path = null)
        {
            path ??= projectPath;
            pickers.OpenPath = path;
            Click(window, "_Open project");
            await WaitFor(() => Status(window, $"Opened {Path.GetFileName(path)}"));
        }

        async Task<CsvWindow> Preview(string platform, PeripheralGroup group, string summary, string? path = null)
        {
            pickers.OpenPath = path ?? csvPath;
            Click(window, "Import _CSV");
            return await MapPreview(platform, group, summary);
        }

        async Task<CsvWindow> MapPreview(string platform, PeripheralGroup group, string summary)
        {
            var preview = await MapHeaders(platform, group);
            Click(preview, "Preview rows");
            Require(Status(preview, summary), $"Unexpected CSV preview for {platform}.");
            // A small viewport may realize only a few of the five rows at once.
            Require(preview.GetVisualDescendants().OfType<ListBox>().Single().ItemCount == 5 &&
                !ApplyButton(preview).IsEnabled, "Unexpected row count or selection before Apply.");
            for (var index = 4; index >= 0; index--)
            {
                var box = await ShowRow(preview, index);
                Require(box.IsChecked == false, "A preview row was preselected.");
                if (index == 2)
                    Require(!Row(preview, "Line 4 · Invalid").IsEffectivelyEnabled, "An invalid row could be selected.");
            }
            return preview;
        }

        static async Task<CheckBox> ShowRow(CsvWindow dialog, int index)
        {
            var list = dialog.GetVisualDescendants().OfType<ListBox>().Single();
            await WaitFor(() => list.GetRealizedContainers().Any());
            list.ScrollIntoView(index);
            await WaitFor(() => list.ContainerFromIndex(index) is not null);
            return list.ContainerFromIndex(index)!.GetVisualDescendants().OfType<CheckBox>().Single();
        }

        async Task<CsvWindow> MapHeaders(string platform, PeripheralGroup group)
        {
            CsvWindow? csv = null;
            await WaitFor(() => (csv = desktop.Windows.OfType<CsvWindow>().SingleOrDefault()) is not null);
            var preview = csv!;
            Require(Status(preview, $"Destination · {platform} / {group.Name}"), "CSV dialog opened for the wrong group.");
            Require(Equals(Origin(preview).SelectedItem, "Unclassified"), "CSV origin did not default to Unclassified.");
            Click(preview, "Preview rows");
            Require(Status(preview, "Map the name, vendor ID and product ID"), "Preview did not require header mapping.");
            Map("Name (required)", "asset_label");
            Map("Vendor ID (required)", "vendor_code");
            Map("Product ID (required)", "product_code");
            Map("Serial number (optional)", "asset_serial");
            return preview;

            void Map(string label, string header)
            {
                var picker = Picker(preview, label);
                picker.SelectedItem = picker.Items.Cast<string>().Single(item => item == header);
            }
        }

        async Task ExerciseBulkSelection()
        {
            const int rowCount = 1_200;
            var bulkPath = Path.Combine(root, "groups-csv-bulk.csv");
            File.WriteAllLines(bulkPath, new[] { "asset_serial,product_code,asset_label,vendor_code" }
                .Concat(Enumerable.Range(2, rowCount).Select(line => line switch
                {
                    2 => "BULK-2,00a1,Selected,12ab",
                    3 => "BULK-3,00a1,Unselected,12ab",
                    801 => "BULK-2,00a1,Duplicate reader,12ab",
                    802 => "BULK-802,00a1,Invalid reader,invalid",
                    _ => $"BULK-{line},00a1,Reader {line},12ab"
                })));
            pickers.OpenPath = bulkPath;
            Click(window, "Import _CSV");
            var bulk = await MapHeaders("Windows", windowsGroup);
            var name = Picker(bulk, "Name (required)");
            var vendor = Picker(bulk, "Vendor ID (required)");
            await WaitFor(() => bulk.FocusManager?.GetFocusedElement() == name);
            name.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
            Require(bulk.FocusManager?.GetFocusedElement() == vendor, "Tab order did not move from name to vendor ID.");
            Require(Status(bulk, "Serial number (optional)") && Status(bulk, "Leave Unclassified if the source is unknown."),
                "The mapping labels or source guidance are missing.");

            var projectBefore = window.Session.RequireProject();
            Click(bulk, "Preview rows");
            var list = bulk.GetVisualDescendants().OfType<ListBox>().Single();
            var selectReady = bulk.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Select ready rows"));
            var clear = bulk.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Clear selection"));
            await WaitFor(() => list.ContainerFromIndex(0) is not null);
            if (bulk.Screens.ScreenFromWindow(bulk) is { } screen)
            {
                var area = screen.WorkingArea.Size.ToSize(screen.Scaling);
                Require(bulk.Bounds.Width <= area.Width && bulk.Bounds.Height <= area.Height &&
                    list.Bounds.Height >= list.ContainerFromIndex(0)!.Bounds.Height,
                    "The CSV dialog exceeded the working area or clipped the entire first row.");
            }
            Require(AutomationProperties.GetName(list) == "CSV preview rows" && list.ItemCount == rowCount &&
                bulk.GetVisualDescendants().OfType<CheckBox>().Count() < rowCount &&
                Status(bulk, "1198 ready · 1 duplicate · 1 invalid") && Status(bulk, "0 rows selected") &&
                Status(bulk, "Select ready rows adds to your selection") &&
                selectReady.IsEnabled && !clear.IsEnabled && !ApplyButton(bulk).IsEnabled,
                "Bulk preview did not start with virtualized rows and an empty selection.");

            var first = Row(bulk, "Line 2 · Ready · Device: Selected ·");
            var second = Row(bulk, "Line 3 · Ready · Device: Unselected ·");
            var container = (ListBoxItem)list.ContainerFromIndex(1)!;
            Require(container.Focus(NavigationMethod.Tab), "The second CSV row could not receive focus.");
            container.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Space });
            Require(first.IsChecked == false && second.IsChecked == true && Status(bulk, "1 row selected") &&
                AutomationProperties.GetName(second)?.Contains("Device: Unselected", StringComparison.Ordinal) == true,
                "Space did not select exactly the focused device or changed its accessible name.");

            Click(bulk, "Select ready rows");
            Require(Status(bulk, "1198 rows selected") && Row(bulk, "Line 2 · Ready").IsChecked == true &&
                clear.IsEnabled && ApplyButton(bulk).IsEnabled, "Bulk selection did not include all ready rows.");
            await ShowRow(bulk, 800);
            var duplicate = Row(bulk, "Line 801 · Duplicate");
            var invalid = Row(bulk, "Line 802 · Invalid");
            Require(duplicate.IsChecked == false && duplicate.IsEffectivelyEnabled &&
                invalid.IsChecked == false && !invalid.IsEffectivelyEnabled &&
                AutomationProperties.GetName(duplicate)?.Contains("Reuses line 2", StringComparison.Ordinal) == true,
                "Bulk selection included an invalid or duplicate row, or a duplicate lost its row description.");
            var duplicateContainer = (ListBoxItem)list.ContainerFromIndex(799)!;
            Require(duplicateContainer.Focus(NavigationMethod.Tab), "A duplicate row could not receive keyboard focus.");
            duplicateContainer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Space });
            Require(duplicate.IsChecked == true && Status(bulk, "1199 rows selected"),
                "Space did not select the focused duplicate row.");
            Click(bulk, "Select ready rows");
            Require(duplicate.IsChecked == true && Status(bulk, "1199 rows selected"),
                "Bulk selection changed a manually selected duplicate.");

            await ShowRow(bulk, rowCount - 1);
            Require(Row(bulk, "Line 1201 · Ready").IsChecked == true, "An offscreen ready row lost its selection.");
            Require(clear.Focus(NavigationMethod.Tab), "Clear selection could not receive keyboard focus.");
            Click(bulk, "Clear selection");
            Require(Row(bulk, "Line 1201 · Ready").IsChecked == false && Status(bulk, "0 rows selected") &&
                !clear.IsEnabled && !ApplyButton(bulk).IsEnabled && bulk.FocusManager?.GetFocusedElement() == selectReady,
                "Clearing did not update visible rows, selection controls, and keyboard focus.");
            await ShowRow(bulk, 799);
            Require(Row(bulk, "Line 801 · Duplicate").IsChecked == false, "Clearing did not deselect the offscreen duplicate.");

            Click(bulk, "Select ready rows");
            Picker(bulk, "Serial number (optional)").SelectedIndex = 0;
            Require(list.ItemCount == 0 && !selectReady.IsEnabled && !clear.IsEnabled && !ApplyButton(bulk).IsEnabled &&
                Status(bulk, "Preview the rows again") && Status(bulk, "0 rows selected"),
                "Changing the mapping did not reset the selection and preview.");
            await Cancel(bulk);
            Require(ReferenceEquals(projectBefore, window.Session.Current) && !window.Session.IsDirty,
                "Previewing and selecting rows changed the project before Apply.");
            Console.WriteLine("UI_FIXTURE_OK GroupsCsvBulkSelection");
        }

        static ComboBox Picker(CsvWindow dialog, string name) => dialog.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => AutomationProperties.GetName(box) == name);

        static CheckBox Row(CsvWindow dialog, string text) => dialog.GetVisualDescendants().OfType<CheckBox>()
            .Single(box => box.Content is TextBlock label && label.Text?.StartsWith(text, StringComparison.Ordinal) == true);

        static ComboBox Origin(CsvWindow dialog) => Picker(dialog, "CSV origin");

        static Button ApplyButton(CsvWindow dialog) => dialog.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, "Apply selected"));

        static async Task Cancel(CsvWindow dialog)
        {
            Click(dialog, "Cancel");
            await WaitFor(() => !dialog.IsVisible);
        }

        async Task Apply(CsvWindow dialog, string status)
        {
            Click(dialog, "Apply selected");
            await WaitFor(() => !dialog.IsVisible && Status(window, status));
        }
    }

    private static async Task ExerciseKeyboardWorkflow(IClassicDesktopStyleApplicationLifetime desktop,
        Window owner, string root)
    {
        var path = Path.Combine(root, "keyboard-workflow.dcproject");
        var project = Project.Create("Keyboard test") with
        {
            Groups = [new(Guid.NewGuid(), "Keyboard destination", Platform.Windows, [])],
            Policies = [new(Guid.NewGuid(), "Keyboard policy", Platform.Windows,
                PolicyFileFormat.WindowsXmlPair.ToString(), WindowsGroups, WindowsRules)]
        };
        new ProjectStore(path).Create(project);
        var window = new MainWindow(pickOpenPath: () => Task.FromResult<string?>(path));
        window.Show(owner);
        try
        {
            Click(window, "_Open project");
            await WaitFor(() => Status(window, "Opened keyboard-workflow.dcproject"));
            window.SelectPlatform(Platform.Windows);
            await FocusSearch(0, "Search name, VID:PID, or serial");
            await FocusSearch(1, "Search policy groups and rules");

            window.SelectView(2);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var hunting = (HuntingEditor)window.ActiveView!;
            var run = hunting.FindControl<Button>("RunButton")!;
            run.Focus();
            Require(!Find(run) && ReferenceEquals(window.FocusManager?.GetFocusedElement(), run),
                "Find moved focus before Hunting had results.");
            Click(window, "Policy impact preset");
            Click(window, "Run query");
            await WaitFor(() => run.IsEnabled && hunting.FindControl<Grid>("ResultPanel")!.IsVisible);
            Require(Find(run) && ReferenceEquals(window.FocusManager?.GetFocusedElement(),
                hunting.FindControl<TextBox>("FilterText")), "Find did not focus the Hunting results filter.");

            hunting.FindControl<ListBox>("RowsBox")!.SelectedIndex = 0;
            hunting.FindControl<ComboBox>("PlatformBox")!.SelectedItem = Platform.Windows;
            Click(window, "Preview inventory candidate");
            Window? dialog = null;
            await WaitFor(() => (dialog = desktop.Windows.SingleOrDefault(candidate =>
                candidate.Owner == window && candidate.Title == "Review hunting inventory candidate"))?
                .FocusManager?.GetFocusedElement() is ComboBox);
            var candidateDialog = dialog ?? throw new InvalidOperationException("The candidate dialog did not open.");
            var destination = candidateDialog.GetVisualDescendants().OfType<ComboBox>().Single();
            var apply = candidateDialog.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, "Apply candidate"));
            Require(AutomationProperties.GetName(destination) == "Destination group" &&
                ReferenceEquals(candidateDialog.FocusManager?.GetFocusedElement(), destination) &&
                Status(candidateDialog, "Destination group") && !apply.IsEnabled,
                "The candidate dialog did not name and focus the unselected destination.");
            destination.SelectedIndex = 0;
            Require(apply.IsEnabled, "Choosing a destination did not enable applying the candidate.");
            Click(candidateDialog, "Cancel");
            await WaitFor(() => !candidateDialog.IsVisible && run.IsEnabled);
            Require(!window.Session.IsDirty && window.Session.RequireProject().Inventory.IsEmpty,
                "Canceling the candidate dialog changed the project.");
            var candidateStatus = hunting.FindControl<TextBlock>("CandidateStatus")!;
            Require(candidateStatus.Text == "Candidate review canceled.",
                "Canceling the candidate dialog still displayed a ready preview.");

            Click(window, "Preview inventory candidate");
            dialog = null;
            await WaitFor(() => (dialog = desktop.Windows.SingleOrDefault(candidate =>
                candidate.Owner == window && candidate.Title == "Review hunting inventory candidate"))?.IsVisible == true);
            var staleDialog = dialog ?? throw new InvalidOperationException("The second candidate dialog did not open.");
            window.SelectPlatform(Platform.MacOS);
            Click(staleDialog, "Cancel");
            await WaitFor(() => !staleDialog.IsVisible && run.IsEnabled);
            Require(string.IsNullOrEmpty(candidateStatus.Text) &&
                hunting.FindControl<Grid>("ResultPanel")!.IsVisible &&
                !window.Session.IsDirty && window.Session.RequireProject().Inventory.IsEmpty,
                "A superseded candidate review affected the refreshed project context.");
            Console.WriteLine("UI_FIXTURE_OK WorkspaceKeyboardFocus");
        }
        finally { window.Close(); }

        async Task FocusSearch(int view, string label)
        {
            window.SelectView(view);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var search = window.ActiveView!.GetVisualDescendants().OfType<TextBox>()
                .Single(control => AutomationProperties.GetName(control) == label);
            var navigation = window.GetVisualDescendants().OfType<ListBox>()
                .Single(control => AutomationProperties.GetName(control) == "Workspace navigation");
            navigation.Focus();
            Require(Find(navigation) && ReferenceEquals(window.FocusManager?.GetFocusedElement(), search),
                $"Find did not focus {label}.");
        }

        static bool Find(InputElement source)
        {
            var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            var args = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F, KeyModifiers = command };
            source.RaiseEvent(args);
            return args.Handled;
        }
    }

    private static async Task ExerciseHuntingSource(MainWindow window, string nonExecutable)
    {
        window.SelectView(2);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var hunting = (HuntingEditor)window.ActiveView!;
        var source = hunting.FindControl<ComboBox>("SourceBox")!;
        var status = hunting.FindControl<TextBlock>("QueryStatus")!;
        var results = hunting.FindControl<Grid>("ResultPanel")!;
        var tenant = hunting.FindControl<TextBox>("TenantBox")!;

        var settings = hunting.FindControl<Expander>("QueryDetails")!;
        var liveInputs = hunting.FindControl<StackPanel>("LiveInputs")!;
        Require(source.SelectedIndex == 0 && !settings.IsExpanded && !liveInputs.IsVisible,
            "Hunting did not default to offline fixtures with its query settings collapsed.");
        Click(window, "Run query");
        await WaitFor(() => results.IsVisible && status.Text?.Contains("Discovery ·") == true);

        source.SelectedIndex = 1;
        Require(settings.IsExpanded && liveInputs.IsVisible && !results.IsVisible && string.IsNullOrEmpty(status.Text),
            "Opting in did not reveal connection settings or retained the sample results.");
        Click(window, "Run live query");
        Require(status.Text?.Contains("tenant GUID") == true && !results.IsVisible, "Live Hunting accepted a missing tenant.");

        Require(File.Exists(Path.Combine(AppContext.BaseDirectory, "Invoke-DeviceControlGraph.ps1")),
            "The shipped Graph helper was not copied to the desktop output.");
        File.WriteAllText(nonExecutable, "This file is deliberately not an executable.");
        hunting.FindControl<TextBox>("PowerShellBox")!.Text = nonExecutable;
        tenant.Text = FirstId;
        Click(window, "Run live query");
        await WaitFor(() => status.Text?.Contains("live helper could not start") == true);
        Require(!results.IsVisible && !status.Text!.Contains(nonExecutable), "Live failure exposed its path or displayed fixture results.");

        source.SelectedIndex = 0;
        Click(window, "Run query");
        await WaitFor(() => results.IsVisible && status.Text?.Contains("Discovery ·") == true);
        Console.WriteLine("UI_FIXTURE_OK HuntingSource");
    }

    private static async Task ExerciseHuntingCsvPublication()
    {
        const string exportText = "\"café 雪\"\r\n";
        ExerciseExportMoveRaces("HuntingCsv", exportText, (path, publish, backup, restore) =>
        {
            using var destination = new HuntingCsvDestination(path);
            return destination.Publish(writer => writer.Write(exportText), default,
                displace: backup, publish: publish, restore: restore);
        });
        var root = CreateFixtureDirectory("hunting-csv-publication-");
        try
        {
            var path = Path.Combine(root, "report.csv");
            string? Publish(string target, Action<TextWriter> write,
                Func<string, string, ExportFilePin>? displace = null, Action<FileStream>? flush = null)
            {
                using var destination = new HuntingCsvDestination(target);
                return destination.Publish(write, default, flush, displace);
            }

            var prior = Encoding.UTF8.GetBytes("prior report\r\n");
            var result = await HuntingQueries.Fixtures().RunAsync(HuntingPresets.PolicyImpact, CancellationToken.None);
            void Serialize(TextWriter writer) => result.WriteCsv(writer, new ResultFilter("DeviceName", "formula"));
            void FailWrite(TextWriter writer)
            {
                writer.Write("partial row");
                throw new IOException("Synthetic serialization failure");
            }
            IOException ExpectFailure(Action action, string? message = null)
            {
                try { action(); }
                catch (IOException error) when (message is null || error.Message.StartsWith(message, StringComparison.Ordinal))
                { return error; }
                throw new InvalidOperationException("Expected CSV publication to fail.");
            }
            void CheckPrior() => Require(prior.SequenceEqual(File.ReadAllBytes(path)), "Prior CSV bytes changed.");
            void CheckArtifacts() => Require(!Directory.EnumerateFileSystemEntries(root, ".device-control-csv-*").Any(),
                "Unexpected CSV staging or backup files were left behind.");
            string StagingPath() => FindStage(root, ".device-control-csv-");
            void CheckRetainedStage(IOException error, string? contents = null)
            {
                var staged = StagingPath();
                Require(error.Message.Contains(staged, StringComparison.Ordinal), "Error omitted the staging path.");
                if (contents is not null)
                    Require(File.ReadAllText(staged) == contents, "Staged path contents changed during failure.");
                File.Delete(staged);
                if (!OperatingSystem.IsWindows())
                    Directory.Delete(Path.GetDirectoryName(staged)!);
            }

            // Reproduce the previous picker stream workflow with the same deterministic write failure.
            File.WriteAllBytes(path, prior);
            ExpectFailure(() =>
            {
                using var stream = File.OpenWrite(path);
                stream.SetLength(0);
                using var writer = new StreamWriter(stream);
                FailWrite(writer);
            }, "Synthetic serialization failure");
            Require(File.ReadAllText(path) == "partial row", "The legacy path did not reproduce report loss.");
            Console.WriteLine("UI_FIXTURE_OK HuntingCsvLegacyTruncationReproduced");

            File.WriteAllBytes(path, prior);
            using var selected = new HuntingCsvDestination(path);
            Require(selected.Exists, "Existing CSV was detected as vacant.");
            CheckRetainedStage(ExpectFailure(() => selected.Publish(FailWrite, default), "Synthetic serialization failure"),
                "partial row");
            CheckPrior();
            CheckArtifacts();
            CheckRetainedStage(ExpectFailure(() => selected.Publish(Serialize, default, _ =>
            {
                CheckPrior();
                throw new IOException("Synthetic flush failure");
            }), "Synthetic flush failure"));
            CheckPrior();
            CheckArtifacts();

            CheckRetainedStage(ExpectFailure(() => selected.Publish(writer =>
            {
                Serialize(writer);
                File.Move(path, Path.Combine(root, "original.csv"));
                File.WriteAllText(path, "new occupant");
            }, default)));
            Require(File.ReadAllText(path) == "new occupant", "A changed destination was overwritten.");
            Require(File.ReadAllBytes(Path.Combine(root, "original.csv")).SequenceEqual(prior), "Displaced fixture bytes changed.");
            CheckArtifacts();

            File.Delete(path);
            using var vacant = new HuntingCsvDestination(path);
            Require(!vacant.Exists, "Vacant CSV was detected as existing.");
            CheckRetainedStage(ExpectFailure(() => vacant.Publish(writer =>
            {
                Serialize(writer);
                File.WriteAllText(path, "late arrival");
            }, default)));
            Require(File.ReadAllText(path) == "late arrival", "A late arrival was overwritten.");
            CheckArtifacts();

            using var expected = new StringWriter();
            Serialize(expected);
            var previousCopy = Publish(path, Serialize);
            Require(previousCopy is not null && File.ReadAllText(previousCopy) == "late arrival",
                "Successful replacement must report and preserve the previous CSV.");
            File.Delete(previousCopy!);
            var reopened = File.ReadAllText(path);
            Require(reopened == expected.ToString() && reopened.Contains("\"DeviceControlHuntingSource\"") &&
                reopened.Contains("\"Hunting\"") && reopened.Contains("\"'  =formula\"") &&
                !reopened.Contains("example-host"), "Reopened CSV lost filtering, formula protection or provenance.");
            File.Delete(path);
            Require(Publish(path, Serialize) is null,
                "Vacant publication reported a backup.");
            Require(File.ReadAllText(path) == reopened, "Vacant path export differed from replacement.");
            CheckArtifacts();

            foreach (var blockRestore in new[] { false, true })
            {
                File.WriteAllBytes(path, prior);
                var displacedOriginal = Path.Combine(root, "selected-original.csv");
                var error = ExpectFailure(() => Publish(path, Serialize,
                    displace: (source, backup) =>
                    {
                        File.Move(source, displacedOriginal);
                        File.WriteAllText(source, "unconfirmed occupant");
                        var moved = ExportFileMove.ToBackup(source, backup);
                        if (blockRestore)
                            File.WriteAllText(source, "restore blocker");
                        return moved;
                    }));
                Require(File.ReadAllBytes(displacedOriginal).SequenceEqual(prior), "Selected original was lost.");
                Require(File.ReadAllText(path) == (blockRestore ? "restore blocker" : "unconfirmed occupant"),
                    "Recovery overwrote an occupied path or failed to restore to a vacant one.");
                if (blockRestore)
                {
                    var backup = Directory.EnumerateFiles(root, ".device-control-csv-*.bak").Single();
                    Require(File.ReadAllText(backup) == "unconfirmed occupant" &&
                        error.Message.Contains(backup, StringComparison.Ordinal) &&
                        error.InnerException?.InnerException is AggregateException recovery &&
                        recovery.InnerExceptions[0].Message.Contains("destination changed", StringComparison.Ordinal),
                        "Blocked recovery lost the displaced file, recovery path, or mismatch error.");
                    File.Delete(backup);
                }
                else
                {
                    Require(error.Message.Contains("destination changed", StringComparison.Ordinal),
                        "Vacant recovery hid the post-displacement mismatch.");
                }
                File.Delete(displacedOriginal);
                CheckRetainedStage(error, reopened);
                CheckArtifacts();
            }

            File.WriteAllBytes(path, prior);
            var movedStage = Path.Combine(root, "moved-stage.csv");
            var replacedStageError = ExpectFailure(() => Publish(path, Serialize,
                displace: (source, backup) =>
                {
                    var moved = ExportFileMove.ToBackup(source, backup);
                    var staged = StagingPath();
                    File.Move(staged, movedStage);
                    File.WriteAllText(staged, "replacement at staging path");
                    return moved;
                }), "The staged CSV changed");
            CheckPrior();
            Require(File.ReadAllText(movedStage) == reopened, "Original staged CSV was lost.");
            CheckRetainedStage(replacedStageError, "replacement at staging path");
            CheckArtifacts();
            Console.WriteLine("UI_FIXTURE_OK HuntingCsvDisplacementAndArtifactRetention");

            if (!OperatingSystem.IsWindows())
            {
                var writingCopy = Path.Combine(root, "writing-copy.csv");
                var writingError = ExpectFailure(() => Publish(path, Serialize,
                    flush: stream =>
                    {
                        var staged = StagingPath();
                        File.Move(staged, writingCopy);
                        File.WriteAllText(staged, "replacement while write handle is open");
                        stream.Flush(flushToDisk: true);
                    }), "The staged CSV changed");
                CheckPrior();
                Require(File.ReadAllText(writingCopy) == reopened, "The writing handle lost its staged bytes.");
                CheckRetainedStage(writingError, "replacement while write handle is open");
                CheckArtifacts();
                Console.WriteLine("UI_FIXTURE_OK HuntingCsvWritingHandleIdentity");
            }

            var folder = Directory.CreateDirectory(Path.Combine(root, "folder")).FullName;
            ExpectFailure(() => { using var invalid = new HuntingCsvDestination(folder); });
            if (!OperatingSystem.IsWindows())
            {
                var symlink = Path.Combine(root, "symlink.csv");
                File.CreateSymbolicLink(symlink, path);
                ExpectFailure(() => { using var invalid = new HuntingCsvDestination(symlink); });
                File.Delete(symlink);
                File.CreateSymbolicLink(symlink, Path.Combine(root, "missing.csv"));
                ExpectFailure(() => { using var invalid = new HuntingCsvDestination(symlink); });

                var alias = Path.Combine(root, "folder-alias");
                Directory.CreateSymbolicLink(alias, folder);
                var throughAlias = Path.Combine(alias, "alias.csv");
                Publish(throughAlias, Serialize);
                Require(File.ReadAllText(throughAlias) == reopened, "A valid directory alias could not publish.");
                using var selectedAlias = new HuntingCsvDestination(throughAlias);
                var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
                var aliasError = ExpectFailure(() => selectedAlias.Publish(writer =>
                {
                    Serialize(writer);
                    Directory.Delete(alias);
                    Directory.CreateSymbolicLink(alias, other);
                }, default));
                var retained = FindStage(folder, ".device-control-csv-");
                Require(aliasError.Message.Contains(retained, StringComparison.Ordinal) &&
                    File.ReadAllText(retained) == reopened, "Alias change lost the staged file or its resolved path.");
                Require(File.ReadAllText(Path.Combine(folder, "alias.csv")) == reopened &&
                    !Directory.EnumerateFileSystemEntries(other).Any(), "CSV publication followed a changed directory alias.");
            }
            Console.WriteLine("UI_FIXTURE_OK HuntingCsvPublication");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task ExerciseHuntingQueryContext(Window owner)
    {
        var saves = 0;
        var options = new HuntingEditorOptions
        {
            GetDraftTargets = () => [new("Fixture policy", new("project", "policy", DevicePlatform.Windows),
                [new("rule", "Block media")])],
            SaveDraftAsync = (_, _) =>
            {
                saves++;
                return Task.FromResult(true);
            },
            PreviewCandidatesAsync = (_, _) => Task.FromResult(new CandidatePreviewResult(ImportStatus.Ready, []))
        };
        var editor = new HuntingEditor(options);
        var window = new Window { Content = editor, Width = 820, Height = 560 };
        window.Show(owner);
        try
        {
            T Find<T>(string name) where T : Control => editor.FindControl<T>(name)!;
            var query = Find<TextBox>("QueryBox");
            var interval = Find<TextBox>("IntervalBox");
            var run = Find<Button>("RunButton");
            var results = Find<Grid>("ResultPanel");
            var rows = Find<ListBox>("RowsBox");
            var filter = Find<TextBox>("FilterText");
            var filterColumn = Find<ComboBox>("FilterColumn");
            var confirm = Find<CheckBox>("ConfirmBox");
            var csv = Find<Button>("CsvButton");
            var save = Find<Button>("SaveDraftButton");
            var candidate = Find<Button>("CandidateButton");
            var review = Find<Button>("DraftPreviewButton");
            var target = Find<ComboBox>("TargetBox");
            var rule = Find<ComboBox>("RuleBox");
            var candidateStatus = Find<TextBlock>("CandidateStatus");
            const string preset = "Policy impact preset";
            var context = Find<TextBlock>("ResultContext");
            async Task CheckContextAt(Control action)
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                action.BringIntoView();
                await WaitFor(() => context.IsEffectivelyVisible && context.Bounds.Height > 0 &&
                    context.TranslatePoint(default, editor) is { Y: >= 0 } header &&
                    action.TranslatePoint(default, editor) is { } point &&
                    point.Y >= header.Y + context.Bounds.Height &&
                    point.Y + action.Bounds.Height <= editor.Bounds.Height);
                Require(context.Text == "Offline sample data · Query interval: Last 7 days (P7D)",
                    $"Missing sample source or interval at {action.Name}.");
            }

            (string Input, Action Edit, bool Confirm)[] changes =
            [
                ("KQL", () => query.Text += "\n// changed", false),
                ("interval", () => interval.Text = "P2D", true),
                ("current preset", () => Click(window, preset), true)
            ];
            foreach (var (input, edit, shouldConfirm) in changes)
            {
                Click(window, preset);
                Click(window, "Run query");
                await WaitFor(() => results.IsVisible && run.IsEnabled &&
                    Find<ScrollViewer>("WorkspaceScroll").Offset.Y > 0);

                filterColumn.SelectedItem = "DeviceName";
                filter.Text = "formula";
                await WaitFor(() => rows.ItemCount == 1);
                await CheckContextAt(csv);
                var draftHint = Find<TextBlock>("DraftHint");
                var draftReview = Find<TextBox>("DraftReview");
                Require(draftHint.Text?.Contains("Select a denied result") == true && !draftReview.IsVisible &&
                    !target.IsEnabled && !rule.IsEnabled,
                    "Draft controls did not explain the first step.");
                rows.SelectedIndex = 0;
                Require(draftHint.Text?.Contains("Load project policies") == true,
                    "Draft controls did not explain how to reach local targets.");
                Require(csv.IsEnabled == window.StorageProvider.CanSave, "CSV availability did not match the native provider.");
                Find<ComboBox>("PlatformBox").SelectedItem = Platform.Windows;
                Click(window, "Preview inventory candidate");
                Require(candidateStatus.Text?.Contains("Ready") == true, "The fixture candidate preview did not complete.");
                Click(window, "Load project policies");
                Require(draftHint.Text?.Contains("Choose the policy") == true && target.IsEnabled && !rule.IsEnabled,
                    "Draft controls did not explain policy selection.");
                target.SelectedIndex = 0;
                Require(draftHint.Text?.Contains("affected deny rule and operation") == true && rule.IsEnabled,
                    "Draft controls did not explain rule and operation selection.");
                rule.SelectedIndex = 0;
                Find<ComboBox>("OperationBox").SelectedItem = DeniedOperation.Write;
                Click(window, "Review draft");
                Require(confirm.IsEnabled && draftReview.IsVisible &&
                    draftReview.Text?.Contains("Policy Fixture policy", StringComparison.Ordinal) == true &&
                    draftReview.Text.Contains("Rule Block media", StringComparison.Ordinal) &&
                    draftHint.Text?.Contains("then select Save local draft. The draft stays in this project.") == true,
                    "Draft review lost the policy and rule names or the local-only scope.");
                await CheckContextAt(confirm);
                confirm.IsChecked = shouldConfirm;
                Require(save.IsEnabled == shouldConfirm, "Draft confirmation did not control saving.");

                query.Text = query.Text;
                interval.Text = interval.Text;
                Require(results.IsVisible && confirm.IsEnabled && save.IsEnabled == shouldConfirm,
                    "Assigning the same input text invalidated the current query.");

                edit();
                Require(!results.IsVisible && rows.ItemCount == 0 && rows.SelectedItem is null &&
                    filterColumn.ItemCount == 0 && filterColumn.SelectedItem is null && string.IsNullOrEmpty(filter.Text),
                    $"{input} retained result, row, or filter ownership.");
                Require(!csv.IsEnabled && !candidate.IsEnabled && !review.IsEnabled && !save.IsEnabled &&
                    !confirm.IsEnabled && confirm.IsChecked == false && target.ItemCount == 0 && rule.ItemCount == 0,
                    $"{input} retained row actions or a draft.");
                Require(new[] { "QueryStatus", "ResultContext", "CoverageText", "PageText", "ExportStatus", "CandidateStatus", "DraftStatus" }
                    .All(name => string.IsNullOrEmpty(Find<TextBlock>(name).Text)) &&
                    string.IsNullOrEmpty(Find<TextBox>("DraftReview").Text) &&
                    string.IsNullOrEmpty(Find<TextBox>("RowDetails").Text) && saves == 0,
                    $"{input} retained action status or row details, or saved a draft.");
            }
        }
        finally
        {
            window.Close();
        }

        await ExerciseHuntingLateResponse(owner, options);
        Require(saves == 0, "A superseded success saved a draft.");
        Console.WriteLine("UI_FIXTURE_OK HuntingQueryContext");
    }

    private static async Task ExerciseHuntingLateResponse(Window owner, HuntingEditorOptions options)
    {
        var transport = new LateHuntingTransport();
        var editor = new HuntingEditor(options, new GraphHuntingClient(transport));
        var window = new Window { Content = editor, Width = 1040, Height = 800 };
        window.Show(owner);
        try
        {
            T Find<T>(string name) where T : Control => editor.FindControl<T>(name)!;
            var query = Find<TextBox>("QueryBox");
            var interval = Find<TextBox>("IntervalBox");
            var run = Find<Button>("RunButton");
            var results = Find<Grid>("ResultPanel");
            var rows = Find<ListBox>("RowsBox");
            var filter = Find<TextBox>("FilterText");
            var filterColumn = Find<ComboBox>("FilterColumn");
            var confirm = Find<CheckBox>("ConfirmBox");
            var csv = Find<Button>("CsvButton");
            var save = Find<Button>("SaveDraftButton");
            var candidate = Find<Button>("CandidateButton");
            var review = Find<Button>("DraftPreviewButton");
            var cancel = Find<Button>("CancelButton");
            var status = Find<TextBlock>("QueryStatus");
            bool IsIdle() => query.IsEnabled && interval.IsEnabled && run.IsEnabled && !cancel.IsEnabled;

            Require(IsIdle(), "The Hunting editor did not start idle.");
            Click(window, "Run query");
            var token = await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitFor(() => cancel.IsEnabled && !query.IsEnabled && !interval.IsEnabled && !run.IsEnabled &&
                status.Text == "Loading sample data…");
            Require(!token.IsCancellationRequested, "The request was canceled before the query changed.");

            query.Text += "\n// changed while the transport was in flight";
            Require(token.IsCancellationRequested && !run.IsEnabled && string.IsNullOrEmpty(status.Text),
                "Invalidating the query did not cancel the in-flight request and clear its status.");
            transport.ReleaseLateSuccess();
            await WaitFor(IsIdle);

            Require(!results.IsVisible && rows.ItemCount == 0 && rows.SelectedItem is null &&
                filterColumn.ItemCount == 0 && string.IsNullOrEmpty(filter.Text) &&
                string.IsNullOrEmpty(Find<TextBox>("RowDetails").Text),
                "A superseded success published rows or result metadata.");
            Require(!csv.IsEnabled && !candidate.IsEnabled && !review.IsEnabled && !confirm.IsEnabled &&
                !save.IsEnabled, "A superseded success restored a result action.");
            Require(new[] { "QueryStatus", "ResultContext", "CoverageText", "PageText", "ExportStatus", "CandidateStatus", "DraftStatus" }
                .All(name => string.IsNullOrEmpty(Find<TextBlock>(name).Text)) &&
                string.IsNullOrEmpty(Find<TextBox>("DraftReview").Text), "A superseded success published late status.");

            Click(window, "Discovery preset");
            Click(window, "Run query");
            await WaitFor(() => IsIdle() && results.IsVisible);
            Require(rows.ItemCount == 1 && status.Text?.Contains("Discovery ·") == true,
                "A fresh query did not publish its own result after the superseded request finished.");
            rows.SelectedIndex = 0;
            Require(Find<TextBox>("RowDetails").Text?.Contains("fresh-device") == true,
                "A fresh query did not display its own row.");
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class LateHuntingTransport : IHuntingTransport
    {
        internal TaskCompletionSource<CancellationToken> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<HuntingResponse> lateResponse =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<HuntingResponse> SendAsync(HuntingRequest request, CancellationToken cancellationToken)
        {
            // Capture the token as evidence and deliberately leave the first response pending when it is canceled.
            return Started.TrySetResult(cancellationToken)
                ? lateResponse.Task
                : Task.FromResult(Success("Fresh fixture", "fresh-device"));
        }

        internal void ReleaseLateSuccess() => lateResponse.SetResult(Success("Late fixture", "stale-device"));

        private static HuntingResponse Success(string source, string device) => new(System.Net.HttpStatusCode.OK, $$"""
            {"schema":[{"name":"DeviceName","type":"String"}],"results":[{"DeviceName":"{{device}}"}]}
            """, source);
    }

    private static bool Status(Window window, string text) =>
        window.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text?.Contains(text, StringComparison.Ordinal) == true);

    private static void Click(Window window, string name)
    {
        var button = window.GetVisualDescendants().OfType<Button>()
            .Single(button => button.IsEffectivelyVisible && Equals(button.Content, name));
        Require(button.IsEffectivelyEnabled, $"Button '{name}' is disabled.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (condition())
                return;
            await Task.Delay(20);
        }
        throw new TimeoutException("The UI did not reach the expected state.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static bool CreateFileAlias(string existingPath, string path)
    {
        if (OperatingSystem.IsWindows())
            return CreateHardLink(path, existingPath, IntPtr.Zero);
        return (OperatingSystem.IsMacOS() ? DarwinLink(existingPath, path) : LinuxLink(existingPath, path)) == 0;
    }

    private static void RunSubst(string drive, string argument)
    {
        var start = new ProcessStartInfo("subst.exe") { UseShellExecute = false };
        start.ArgumentList.Add(drive);
        start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Require(process.ExitCode == 0, $"Could not configure the Windows drive alias {drive}.");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string path, string existingPath, IntPtr security);

    [DllImport("libc", EntryPoint = "link")]
    private static extern int LinuxLink(string existingPath, string path);

    [DllImport("libSystem.B.dylib", EntryPoint = "link")]
    private static extern int DarwinLink(string existingPath, string path);

    private sealed class ScriptedPicker
    {
        internal string? HandoffParent { get; set; }
        private TaskCompletionSource<string?>? nextOpen;
        internal Func<string, Task<string?>>? PolicySelection { get; set; }
        internal Task<string?> OpenPolicy(string title) =>
            (PolicySelection ?? throw new InvalidOperationException("No scripted policy selection."))(title);
        internal string? IntuneFixture { get; set; }
        internal Task IntunePickerGate { get; set; } = Task.CompletedTask;
        internal async Task<Stream?> OpenIntune()
        {
            var json = IntuneFixture;
            await IntunePickerGate;
            return json is null ? null : new MemoryStream(Encoding.UTF8.GetBytes(json));
        }
        internal string? OpenPath { get; set; }
        internal Queue<string?> Destinations { get; set; } = new();
        internal string? SuggestedExportName { get; private set; }
        internal List<string?> ExportPickerTitles { get; } = [];
        internal Task<string?>? PendingSave { get; set; }
        internal string? FailName { get; set; }
        internal bool BlockRollback { get; set; }
        internal bool ReplaceFirstOutput { get; set; }
        internal string? FirstOutputMoveDestination { get; set; }
        internal byte[]? DisplacedFirstOutputBytes { get; private set; }
        internal static readonly byte[] ThirdPartyBytes = [0x33, 0x00, 0x80, 0xFF];
        internal bool FirstPublicationObserved { get; private set; }
        internal int PublicationAttempts { get; private set; }
        internal Func<string, string, ExportFilePin>? BackupMove { get; set; }

        internal ExportFilePin MoveBackup(string source, string destination) =>
            (BackupMove ?? ExportFileMove.ToBackup)(source, destination);

        internal void Move(string source, string destination)
        {
            PublicationAttempts++;
            if (Path.GetFileName(destination) != FailName)
            {
                ExportFileMove.ToVacantPath(source, destination);
                return;
            }
            if (FailName == "Groups.xml")
                throw new IOException("Injected publication failure before the first output.");
            var directory = Path.GetDirectoryName(destination)!;
            var firstOutput = Path.Combine(directory, "Groups.xml");
            FirstPublicationObserved = File.ReadAllText(firstOutput).Contains("<Groups>", StringComparison.Ordinal);
            if (ReplaceFirstOutput)
            {
                var displacedOutput = Path.Combine(directory, $"PublishedGroups-{Guid.NewGuid():N}.xml");
                // Move the pinned output off its name before creating a different occupant on Windows.
                ExportFileMove.ToVacantPath(firstOutput, displacedOutput);
                using var replacement = new FileStream(firstOutput, FileMode.CreateNew, FileAccess.Write);
                replacement.Write(ThirdPartyBytes);
            }
            if (FirstOutputMoveDestination is { } displaced)
            {
                DisplacedFirstOutputBytes = File.ReadAllBytes(firstOutput);
                // Rename while the stage pin is open so Windows releases the original name immediately.
                ExportFileMove.ToVacantPath(firstOutput, displaced);
                Require(ExportFileIdentity.Read(firstOutput) is null,
                    "The first destination was still occupied before rollback.");
            }
            if (BlockRollback)
                Directory.CreateDirectory(destination);
            throw new IOException("Injected second publication failure.");
        }

        internal TaskCompletionSource<string?> HoldNextOpen() =>
            nextOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task<string?> Open()
        {
            var pending = nextOpen;
            nextOpen = null;
            return pending?.Task ?? Task.FromResult(OpenPath);
        }

        internal Func<Task<string?>>? NewProjectSelection { get; set; }
        internal Task<string?> NewProjectPath() =>
            (NewProjectSelection ?? throw new InvalidOperationException("No scripted New project selection."))();

        internal Task<string?> Save(FilePickerSaveOptions options)
        {
            SuggestedExportName = options.SuggestedFileName;
            ExportPickerTitles.Add(options.Title);
            if (Destinations.TryDequeue(out var path))
                return Task.FromResult(path);
            var pending = PendingSave ?? throw new InvalidOperationException("No scripted save selection.");
            PendingSave = null;
            return pending;
        }
    }
}
