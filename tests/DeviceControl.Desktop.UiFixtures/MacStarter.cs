using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.VisualTree;
using DeviceControl.Desktop;
using DeviceControl.Desktop.Policies;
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
            var starter = new OfflinePolicies(session).CreateMacStarter();
            AssertMacStarter(starter);
            var editor = OfflinePolicies.Read(starter);
            var folder = new PolicyHandoff(new PolicyExport()).Publish(root, starter, editor);
            Require(File.ReadAllText(Path.Combine(folder, "DeviceControl.json")) == starter.Primary &&
                File.ReadAllText(Path.Combine(folder, PolicyHandoff.ReportName)).Contains(
                    "macOS default enforcement: Allow", StringComparison.Ordinal),
                "The standalone starter handoff omitted the generated JSON or default enforcement.");
        }
        finally
        {
            session.Close();
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("UI_FIXTURE_OK MacStarterExport");
    }

    private static async Task ExerciseMacStarter(IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window, ScriptedPicker pickers, string root)
    {
        var path = Path.Combine(root, "mac-starter.dcproject");
        var setup = new ProjectSession();
        setup.Create(path, "macOS starter");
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
        var rows = window.ActiveView!.GetVisualDescendants().OfType<ListBox>().Single();
        rows.SelectedItem = rows.Items.Cast<object>().Single(row => row.ToString()!.StartsWith("Rule · ", StringComparison.Ordinal));
        dialog = await OpenDialog("Edit selected item", "Edit policy item");
        dialog.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "Name").Text = "Reviewed write block";
        Click(dialog, "Apply");
        await WaitFor(() => Status(window, "Policy item updated"));
        window.Session.Save();
        window.Session.Open(path);
        window.RefreshContext();
        var persisted = window.Session.RequireProject();
        Require(persisted.Policies.Contains(baseline), "Editing the working copy changed the starter.");
        var edited = persisted.Policies.Single(policy => policy.Id == copy.Id);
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
