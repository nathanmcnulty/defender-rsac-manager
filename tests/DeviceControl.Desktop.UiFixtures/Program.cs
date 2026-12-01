using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Input;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Avalonia;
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

internal sealed class FixtureApp : Application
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
    public static int Main(string[] args) => AppBuilder.Configure<FixtureApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);

    public override void Initialize() => Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        var desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        var pickers = new ScriptedPicker();
        var window = new MainWindow(pickers.Open, pickers.Save, new PolicyExport(pickers.Move), pickers.OpenIntune, pickers.OpenPolicy);
        desktop.MainWindow = window;
        window.Opened += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            var root = Directory.CreateTempSubdirectory("device-control-ui-fixtures-").FullName;
            var exitCode = 0;
            try
            {
                await Exercise(desktop, window, pickers, root);
                await ExerciseGroupsCsvRoundTrip(desktop, window, pickers, root);
                await ExercisePolicyImport(window, pickers, root);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                exitCode = 1;
            }
            finally
            {
                Directory.Delete(root, recursive: true);
                desktop.Shutdown(exitCode);
            }
        });
        base.OnFrameworkInitializationCompleted();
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

        var workflows = new OfflinePolicies(window.Session);
        workflows.Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair, "Synthetic Windows", WindowsGroups, WindowsRules);
        var profile = MacMobileConfig.Create(MacPolicy.Import(MacJson), "example.synthetic.ui", "Synthetic macOS");
        workflows.Import(Platform.MacOS, PolicyFileFormat.MacMobileConfig, "Synthetic macOS", profile.Export(), null);

        var windowsReferences = $"{FirstWindowsId}, {SecondWindowsId}";
        await EditReferences(Platform.Windows, windowsReferences);
        await EditReferences(Platform.MacOS, $"{FirstId}, {SecondId}");
        await EditReferences(Platform.Windows, $"{SecondWindowsId}\n{FirstWindowsId}");
        await EditReferences(Platform.MacOS, $"{SecondId}\n{FirstId}");
        Click(window, "_Save");
        await WaitFor(() => Status(window, "Saved legacy.dcproject"));
        Require(new ProjectStore(projectPath).Load().FormatVersion == 2, "Saving did not upgrade the project.");
        Click(window, "_Close project");
        await WaitFor(() => Status(window, "Project closed."));
        Click(window, "_Open project");
        await WaitFor(() => Status(window, "Project format 2"));

        window.SelectPlatform(Platform.Windows);
        var groups = At("Groups.xml");
        var rules = At("Rules.xml");
        File.WriteAllText(groups, "original groups");
        File.WriteAllText(rules, "original rules");

        await Export("Policy export canceled.", groups, null);
        Originals();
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

        pickers.RemoveFirstOutput = true;
        await Export("Injected second publication failure", groups, rules);
        Originals();
        Require(!Backups().Any(), "Restoring two empty destinations left a backup.");
        pickers.RemoveFirstOutput = false;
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
        await ExerciseHuntingQueryContext(window);

        window.SelectView(1);
        window.SelectPlatform(Platform.MacOS);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var beforePreview = window.Session.RequireProject();
        const string intuneContextChanged = "Project or platform changed. Open the Intune preview again.";
        const string macPath = "/v1.0/deviceManagement/deviceConfigurations/mac-fixture";
        var originalXml = "\uFEFF<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
            profile.Export().Replace("<plist", "<!-- Preserve this fixture comment -->\r\n<plist", StringComparison.Ordinal);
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
                  "templateReference": { "templateId": "fixture-template" }, "roleScopeTagIds": ["scope-fixture"] },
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
        macPreview = await OpenIntune(macFixture);
        Require(Status(macPreview, "Open a local project to enable macOS import."), "Missing project-free preview guidance.");
        RequirePreviewOnly(macPreview);
        Require(window.Session.Current is null, "Intune preview opened a project.");
        pickers.OpenPath = projectPath;
        Click(window, "_Open project");
        await WaitFor(() => Status(window, "Project format 2"));
        Console.WriteLine("UI_FIXTURE_OK OfflineIntunePreview");

        Window? IntuneDialog() => desktop.Windows.SingleOrDefault(candidate => candidate.Title == "Intune import preview");

        async Task<Window> OpenIntune(JsonNode fixture)
        {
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
            var references = dialog!.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Watermark == "Included group IDs (comma or newline separated)");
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
            await WaitFor(() => pickers.Destinations.Count == 0 && Status(window, expected));
        }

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
        File.WriteAllText(groups, WindowsGroups);
        File.WriteAllText(rules, WindowsRules);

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
        Require(Status(markedDialog, "Hunting provenance detected") &&
            Status(markedDialog, "The serial may be spreadsheet-escaped") &&
            Row(markedDialog, "Line 2 · Ready · Windows reader · 12AB:00A1 · WIN-01").IsEnabled,
            "Marked Windows CSV did not preserve the valid row or reject the escaped serial.");
        Row(markedDialog, "Line 2 · Ready").IsChecked = true;
        var markedOrigin = Origin(markedDialog);
        markedOrigin.SelectedItem = "Independent inventory";
        Require(!ApplyButton(markedDialog).IsEnabled, "Changing origin left a selection ready to apply.");
        Click(markedDialog, "Preview rows");
        await WaitFor(() => Status(markedDialog, "The serial may be spreadsheet-escaped"));
        Require(Status(markedDialog, "3 ready · 1 duplicate · 1 invalid") &&
            Status(markedDialog, "The serial may be spreadsheet-escaped"),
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
                Row(duplicateDialog, "Line 3 · Ready · Windows reader").IsChecked = true;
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
        Click(renameDialog, "Apply");
        await WaitFor(() => Status(window, "Group updated."));
        Click(window, "_Save");
        await WaitFor(() => Status(window, "Saved groups-csv.dcproject"));
        var editedBytes = File.ReadAllBytes(projectPath);

        pendingCsv.SetResult(csvPath);
        const string windowsSummary = "2 ready · 1 duplicate · 2 invalid";
        var dialog = await MapPreview("Windows", windowsGroup, windowsSummary);
        Row(dialog, "Line 2 · Ready · Windows reader · 12AB:00A1 · WIN-01").IsChecked = true;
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
        await WaitFor(() => dialog.GetVisualDescendants().OfType<CheckBox>().Count() == 5);
        Row(dialog, "Line 2 · Ready").IsChecked = true;
        await Apply(dialog, $"Imported 1 selected CSV row into {editedDestinationName}.");
        Console.WriteLine("UI_FIXTURE_OK GroupsCsvSameSessionEdits");

        SelectGroup("macOS", macGroup);
        dialog = await Preview("macOS", macGroup, "0 ready · 0 duplicate · 5 invalid");
        Require(Status(dialog, "require macOS field validation"), "Unclassified macOS CSV was not gated.");
        Origin(dialog).SelectedItem = "Independent inventory";
        Click(dialog, "Preview rows");
        Require(Status(dialog, "2 ready · 2 duplicate · 1 invalid"), "Explicit independent macOS CSV did not preview.");
        await WaitFor(() => dialog.GetVisualDescendants().OfType<CheckBox>().Count() == 5);
        Require(Status(dialog, "Reuses existing inventory"), "The second preview did not identify existing inventory.");
        Row(dialog, "Line 2 · Duplicate · Windows reader · 12AB:00A1 · WIN-01").IsChecked = true;
        Row(dialog, "Line 5 · Ready · Mác, \"reader\" · 12AB:00A3 · '-M\"AC").IsChecked = true;
        await Apply(dialog, "Imported 2 selected CSV rows into Mac destination.");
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
            await WaitFor(() => preview.GetVisualDescendants().OfType<CheckBox>().Count() == 5);
            Require(!Row(preview, "Line 4 · Invalid").IsEffectivelyEnabled &&
                preview.GetVisualDescendants().OfType<CheckBox>().All(box => box.IsChecked == false) &&
                !ApplyButton(preview).IsEnabled,
                "An invalid or unselected row could be applied.");
            return preview;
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
            Map("Name", "asset_label");
            Map("Vendor ID", "vendor_code");
            Map("Product ID", "product_code");
            Map("Serial number", "asset_serial");
            return preview;

            void Map(string label, string header)
            {
                var picker = preview.GetVisualDescendants().OfType<ComboBox>()
                    .Single(box => box.Parent is StackPanel stack &&
                        stack.Children.OfType<TextBlock>().Any(text => text.Text == label));
                picker.SelectedItem = picker.Items.Cast<string>().Single(item => item == header);
            }
        }

        static CheckBox Row(CsvWindow dialog, string text) => dialog.GetVisualDescendants().OfType<CheckBox>()
            .Single(box => box.Content is TextBlock label && label.Text?.StartsWith(text, StringComparison.Ordinal) == true);

        static ComboBox Origin(CsvWindow dialog) => dialog.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => Avalonia.Automation.AutomationProperties.GetName(box) == "CSV origin");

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

    private static async Task ExerciseHuntingSource(MainWindow window, string nonExecutable)
    {
        window.SelectView(2);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var hunting = (HuntingEditor)window.ActiveView!;
        var source = hunting.FindControl<ComboBox>("SourceBox")!;
        var status = hunting.FindControl<TextBlock>("QueryStatus")!;
        var results = hunting.FindControl<Grid>("ResultPanel")!;
        var tenant = hunting.FindControl<TextBox>("TenantBox")!;

        Require(source.SelectedIndex == 0 && !tenant.IsEffectivelyVisible, "Hunting did not default to offline fixtures.");
        Click(window, "Run query");
        await WaitFor(() => results.IsVisible && status.Text?.Contains("Embedded discovery fixture") == true);

        source.SelectedIndex = 1;
        Require(!results.IsVisible && string.IsNullOrEmpty(status.Text), "Opting in retained fixture rows or ran a query.");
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
        await WaitFor(() => results.IsVisible && status.Text?.Contains("Embedded discovery fixture") == true);
        Console.WriteLine("UI_FIXTURE_OK HuntingSource");
    }

    private static async Task ExerciseHuntingQueryContext(Window owner)
    {
        var saves = 0;
        var editor = new HuntingEditor(new()
        {
            GetDraftTargets = () => [new("Fixture policy", new("project", "policy", DevicePlatform.Windows),
                [new("rule", "Block media")])],
            SaveDraftAsync = (_, _) =>
            {
                saves++;
                return Task.CompletedTask;
            },
            PreviewCandidatesAsync = (_, _) => Task.FromResult(new CandidatePreviewResult(ImportStatus.Ready, []))
        });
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
            var target = Find<ComboBox>("TargetBox");
            var rule = Find<ComboBox>("RuleBox");
            var candidateStatus = Find<TextBlock>("CandidateStatus");
            const string preset = "Policy impact preset";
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
                await WaitFor(() => results.IsVisible && run.IsEnabled);

                filterColumn.SelectedItem = "DeviceName";
                filter.Text = "formula";
                await WaitFor(() => rows.ItemCount == 1);
                rows.SelectedIndex = 0;
                Require(csv.IsEnabled == window.StorageProvider.CanSave, "CSV availability did not match the native provider.");
                Find<ComboBox>("PlatformBox").SelectedItem = Platform.Windows;
                Click(window, "Preview inventory candidate");
                Require(candidateStatus.Text?.Contains("Ready") == true, "The fixture candidate preview did not complete.");
                Click(window, "Load local targets");
                target.SelectedIndex = 0;
                rule.SelectedIndex = 0;
                Find<ComboBox>("OperationBox").SelectedItem = DeniedOperation.Write;
                Click(window, "Review draft");
                Require(confirm.IsEnabled && !string.IsNullOrEmpty(Find<TextBox>("DraftReview").Text),
                    "The embedded deny event did not produce a real draft preview.");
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
                Require(new[] { "QueryStatus", "CoverageText", "PageText", "ExportStatus", "CandidateStatus", "DraftStatus" }
                    .All(name => string.IsNullOrEmpty(Find<TextBlock>(name).Text)) &&
                    string.IsNullOrEmpty(Find<TextBox>("DraftReview").Text) &&
                    string.IsNullOrEmpty(Find<TextBox>("RowDetails").Text) && saves == 0,
                    $"{input} retained action status or row details, or saved a draft.");
            }

            var transport = new LateHuntingTransport();
            // Replace the fixture client in this editor only so the normal Run query path uses the gated transport.
            var fixtureClient = typeof(HuntingEditor).GetField("fixtures",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("The Hunting editor's fixture client was not found.");
            fixtureClient.SetValue(editor, new GraphHuntingClient(transport));

            var cancel = Find<Button>("CancelButton");
            var status = Find<TextBlock>("QueryStatus");
            Require(!cancel.IsEnabled, "Cancellation was enabled before the query started.");
            Click(window, "Run query");
            var token = await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(cancel.IsEnabled && !query.IsEnabled && !interval.IsEnabled && !run.IsEnabled &&
                !token.IsCancellationRequested, "The in-flight query did not expose the expected busy state.");

            query.Text += "\n// changed while the transport was in flight";
            Require(token.IsCancellationRequested && !run.IsEnabled && string.IsNullOrEmpty(status.Text),
                "Invalidating the query did not cancel the in-flight request and clear its status.");
            transport.ReleaseLateSuccess();
            await WaitFor(() => run.IsEnabled);

            Require(query.IsEnabled && interval.IsEnabled && !cancel.IsEnabled,
                "Finishing a superseded query did not restore the idle controls.");
            Require(!results.IsVisible && rows.ItemCount == 0 && rows.SelectedItem is null &&
                filterColumn.ItemCount == 0 && string.IsNullOrEmpty(Find<TextBox>("RowDetails").Text),
                "A superseded success published rows or result metadata.");
            Require(!csv.IsEnabled && !candidate.IsEnabled && !review.IsEnabled && !confirm.IsEnabled &&
                !save.IsEnabled && saves == 0, "A superseded success restored a result action.");
            Require(new[] { "QueryStatus", "CoverageText", "PageText", "ExportStatus", "CandidateStatus", "DraftStatus" }
                .All(name => string.IsNullOrEmpty(Find<TextBlock>(name).Text)) &&
                string.IsNullOrEmpty(Find<TextBox>("DraftReview").Text), "A superseded success published late status.");

            Click(window, "Discovery preset");
            Click(window, "Run query");
            await WaitFor(() => run.IsEnabled && results.IsVisible);
            Require(rows.ItemCount == 1 && status.Text?.Contains("Fresh fixture") == true,
                "A fresh query did not publish its own result after the superseded request finished.");
            rows.SelectedIndex = 0;
            Require(Find<TextBox>("RowDetails").Text?.Contains("fresh-device") == true,
                "A fresh query did not display its own row.");
            Console.WriteLine("UI_FIXTURE_OK HuntingQueryContext");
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
        var button = window.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, name));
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
        internal string? FailName { get; set; }
        internal bool BlockRollback { get; set; }
        internal bool ReplaceFirstOutput { get; set; }
        internal bool RemoveFirstOutput { get; set; }
        internal static readonly byte[] ThirdPartyBytes = [0x33, 0x00, 0x80, 0xFF];
        internal bool FirstPublicationObserved { get; private set; }

        internal void Move(string source, string destination)
        {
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
                var replacement = Path.Combine(directory, "third-party.xml");
                File.WriteAllBytes(replacement, ThirdPartyBytes);
                File.Move(replacement, firstOutput, overwrite: true);
            }
            if (RemoveFirstOutput)
                File.Delete(firstOutput);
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

        internal Task<string?> Save(FilePickerSaveOptions options) => Task.FromResult(Destinations.Dequeue());
    }
}
