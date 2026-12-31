using System.Xml.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.VisualTree;
using DeviceControl.Desktop;
using DeviceControl.Desktop.Policies;
using DeviceControl.Formats.MacOS;
using DeviceControl.Projects;

internal sealed partial class FixtureApp
{
    private static async Task ExercisePolicyWorkingCopy(IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window, ScriptedPicker pickers, string root)
    {
        var path = Path.Combine(root, "policy-working-copy.dcproject");
        var setup = new ProjectSession();
        setup.Create(path, "Policy working copies");
        var workflows = new OfflinePolicies(setup);
        const string xmlDeclaration = "<?xml version=\"1.0\"?>\r\n";
        var windows = workflows.Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair, "Windows original",
            xmlDeclaration + "<!-- Group source -->\r\n" + WindowsGroups, xmlDeclaration + WindowsRules + "\r\n");
        var invalid = workflows.Import(Platform.Windows, PolicyFileFormat.WindowsXmlPair, "Invalid original",
            WindowsGroups, WindowsRules.Replace("<AccessMask>18", "<AccessMask>0"));
        var macJson = workflows.Import(Platform.MacOS, PolicyFileFormat.MacJson, "macOS JSON original",
            MacJson + "\r\n", null);
        var profile = MacMobileConfig.Create(MacPolicy.Import(MacJson), "example.synthetic.copy", "macOS profile");
        var macProfile = workflows.Import(Platform.MacOS, PolicyFileFormat.MacMobileConfig, "macOS profile original",
            profile.Export() + "\r\n", null);
        var draft = new ProjectDenyDraft(windows.Id, "{33333333-3333-4333-8333-333333333333}", "Synthetic Windows rule",
            "Write", "SerialNumber", "123", null, "Fixture", 1, 0, 0)
        {
            Provenance = new(OfflinePolicies.PolicyDigest(windows), new string('A', 64))
        };
        var project = setup.RequireProject();
        var unreadableXml = windows with { Id = Guid.NewGuid(), Name = "Unreadable XML", Primary = "<Groups>" };
        var unreadableJson = macJson with { Id = Guid.NewGuid(), Name = "Unreadable JSON", Primary = "{" };
        setup.Update(project with
        {
            Policies = project.Policies.Add(unreadableXml).Add(unreadableJson),
            DenyDrafts = [draft]
        });
        setup.Save();
        var originalFile = File.ReadAllBytes(path);

        pickers.OpenPath = path;
        Click(window, "_Open project");
        await WaitFor(() => Status(window, $"Opened {Path.GetFileName(path)}"));
        window.SelectPlatform(Platform.Windows);
        window.SelectView(1);
        var before = window.Session.RequireProject();
        var view = window.ActiveView!;
        var chooser = view.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => AutomationProperties.GetName(box) == "Project policy");
        var create = view.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, "Create working copy"));
        var compare = view.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Compare"));
        SelectPolicy(invalid);
        Require(!create.IsEnabled && !compare.IsEnabled, "An invalid policy offered a working copy or comparison.");
        SelectPolicy(windows);
        Require(!compare.IsEnabled, "A Windows policy with only unreadable or invalid peers offered comparison.");
        Require(!Status(window, "Review the full XML in"), "Ordinary XML comments triggered a document warning.");
        var policyWithExtension = windows with { Primary = windows.Primary.Replace("<Groups>",
            "<Groups vendor='fixture-private-attribute'>") };
        window.Session.Update(before with { Policies = before.Policies.Replace(windows, policyWithExtension) });
        window.RefreshContext();
        Require(Status(window, "Review the full XML in Groups.xml.") && !Status(window, "fixture-private-attribute") &&
            view.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Export handoff")).IsEnabled,
            "The policy view did not show the affected source file or incorrectly blocked the handoff.");
        window.Session.Update(before);
        window.RefreshContext();
        Require(!Status(window, "Review the full XML in"), "The document warning was retained after the policy changed.");

        await ApplyUnchangedEdit(windows);
        await ApplyUnchangedEdit(macJson);
        await ApplyUnchangedEdit(macProfile);
        window.SelectPlatform(Platform.Windows);
        SelectPolicy(windows);

        var dialog = await OpenCopy();
        LabelInput(dialog).Text = "Discard this label";
        Click(dialog, "Cancel");
        await WaitFor(() => !dialog.IsVisible);
        Require(ReferenceEquals(window.Session.Current, before) && !window.Session.IsDirty &&
            originalFile.SequenceEqual(File.ReadAllBytes(path)), "Cancelling a working copy changed the project.");

        dialog = await OpenCopy();
        SelectPolicy(invalid);
        Click(dialog, "Create copy");
        await WaitFor(() => Status(window, "project or selected policy changed"));
        Require(ReferenceEquals(window.Session.Current, before), "A stale policy selection created a working copy.");
        SelectPolicy(windows);

        dialog = await OpenCopy();
        window.Session.Open(path);
        Click(dialog, "Create copy");
        await WaitFor(() => !dialog.IsVisible && Status(window, "project or selected policy changed"));
        Require(!window.Session.IsDirty && window.Session.RequireProject().Policies.SequenceEqual(before.Policies),
            "Reopening the project allowed a stale working-copy dialog to write.");
        window.RefreshContext();

        var windowsCopy = await Copy(windows);
        Click(window, "Compare");
        await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Compare policies"));
        var comparison = desktop.Windows.Single(candidate => candidate.Title == "Compare policies");
        var baselines = comparison.GetVisualDescendants().OfType<ComboBox>().Single();
        var eligible = baselines.Items.OfType<OfflinePolicies.PolicyChoice>().Single();
        Require(eligible.Policy == windows, "An unreadable or invalid Windows baseline was listed.");
        baselines.SelectedItem = eligible;
        Require(comparison.GetVisualDescendants().OfType<TextBox>().Any(box => box.Text == "The exported policy files match."),
            "The original was unavailable as a matching comparison baseline.");
        Click(comparison, "Close");

        var withCopy = window.Session.RequireProject();
        var search = view.GetVisualDescendants().OfType<TextBox>()
            .Single(box => box.PlaceholderText == "Search policy groups and rules");
        window.Session.Update(withCopy with { Policies = withCopy.Policies.Replace(windows, windows with { Primary = "<Groups>" }) });
        Click(window, "Compare");
        Require(!desktop.Windows.Any(dialog => dialog.Title == "Compare policies"),
            "Compare opened with a baseline that became unreadable after policy selection.");
        search.Text = "First";
        await WaitFor(() => !compare.IsEnabled);
        window.Session.Update(withCopy);
        search.Text = "";
        await WaitFor(() => compare.IsEnabled);

        await RenameSelectedItem("Group · First · ", "Edited working group");
        var edited = window.Session.RequireProject().Policies.Single(policy => policy.Id == windowsCopy.Id);
        Require(edited.Primary.Contains("Edited working group", StringComparison.Ordinal) && edited.Secondary == windowsCopy.Secondary,
            "Editing a Windows group failed to preserve the exact Rules XML in its working copy.");

        var rulesCopy = await Copy(windows, "Rules working copy");
        await RenameSelectedItem("Rule · Synthetic Windows rule · ", "Edited working rule");
        var editedRules = window.Session.RequireProject().Policies.Single(policy => policy.Id == rulesCopy.Id);
        Require(editedRules.Secondary?.Contains("Edited working rule", StringComparison.Ordinal) == true &&
            editedRules.Primary == rulesCopy.Primary,
            "Editing a Windows rule failed to preserve the exact Groups XML in its working copy.");
        Require(window.Session.RequireProject().Policies.Single(policy => policy.Id == windows.Id) == windows,
            "Editing a working copy changed the original Windows policy.");

        var withSourceEdit = editedRules with
        {
            Primary = editedRules.Primary.Replace("</Groups>", """
                <Group Id="{66666666-6666-4666-8666-666666666666}"><Name>Added comparison group</Name>
                  <MatchType>MatchAny</MatchType><DescriptorIdList><PrimaryId>RemovableMediaDevices</PrimaryId></DescriptorIdList>
                </Group></Groups>
                """),
            Secondary = editedRules.Secondary!.Replace("<Options>0</Options>", "<Options>4</Options>")
        };
        var sourceProject = window.Session.RequireProject();
        window.Session.Update(sourceProject with { Policies = sourceProject.Policies.Replace(editedRules, withSourceEdit) });
        window.RefreshContext();
        SelectPolicy(withSourceEdit);
        Click(window, "Compare");
        await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Compare policies"));
        comparison = desktop.Windows.Single(candidate => candidate.Title == "Compare policies");
        baselines = comparison.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => AutomationProperties.GetName(box) == "Baseline policy");
        baselines.SelectedItem = baselines.Items.OfType<OfflinePolicies.PolicyChoice>().Single(choice => choice.Policy == windows);
        Require(comparison.GetVisualDescendants().OfType<TextBox>().Any(box => box.Text?.Contains("Name: Synthetic Windows rule → Edited working rule", StringComparison.Ordinal) == true),
            "The summary did not retain the inspected name change.");
        var reviewTabs = comparison.GetVisualDescendants().OfType<TabControl>().SingleOrDefault();
        Require(reviewTabs is not null, "Compare did not provide access to the full source of the changed rule.");
        reviewTabs!.SelectedIndex = 1;
        await WaitFor(() => comparison.GetVisualDescendants().OfType<TextBox>().Count(box => box.IsEffectivelyVisible &&
            box.Bounds.Width > 0 && box.Bounds.Height > 0 &&
            AutomationProperties.GetName(box) is "Baseline source" or "Candidate source") == 2);
        var changedItems = comparison.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => AutomationProperties.GetName(box) == "Policy source selection");
        changedItems.SelectedItem = changedItems.Items.Cast<object>()
            .Single(choice => choice.ToString()!.StartsWith("Modified · Rule · ", StringComparison.Ordinal));
        var baselineSource = comparison.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Baseline source");
        var candidateSource = comparison.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Candidate source");
        Require(baselineSource.IsReadOnly && candidateSource.IsReadOnly &&
            baselineSource.Text?.Contains("<Options>0</Options>", StringComparison.Ordinal) == true &&
            candidateSource.Text?.Contains("<Options>4</Options>", StringComparison.Ordinal) == true,
            "Compare did not show both versions of the uninspected options change as read-only source.");
        changedItems.SelectedItem = changedItems.Items.Cast<object>()
            .Single(choice => choice.ToString()!.StartsWith("Added · Group · ", StringComparison.Ordinal));
        Require(baselineSource.Text == "Item absent from baseline." &&
            candidateSource.Text?.Contains("Added comparison group", StringComparison.Ordinal) == true,
            "Switching items did not show that the group was absent from the baseline.");
        Require(comparison.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, "Export compared handoff")).IsEnabled,
            "Reviewing changed item source disabled the compared handoff.");
        baselines.SelectedIndex = -1;
        Require(reviewTabs.SelectedIndex == 0 && baselineSource.Text == "" && candidateSource.Text == "",
            "Clearing the baseline left stale item source available.");
        Click(comparison, "Close");
        await WaitFor(() => !comparison.IsVisible);

        SelectPolicy(windows);
        Require(Status(window, "Legacy Groups root"), "The legacy Groups warning was missing.");
        Click(window, "Create PolicyGroups copy");
        await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Create PolicyGroups copy"));
        var conversionDialog = desktop.Windows.Single(candidate => candidate.Title == "Create PolicyGroups copy");
        Click(conversionDialog, "Cancel");
        await WaitFor(() => !conversionDialog.IsVisible);
        Require(window.Session.RequireProject().Policies.Count(policy => policy.Name.Contains("PolicyGroups copy")) == 0,
            "Cancelling the conversion created a copy.");
        Click(window, "Create PolicyGroups copy");
        await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Create PolicyGroups copy"));
        conversionDialog = desktop.Windows.Single(candidate => candidate.Title == "Create PolicyGroups copy");
        Click(conversionDialog, "Create copy");
        await WaitFor(() => chooser.SelectedItem is OfflinePolicies.PolicyChoice choice && choice.Policy.Name == "Windows original (PolicyGroups copy)");
        var converted = ((OfflinePolicies.PolicyChoice)chooser.SelectedItem!).Policy;
        var originalGroups = XDocument.Parse(windows.Primary);
        originalGroups.Root!.Name = "PolicyGroups";
        Require(converted.Id != windows.Id && converted.Secondary == windows.Secondary &&
            XNode.DeepEquals(originalGroups, XDocument.Parse(converted.Primary)) &&
            window.Session.RequireProject().Policies.Single(policy => policy.Id == windows.Id) == windows &&
            !Status(window, "Legacy Groups root"),
            "Conversion changed the original, Rules XML, or group contents beyond the root.");
        await ReviewChangedFile(windows, converted, "Groups.xml");

        window.SelectPlatform(Platform.MacOS);
        SelectPolicy(macJson);
        Require(!compare.IsEnabled, "An unreadable JSON policy or a valid profile was offered as a JSON baseline.");
        var macJsonCopy = await Copy(macJson);
        Click(window, "Compare");
        await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Compare policies"));
        comparison = desktop.Windows.Single(candidate => candidate.Title == "Compare policies");
        baselines = comparison.GetVisualDescendants().OfType<ComboBox>().Single();
        Require(baselines.Items.OfType<OfflinePolicies.PolicyChoice>().Single().Policy == macJson,
            "An unreadable JSON policy or a policy in a different format appeared in JSON comparison.");
        Click(comparison, "Close");
        await WaitFor(() => !comparison.IsVisible);
        var changedSettings = macJsonCopy with
        {
            Primary = macJsonCopy.Primary.Replace("\"defaultEnforcement\": \"allow\"", "\"defaultEnforcement\": \"deny\"")
        };
        var settingsProject = window.Session.RequireProject();
        window.Session.Update(settingsProject with { Policies = settingsProject.Policies.Replace(macJsonCopy, changedSettings) });
        window.RefreshContext();
        await ReviewChangedFile(macJson, changedSettings, "DeviceControl.json");
        await Copy(macProfile);
        window.Session.Save();
        var reopened = new ProjectStore(path).Load().Project;
        var current = window.Session.RequireProject();
        Require(reopened.Policies.SequenceEqual(current.Policies) && reopened.DenyDrafts.SequenceEqual([draft]),
            "Working copies or the original review association did not survive reopening.");
        Console.WriteLine("UI_FIXTURE_OK PolicyWorkingCopy Windows XML, macOS JSON and mobileconfig, selection, comparison, edits, cancellation and stale context");

        void SelectPolicy(ProjectPolicy policy) =>
            chooser.SelectedItem = chooser.Items.OfType<OfflinePolicies.PolicyChoice>().Single(choice => choice.Policy == policy);

        async Task ReviewChangedFile(ProjectPolicy baseline, ProjectPolicy candidate, string fileName)
        {
            SelectPolicy(candidate);
            Click(window, "Compare");
            await WaitFor(() => desktop.Windows.Any(dialog => dialog.Title == "Compare policies"));
            var dialog = desktop.Windows.Single(dialog => dialog.Title == "Compare policies");
            var baselinePicker = dialog.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => AutomationProperties.GetName(box) == "Baseline policy");
            baselinePicker.SelectedItem = baselinePicker.Items.OfType<OfflinePolicies.PolicyChoice>().Single(choice => choice.Policy == baseline);
            Require(dialog.GetVisualDescendants().OfType<TextBox>().Any(box => box.Text?.Contains(
                "The exported files differ outside the group and rule summaries.", StringComparison.Ordinal) == true),
                "The comparison did not report a document-only difference.");
            var tabs = dialog.GetVisualDescendants().OfType<TabControl>().Single();
            Require(tabs.Items.OfType<TabItem>().ElementAt(1).IsEnabled,
                "Compare did not offer source review for a document-only difference.");
            tabs.SelectedIndex = 1;
            await WaitFor(() => dialog.GetVisualDescendants().OfType<TextBox>().Count(box => box.IsEffectivelyVisible &&
                AutomationProperties.GetName(box) is "Baseline source" or "Candidate source") == 2);
            var sourcePicker = dialog.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => AutomationProperties.GetName(box) == "Policy source selection");
            var sourceBoxes = dialog.GetVisualDescendants().OfType<TextBox>().ToArray();
            var beforeFile = sourceBoxes.Single(box => AutomationProperties.GetName(box) == "Baseline source");
            var afterFile = sourceBoxes.Single(box => AutomationProperties.GetName(box) == "Candidate source");
            Require(Equals(sourcePicker.Items.Cast<object>().Single().ToString(), $"File · {fileName}") &&
                beforeFile.Text == ExportedFile(baseline, fileName) && afterFile.Text == ExportedFile(candidate, fileName),
                "Compare did not show the exact exports of the changed file on each side.");
            Click(dialog, "Close");
            await WaitFor(() => !dialog.IsVisible);

            static string ExportedFile(ProjectPolicy policy, string name)
            {
                var editor = OfflinePolicies.Read(policy);
                return editor.Export(editor.Report.Format!.Value).Single(file => file.Name == name).Text;
            }
        }

        async Task ApplyUnchangedEdit(ProjectPolicy source)
        {
            window.SelectPlatform(source.Platform);
            SelectPolicy(source);
            var list = view.GetVisualDescendants().OfType<ListBox>().Single();
            list.SelectedItem = list.Items.Cast<object>().First(item =>
                item.ToString()!.StartsWith("Rule · ", StringComparison.Ordinal));
            Click(window, "Edit selected item");
            await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Edit policy item"));
            var dialog = desktop.Windows.Single(candidate => candidate.Title == "Edit policy item");
            if (source.Platform == Platform.Windows)
            {
                var advanced = dialog.GetVisualDescendants().OfType<Expander>()
                    .Single(section => Equals(section.Header, "Advanced included group IDs"));
                advanced.IsExpanded = true;
                var references = (TextBox)advanced.Content!;
                references.Text = references.Text + ",\n";
            }
            const string pending = "Applying fixture policy edit.";
            window.Report(pending);
            Click(dialog, "Apply");
            await WaitFor(() => !dialog.IsVisible && window.StatusText != pending);
            Require(ReferenceEquals(window.Session.Current, before) && !window.Session.IsDirty &&
                window.Session.RequireProject().Policies.Contains(source) && originalFile.SequenceEqual(File.ReadAllBytes(path)) &&
                window.StatusText == "No policy changes to apply.",
                $"Applying an unchanged {source.Format} edit modified the project or policy payload.");
        }

        async Task RenameSelectedItem(string prefix, string name)
        {
            var items = view.GetVisualDescendants().OfType<ListBox>().Single();
            items.SelectedItem = items.Items.Cast<object>().Single(item => item.ToString()!.StartsWith(prefix, StringComparison.Ordinal));
            Click(window, "Edit selected item");
            await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Edit policy item"));
            var dialog = desktop.Windows.Single(candidate => candidate.Title == "Edit policy item");
            dialog.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "Name").Text = name;
            window.Report("Editing policy fixture.");
            Click(dialog, "Apply");
            await WaitFor(() => Status(window, "Policy item updated"));
        }

        async Task<Window> OpenCopy()
        {
            Click(window, "Create working copy");
            await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == "Create policy working copy"));
            return desktop.Windows.Single(candidate => candidate.Title == "Create policy working copy");
        }

        async Task<ProjectPolicy> Copy(ProjectPolicy source, string? label = null)
        {
            SelectPolicy(source);
            var copyDialog = await OpenCopy();
            var input = LabelInput(copyDialog);
            Require(input.Text == $"{source.Name} (working copy)", "The suggested label did not identify the original.");
            var name = label ?? $"Candidate for {source.Name}";
            input.Text = name;
            Click(copyDialog, "Create copy");
            await WaitFor(() => chooser.SelectedItem is OfflinePolicies.PolicyChoice choice && choice.Policy.Name == name);
            var copy = ((OfflinePolicies.PolicyChoice)chooser.SelectedItem!).Policy;
            var project = window.Session.RequireProject();
            Require(copy.Id != source.Id && copy == (source with { Id = copy.Id, Name = name }) &&
                project.Policies.Single(policy => policy.Id == source.Id) == source &&
                project.DenyDrafts.SequenceEqual([draft]), "Working copy changed a payload, format, original, or review association.");
            return copy;
        }

        static TextBox LabelInput(Window dialog) => dialog.GetVisualDescendants().OfType<TextBox>().Single();
    }
}
