using System.Text.Json.Nodes;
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
    private static void ExerciseMacStarterExport()
    {
        var root = CreateFixtureDirectory("device-control-mac-starter-");
        var session = new ProjectSession();
        try
        {
            session.Create(Path.Combine(root, "starter.dcproject"), "Starter export");
            var workflows = new OfflinePolicies(session);
            var starter = workflows.CreateMacStarter();
            AssertMacStarter(starter);
            var editor = OfflinePolicies.Read(starter);
            var folder = new PolicyHandoff(new PolicyExport()).Publish(root, starter, editor);
            Require(File.ReadAllText(Path.Combine(folder, "DeviceControl.json")) == starter.Primary &&
                File.ReadAllText(Path.Combine(folder, PolicyHandoff.ReportName)).Contains(
                    "macOS default enforcement: Allow", StringComparison.Ordinal),
                "The standalone starter handoff omitted the generated JSON or default enforcement.");

            var profile = MacMobileConfig.Create(MacPolicy.Import(starter.Primary), "example.synthetic.inventory", "Fixture profile").Export();
            var profilePolicy = workflows.Import(Platform.MacOS, PolicyFileFormat.MacMobileConfig, "Fixture profile", profile, null);
            var match = UsbInventoryMatch.FromIdentifiers("a1b2", "c3d4", "Device-01")!;
            var groupId = workflows.AddInventoryGroup(profilePolicy, "Selected device", match);
            var updated = session.RequireProject().Policies.Single(policy => policy.Id == profilePolicy.Id);
            var updatedMac = MacMobileConfig.Import(updated.Primary).Policy.Snapshot();
            AssertMacInventoryGroup(updatedMac, groupId);
            Require(JsonNode.DeepEquals(updatedMac["rules"], JsonNode.Parse(starter.Primary)!["rules"]) &&
                XNode.DeepEquals(WithoutEmbeddedPolicy(profile), WithoutEmbeddedPolicy(updated.Primary)),
                "Adding a mobileconfig group changed the rule or unrelated profile settings.");
        }
        finally
        {
            session.Close();
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("UI_FIXTURE_OK MacStarterExport");

        static XDocument WithoutEmbeddedPolicy(string xml)
        {
            var document = XDocument.Parse(xml);
            document.Descendants("key").Single(key => key.Value == "policy").ElementsAfterSelf().First().Value = "";
            return document;
        }
    }

    private static async Task ExerciseMacStarter(IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window, ScriptedPicker pickers, string root)
    {
        var path = Path.Combine(root, "mac-starter.dcproject");
        var setup = new ProjectSession();
        setup.Create(path, "macOS starter");
        setup.Update(setup.RequireProject() with
        {
            Inventory =
            [
                new(Guid.NewGuid(), "Fixture USB", "a1b2", "c3d4", "Device-01"),
                new(Guid.NewGuid(), "Missing serial", "a1b2", "c3d4")
            ]
        });
        setup.Save();
        setup.Close();
        pickers.OpenPath = path;
        Click(window, "_Open project");
        await WaitFor(() => Status(window, $"Opened {Path.GetFileName(path)}"));
        window.SelectPlatform(Platform.MacOS);
        window.SelectView(1);
        var before = window.Session.RequireProject();
        var dialog = await OpenDialog("Create macOS JSON starter", "macOS starter policy");
        Require(Status(dialog, "entire removable-media device class") &&
            Status(dialog, "unmatched operations to Allow"), "The starter did not show scope and default enforcement.");
        Click(dialog, "Cancel");
        await WaitFor(() => !dialog.IsVisible);
        Require(ReferenceEquals(window.Session.Current, before), "Canceling the starter changed the project.");

        dialog = await OpenDialog("Create macOS JSON starter", "macOS starter policy");
        window.Session.Open(path);
        Click(dialog, "Create starter");
        await WaitFor(() => Status(window, "project or platform changed"));
        Require(window.Session.RequireProject().Policies.IsEmpty, "A stale starter dialog changed the project.");
        window.RefreshContext();

        dialog = await OpenDialog("Create macOS JSON starter", "macOS starter policy");
        Click(dialog, "Create starter");
        await WaitFor(() => Status(window, "macOS starter selected"));
        var baseline = window.Session.RequireProject().Policies.Single();
        AssertMacStarter(baseline);

        dialog = await OpenDialog("Create working copy", "Create policy working copy");
        Click(dialog, "Create copy");
        await WaitFor(() => Status(window, "Working copy selected"));
        var copy = window.Session.RequireProject().Policies.Single(policy => policy.Id != baseline.Id);
        dialog = await OpenDialog("Create group from inventory", "Create group from inventory");
        var inventory = dialog.GetVisualDescendants().OfType<ComboBox>().Single();
        var createGroup = dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Create group"));
        inventory.SelectedIndex = 1;
        Require(!createGroup.IsEnabled, "A macOS inventory device without a serial could create a group.");
        inventory.SelectedIndex = 0;
        Require(createGroup.IsEnabled && Status(dialog, "All conditions must match") &&
            Status(dialog, "USB vendor ID: A1B2") && Status(dialog, "USB product ID: C3D4") && Status(dialog, "Device-01"),
            "The macOS group preview did not show all literal identifiers.");
        Click(dialog, "Create group");
        await WaitFor(() => Status(window, "Policy group created"));
        var grouped = window.Session.RequireProject().Policies.Single(policy => policy.Id == copy.Id);
        var groupedJson = JsonNode.Parse(grouped.Primary)!;
        var groupId = (string)groupedJson["groups"]!.AsArray().Last()!["id"]!;
        AssertMacInventoryGroup(groupedJson, groupId);
        Require(JsonNode.DeepEquals(groupedJson["rules"], JsonNode.Parse(baseline.Primary)!["rules"]),
            "Creating the macOS inventory group silently changed rule scope.");
        var rows = window.ActiveView!.GetVisualDescendants().OfType<ListBox>().Single();
        rows.SelectedItem = rows.Items.Cast<object>().Single(row => row.ToString()!.StartsWith("Rule · ", StringComparison.Ordinal));
        dialog = await OpenDialog("Edit selected item", "Edit policy item");
        var includes = dialog.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => AutomationProperties.GetName(box) == "Included groups");
        includes.SelectedItem = includes.Items.OfType<PolicyItem>().Single(item => item.Id == groupId);
        Click(dialog, "Use only this group");
        Click(dialog, "Apply");
        await WaitFor(() => Status(window, "Policy item updated"));
        window.Session.Save();
        window.Session.Open(path);
        window.RefreshContext();
        var persisted = window.Session.RequireProject();
        Require(persisted.Policies.Contains(baseline), "Editing the working copy changed the starter.");
        var edited = persisted.Policies.Single(policy => policy.Id == copy.Id);
        Require((string?)JsonNode.Parse(edited.Primary)!["rules"]!.AsArray().Single()!["includeGroups"]!.AsArray().Single() == groupId,
            "The selected macOS inventory group did not replace the broad reference after save and reopen.");
        var policies = window.ActiveView!.GetVisualDescendants().OfType<ComboBox>()
            .Single(box => box.Items.OfType<OfflinePolicies.PolicyChoice>().Any());
        policies.SelectedItem = policies.Items.OfType<OfflinePolicies.PolicyChoice>().Single(choice => choice.Policy == edited);

        dialog = await OpenDialog("Compare", "Compare policies");
        var baselines = dialog.GetVisualDescendants().OfType<ComboBox>().Single();
        baselines.SelectedItem = baselines.Items.OfType<OfflinePolicies.PolicyChoice>().Single();
        var parent = Directory.CreateDirectory(Path.Combine(root, "mac-starter-handoff")).FullName;
        pickers.HandoffParent = parent;
        try
        {
            Click(dialog, "Export compared handoff");
            await WaitFor(() => Status(window, "Verified policy handoff"));
        }
        finally { pickers.HandoffParent = null; }
        var folder = Directory.GetDirectories(parent, "Policy-handoff-*").Single();
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, PolicyHandoff.ManifestName)))!;
        Require((string?)manifest["baselineRevision"] == OfflinePolicies.PolicyDigest(baseline) &&
            (string?)manifest["policyRevision"] == OfflinePolicies.PolicyDigest(edited) &&
            File.ReadAllText(Path.Combine(folder, "DeviceControl.json")) == edited.Primary,
            "The compared starter handoff did not match the two saved revisions.");
        Console.WriteLine($"DESKTOP_UI_OK macOS starter scope, cancellation, save and compared handoff. {folder}");

        async Task<Window> OpenDialog(string action, string title)
        {
            await WaitFor(() => window.GetVisualDescendants().OfType<Button>()
                .Any(button => button.IsEffectivelyVisible && Equals(button.Content, action)));
            Click(window, action);
            await WaitFor(() => desktop.Windows.Any(candidate => candidate.Title == title && candidate.IsVisible));
            return desktop.Windows.Single(candidate => candidate.Title == title && candidate.IsVisible);
        }
    }

    private static void AssertMacInventoryGroup(JsonNode policy, string groupId)
    {
        var query = policy["groups"]!.AsArray().Single(group => (string?)group!["id"] == groupId)!["query"]!;
        var clauses = query["clauses"]!.AsArray().ToDictionary(clause => (string)clause!["$type"]!, clause => (string)clause!["value"]!);
        Require((string?)query["$type"] == "all" && clauses.Count == 4 &&
            clauses["primaryId"] == "removable_media_devices" && clauses["vendorId"] == "A1B2" &&
            clauses["productId"] == "C3D4" && clauses["serialNumber"] == "Device-01",
            "The policy group did not require all four literal macOS device conditions.");
    }

    private static void AssertMacStarter(ProjectPolicy starter)
    {
        var json = JsonNode.Parse(starter.Primary)!;
        var group = json["groups"]!.AsArray().Single()!;
        var rule = json["rules"]!.AsArray().Single()!;
        var entry = rule["entries"]!.AsArray().Single()!;
        Require(starter.Platform == Platform.MacOS && starter.Format == nameof(PolicyFileFormat.MacJson) &&
            starter.Secondary is null && OfflinePolicies.Read(starter).Report.CanExport &&
            (string?)group["query"]!["clauses"]!.AsArray().Single()!["value"] == "removable_media_devices" &&
            (string?)group["id"] == (string?)rule["includeGroups"]!.AsArray().Single() &&
            (string?)entry["enforcement"]!["$type"] == "deny" &&
            (string?)entry["access"]!.AsArray().Single() == "write" &&
            (bool?)json["settings"]!["features"]!["removableMedia"]!["disable"] == false &&
            (string?)json["settings"]!["global"]!["defaultEnforcement"] == "allow",
            "The generated macOS JSON did not match the advertised scope, operation or defaults.");
    }
}
