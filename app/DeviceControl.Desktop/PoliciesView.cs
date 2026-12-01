using Avalonia.Controls;
using Avalonia.Platform.Storage;
using DeviceControl.Desktop.Policies;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed class PoliciesView : UserControl
{
    private readonly MainWindow owner;
    private readonly ProjectSession session;
    private readonly OfflinePolicies workflows;
    private readonly PolicyExport policyExport;
    private readonly ComboBox policies = new();
    private readonly ComboBox formats = new();
    private readonly TextBox search = Ui.Input("Search policy groups and rules");
    private readonly ListBox items = new();
    private readonly TextBlock diagnostics = Ui.Text("");
    private readonly TextBlock payload = Ui.Text("");
    private readonly Button import;
    private readonly Button edit;
    private readonly Button export;
    private readonly Button drafts;
    private PolicyEditorService? editor;

    private ProjectPolicy? Policy => (policies.SelectedItem as PolicyChoice)?.Policy;
    private PolicyItem? Item => (items.SelectedItem as ItemChoice)?.Item;

    internal PoliciesView(MainWindow owner, ProjectSession session, OfflinePolicies workflows, PolicyExport policyExport)
    {
        this.owner = owner;
        this.session = session;
        this.workflows = workflows;
        this.policyExport = policyExport;
        import = Ui.Button("Import policy", () => owner.Run(Import));
        edit = Ui.Button("Edit selected item", () => owner.Run(Edit));
        export = Ui.Button("Export files", () => owner.Run(Export));
        drafts = Ui.Button("View reviewed drafts", () => owner.Run(ViewDrafts));
        var layout = new Grid { RowDefinitions = new("Auto,Auto,Auto,Auto,*"), RowSpacing = 10 };
        layout.Place(Ui.Actions(Ui.Stack(Ui.Text("Project policy"), policies),
            Ui.Stack(Ui.Text("Import format"), formats)), 0);
        layout.Place(Ui.Actions(import, edit, export, drafts), 1);
        layout.Place(diagnostics, 2);
        layout.Place(search, 3);
        var details = new Grid { ColumnDefinitions = new("2*,3*"), ColumnSpacing = 12 };
        details.Place(items, 0);
        details.Place(new ScrollViewer { Content = payload }, 0, 1);
        layout.Place(details, 4);
        Content = layout;

        policies.SelectionChanged += (_, _) => LoadPolicy();
        formats.SelectionChanged += (_, _) => UpdateButtons();
        items.SelectionChanged += (_, _) =>
        {
            payload.Text = Item is { } item ? editor?.Read(item).Payload ?? "" : "";
            UpdateButtons();
        };
        search.TextChanged += (_, _) => ShowItems();
    }

    internal void Refresh(Guid? selected = null)
    {
        selected ??= Policy?.Id;
        var choices = session.Current?.Policies.Where(policy => policy.Platform == owner.ActivePlatform)
            .Select(policy => new PolicyChoice(policy)).ToArray() ?? [];
        policies.ItemsSource = choices;
        policies.SelectedItem = choices.FirstOrDefault(choice => choice.Policy.Id == selected) ?? choices.FirstOrDefault();
        PolicyFileFormat[] supported = owner.ActivePlatform switch
        {
            Platform.Windows => [PolicyFileFormat.WindowsXmlPair],
            Platform.MacOS => [PolicyFileFormat.MacJson, PolicyFileFormat.MacMobileConfig],
            _ => []
        };
        if (formats.ItemsSource is not PolicyFileFormat[] current || !current.SequenceEqual(supported))
            formats.ItemsSource = supported;
        LoadPolicy();
    }

    private void LoadPolicy()
    {
        items.ItemsSource = null;
        editor = null;
        diagnostics.Text = "";
        try
        {
            if (Policy is { } policy)
            {
                editor = OfflinePolicies.Read(policy);
                diagnostics.Text = editor.Report.Diagnostics.Count == 0
                    ? $"{editor.Report.Groups} groups · {editor.Report.Rules} rules · Valid"
                    : string.Join(Environment.NewLine, editor.Report.Diagnostics.Take(4).Select(issue => issue.Message));
            }
        }
        catch (Exception error) { diagnostics.Text = Ui.Error(error); }
        ShowItems();
    }

    private void ShowItems()
    {
        items.ItemsSource = editor?.Search(search.Text).Select(item => new ItemChoice(item)).ToArray();
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        import.IsEnabled = session.Current is not null && formats.SelectedItem is PolicyFileFormat;
        edit.IsEnabled = Item is not null;
        export.IsEnabled = editor?.Report.CanExport == true;
        drafts.IsEnabled = Policy is { } policy && session.Current?.DenyDrafts.Any(draft => draft.PolicyId == policy.Id) == true;
    }

    private async Task Import()
    {
        if (formats.SelectedItem is not PolicyFileFormat format || owner.ActivePlatform is not { } platform)
            return;
        var primary = await Pick(format switch
        {
            PolicyFileFormat.WindowsXmlPair => "Choose Windows Groups XML",
            PolicyFileFormat.MacJson => "Choose macOS policy JSON",
            _ => "Choose macOS mobileconfig"
        });
        if (primary is null)
            return;
        string? secondary = null;
        if (format == PolicyFileFormat.WindowsXmlPair)
        {
            var rules = await Pick("Choose Windows Policy Rules XML");
            if (rules is null)
                return;
            secondary = rules.Value.Text;
        }
        var policy = workflows.Import(platform, format, primary.Value.Name, primary.Value.Text, secondary);
        owner.RefreshContext();
        Refresh(policy.Id);
        owner.Report("Policy imported into the local project. Save the project to keep it.");
    }

    private async Task<(string Name, string Text)?> Pick(string title)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new() { Title = title });
        if (files.Count == 0)
            return null;
        await using var stream = await files[0].OpenReadAsync();
        using var reader = new StreamReader(stream);
        return (files[0].Name, await reader.ReadToEndAsync());
    }

    private async Task Edit()
    {
        if (Policy is not { } policy || Item is not { } item || editor is null)
            return;
        var detail = editor.Read(item);
        var fields = new List<Ui.EditField>();
        if (detail.CanRename)
            fields.Add(new("Name", item.Name));
        if (detail.Include is not null)
            fields.Add(new("Included group IDs (comma or newline separated)", detail.Include, Multiline: true));
        if (detail.Exclude is not null)
            fields.Add(new("Excluded group IDs (comma or newline separated)", detail.Exclude, Multiline: true));
        if (fields.Count == 0)
            return;
        var values = await Ui.EditFields(owner, "Edit policy item", fields);
        if (values is null)
            return;
        var index = 0;
        workflows.Edit(policy, item, new(detail.CanRename ? values[index++] : item.Name,
            detail.Include is null ? null : values[index++], detail.Exclude is null ? null : values[index]));
        owner.RefreshContext();
        owner.Report("Policy item updated in the local project.");
    }

    private async Task Export()
    {
        if (editor?.Report.Format is not { } format)
            return;
        var files = editor.Export(format);
        var destinations = new List<PolicyExport.Destination>();
        foreach (var file in files)
        {
            var path = await owner.PickExportPath(new()
            {
                Title = $"Export {file.Name}",
                SuggestedFileName = file.Name
            });
            if (path is null)
            {
                owner.Report("Policy export canceled.");
                return;
            }
            destinations.Add(new(path, file.Text));
        }
        policyExport.Publish(destinations);
        owner.Report("Local policy files exported.");
    }

    private async Task ViewDrafts()
    {
        if (Policy is not { } policy)
            return;
        var list = new ListBox
        {
            ItemsSource = session.RequireProject().DenyDrafts.Where(draft => draft.PolicyId == policy.Id)
                .Select(draft => $"{draft.ObservedPolicyName} · {draft.RuleId} · {draft.Operation} · " +
                    $"{draft.IdentifierKind}: {draft.Identifier} {draft.Product} · " +
                    $"{draft.Source}, row {draft.RowNumber} · {draft.OtherMatches} other matches, " +
                    $"{draft.MissingIdentifiers} rows without comparable identifiers").ToArray()
        };
        var dialog = new Window { Title = "Local reviewed drafts", Width = 840, Height = 420, Content = list };
        await dialog.ShowDialog(owner);
    }

    private sealed record PolicyChoice(ProjectPolicy Policy)
    {
        public override string ToString() => Policy.Name;
    }

    private sealed record ItemChoice(PolicyItem Item)
    {
        public override string ToString() => Item.DisplayName;
    }
}
