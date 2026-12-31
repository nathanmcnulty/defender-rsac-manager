using System.Text.Json.Nodes;
using System.Xml.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.VisualTree;
using DeviceControl.Desktop;
using DeviceControl.Desktop.Policies;
using DeviceControl.Projects;

internal sealed partial class FixtureApp
{
    private static async Task ExerciseWindowsStarter(IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window, ScriptedPicker pickers, string root)
    {
        var path = Path.Combine(root, "windows-starter.dcproject");
        var setup = new ProjectSession();
        setup.Create(path, "Windows starter");
        setup.Update(setup.RequireProject() with
        {
            Inventory = [new(Guid.NewGuid(), "Fixture drive", "1234", "5678", "Fixture-01")]
        });
        setup.Save();

        pickers.OpenPath = path;
        Click(window, "_Open project");
        await WaitFor(() => Status(window, $"Opened {Path.GetFileName(path)}"));
        window.SelectPlatform(Platform.Windows);
        window.SelectView(1);
        var before = window.Session.RequireProject();
        var dialog = await OpenDialog("Create Windows starter", "Windows starter policy");
        Require(Status(dialog, "entire removable-media device class") && Status(dialog, "file-system writes"),
            "The starter did not disclose its scope.");
        Click(dialog, "Cancel");
        await WaitFor(() => !dialog.IsVisible);
        Require(ReferenceEquals(window.Session.Current, before), "Canceling the starter changed the project.");

        dialog = await OpenDialog("Create Windows starter", "Windows starter policy");
        window.Session.Open(path);
        Click(dialog, "Create starter");
        await WaitFor(() => Status(window, "project or platform changed"));
        Require(window.Session.RequireProject().Policies.IsEmpty, "A stale starter dialog changed the project.");
        window.RefreshContext();

        dialog = await OpenDialog("Create Windows starter", "Windows starter policy");
        Click(dialog, "Create starter");
        await WaitFor(() => Status(window, "Windows starter selected"));
        var baseline = window.Session.RequireProject().Policies.Single();
        var group = XElement.Parse(baseline.Primary).Elements("Group").Single();
        var rule = XElement.Parse(baseline.Secondary!).Elements("PolicyRule").Single();
        var entry = rule.Elements("Entry").Single();
        Require(OfflinePolicies.Read(baseline).Report.CanExport &&
            group.Element("DescriptorIdList")?.Elements().Single().Value == "RemovableMediaDevices" &&
            rule.Element("IncludedIdList")?.Elements().Single().Value == (string?)group.Attribute("Id") &&
            entry.Element("Type")?.Value == "Deny" && entry.Element("AccessMask")?.Value == "18",
            "The starter did not produce the documented group and write-only Deny entry.");

        dialog = await OpenDialog("Create working copy", "Create policy working copy");
        Click(dialog, "Create copy");
        await WaitFor(() => Status(window, "Working copy selected"));
        var copy = window.Session.RequireProject().Policies.Single(policy => policy.Id != baseline.Id);

        dialog = await OpenDialog("Create group from inventory", "Create group from inventory");
        dialog.GetVisualDescendants().OfType<ComboBox>().Single().SelectedIndex = 0;
        Click(dialog, "Create group");
        await WaitFor(() => Status(window, "Policy group created"));
        var withGroup = window.Session.RequireProject().Policies.Single(policy => policy.Id == copy.Id);
        Require(withGroup.Secondary == copy.Secondary && Status(window, "choose Edit selected item"),
            "Creating the group changed the rule or failed to show how to change its scope.");
        var editor = OfflinePolicies.Read(withGroup);
        var items = editor.Search(null);
        var narrowGroup = items.Single(item => item.Kind == PolicyItemKind.Group && item.Id != (string?)group.Attribute("Id"));
        var rows = window.ActiveView!.GetVisualDescendants().OfType<ListBox>().Single();
        rows.SelectedItem = rows.Items.Cast<object>().Single(row => row.ToString()!.StartsWith("Rule · ", StringComparison.Ordinal));
        dialog = await OpenDialog("Edit selected item", "Edit policy item");
        Require(Status(dialog, "match every included group and none of the excluded groups"),
            "The Windows rule editor did not explain how included and excluded groups affect scope.");
        var beforeReplacement = window.Session.RequireProject();
        ChooseReplacement(dialog);
        Require(ReferenceEquals(beforeReplacement, window.Session.Current),
            "Choosing the replacement changed the project before Apply.");
        Click(dialog, "Cancel");
        await WaitFor(() => !dialog.IsVisible);
        Require(ReferenceEquals(beforeReplacement, window.Session.Current), "Canceling changed the existing scope.");

        dialog = await OpenDialog("Edit selected item", "Edit policy item");
        ChooseReplacement(dialog);
        Click(dialog, "Apply");
        await WaitFor(() => Status(window, "Policy item updated"));
        window.Session.Save();
        window.Session.Open(path);
        window.RefreshContext();
        var persisted = window.Session.RequireProject();
        Require(persisted.Policies.Contains(baseline), "The edit changed the original starter.");
        var narrowed = persisted.Policies.Single(policy => policy.Id == copy.Id);
        Require(XElement.Parse(narrowed.Secondary!).Descendants("GroupId").Single().Value == narrowGroup.Id,
            "The narrowed rule did not survive save and reopen.");

        var chooser = window.ActiveView!.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => AutomationProperties.GetName(box) == "Project policy");
        chooser.SelectedItem = chooser.Items.OfType<OfflinePolicies.PolicyChoice>().Single(choice => choice.Policy == narrowed);
        dialog = await OpenDialog("Compare", "Compare policies");
        var baselines = dialog.GetVisualDescendants().OfType<ComboBox>().Single();
        baselines.SelectedItem = baselines.Items.OfType<OfflinePolicies.PolicyChoice>().Single();
        var handoffParent = Directory.CreateDirectory(Path.Combine(root, "windows-starter-handoff")).FullName;
        pickers.HandoffParent = handoffParent;
        try
        {
            Click(dialog, "Export compared handoff");
            await WaitFor(() => Status(window, "Verified policy handoff"));
        }
        finally { pickers.HandoffParent = null; }
        var folder = Directory.GetDirectories(handoffParent, "Policy-handoff-*").Single();
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, PolicyHandoff.ManifestName)))!;
        Require((string?)manifest["baselineRevision"] == OfflinePolicies.PolicyDigest(baseline),
            "The handoff lost its starter baseline.");
        Require(File.ReadAllText(Path.Combine(folder, PolicyHandoff.ReportName))
            .Contains("Included group references changed (1 added, 1 removed).", StringComparison.Ordinal),
            "The handoff did not describe the replaced rule scope.");
        Require(XNode.DeepEquals(XElement.Load(Path.Combine(folder, "Groups.xml")), XElement.Parse(narrowed.Primary)) &&
            XNode.DeepEquals(XElement.Load(Path.Combine(folder, "PolicyRules.xml")), XElement.Parse(narrowed.Secondary!)),
            "The exported XML did not match the reopened, narrowed policy.");
        Console.WriteLine($"DESKTOP_UI_OK Windows starter scope, cancellation, save and compared handoff. {folder}");

        void ChooseReplacement(Window edit)
        {
            var includes = edit.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => AutomationProperties.GetName(box) == "Included groups");
            var replace = edit.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, "Use only this group"));
            Require(!replace.IsEnabled, "The replacement control was enabled before a group was selected.");
            includes.SelectedItem = includes.Items.OfType<PolicyItem>().Single(item => item.Id == (string?)group.Attribute("Id"));
            Require(!replace.IsEnabled, "The existing sole group offered a redundant replacement.");
            includes.SelectedItem = includes.Items.OfType<PolicyItem>().Single(item => item.Id == narrowGroup.Id);
            Click(edit, "Use only this group");
        }

        async Task<Window> OpenDialog(string action, string title)
        {
            await WaitFor(() => window.GetVisualDescendants().OfType<Button>()
                .Any(button => button.IsEffectivelyVisible && Equals(button.Content, action)));
            Click(window, action);
            await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == title && candidate.IsVisible));
            return desktop.Windows.Single(candidate => candidate.Title == title && candidate.IsVisible);
        }
    }
}
