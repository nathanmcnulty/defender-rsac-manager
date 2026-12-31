using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using DeviceControl.Desktop.Policies;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed class PoliciesView : UserControl
{
    private const string ReadOnlyReason = "Read-only. The selected item has no editable fields.";

    private readonly MainWindow owner;
    private readonly ProjectSession session;
    private readonly OfflinePolicies workflows;
    private readonly PolicyExport policyExport;
    private readonly ComboBox policies = new() { PlaceholderText = "Select a policy", MinWidth = 160 };
    private readonly ComboBox formats = new() { PlaceholderText = "Choose a format", MinWidth = 160 };
    private readonly TextBox search = Ui.Input("Search policy groups and rules");
    private readonly ListBox items = new();
    private readonly TextBlock diagnosticStatus = Ui.Text("");
    private readonly TextBlock sourceReviewNote = Ui.Caption("");
    private readonly TextBlock macFeatureSettings = Ui.Caption("");
    private readonly TextBox diagnostics = new()
    {
        IsReadOnly = true, IsVisible = false, AcceptsReturn = true, MaxHeight = 150, TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock editReason = Ui.Caption(ReadOnlyReason);
    private readonly TextBlock detailHint = Ui.Caption("Select a group or rule to inspect its contents.");
    private readonly StackPanel inspection = new() { Spacing = 8 };
    private readonly TextBlock sourceHeading = Ui.Text("Source", 14, true);
    private readonly TextBlock sourceNote = Ui.Caption("Review the source for additional settings and conditions.");
    private readonly SelectableTextBlock payload = new() { TextWrapping = TextWrapping.Wrap, Focusable = true };
    private readonly SelectableTextBlock policyId = new() { Focusable = true, FontSize = 13 };
    private readonly Button label;
    private readonly Button import;
    private readonly Button starter;
    private readonly Button edit;
    private readonly Button workingCopy;
    private readonly Button policyGroupsCopy;
    private readonly Button addInventoryGroup;
    private readonly Button export;
    private readonly Button handoff;
    private readonly Button compare;
    private readonly Button drafts;
    private readonly Button remove;
    private readonly Button jumpToIssue;
    private readonly Button intune;
    private readonly Func<Task<Stream?>> openIntuneFixture;
    private readonly Func<string, Task<string?>>? pickPolicyPath;
    private bool previewInProgress;
    private bool refreshingPolicies;
    private long loadedInstance = -1;
    private Guid? loadedPolicy;
    private PolicyEditorService? editor;
    private (Project Project, ProjectPolicy Candidate)? comparisonContext;
    private OfflinePolicies.PolicyChoice[] comparisonBaselines = [];
    private PolicyDetail? selectedDetail;

    private OfflinePolicies.PolicyChoice? Choice => policies.SelectedItem as OfflinePolicies.PolicyChoice;
    private ProjectPolicy? Policy => Choice?.Policy;
    private PolicyItem? Item => (items.SelectedItem as ItemChoice)?.Item;

    internal PoliciesView(MainWindow owner, ProjectSession session, OfflinePolicies workflows, PolicyExport policyExport,
        Func<Task<Stream?>>? openIntuneFixture, Func<string, Task<string?>>? pickPolicyPath)
    {
        this.owner = owner;
        this.session = session;
        this.workflows = workflows;
        this.policyExport = policyExport;
        this.openIntuneFixture = openIntuneFixture ?? PickIntuneFixture;
        this.pickPolicyPath = pickPolicyPath;
        label = Ui.Button("Edit label", () => owner.Run(EditLabel));
        label.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom;
        import = Ui.Button("Import policy", () => owner.Run(Import));
        starter = Ui.Button("Create Windows starter", () => owner.Run(CreateStarter));
        intune = Ui.Button("Preview Intune fixture (offline)", () => owner.Run(PreviewIntune));
        edit = Ui.Button("Edit selected item", () => owner.Run(Edit));
        workingCopy = Ui.Button("Create working copy", () => owner.Run(() => CreateWorkingCopy()));
        policyGroupsCopy = Ui.Button("Create PolicyGroups copy", () => owner.Run(() => CreateWorkingCopy(usePolicyGroups: true)));
        policyGroupsCopy.Classes.Add("workspace-quiet");
        policyGroupsCopy.IsVisible = false;
        ToolTip.SetTip(workingCopy, "Create an independent local policy to edit and compare with the original.");
        addInventoryGroup = Ui.Button("Create group from inventory", () => owner.Run(AddInventoryGroup));
        ToolTip.SetTip(addInventoryGroup, "Add a removable-media group using an inventory device’s USB IDs and serial number.");
        export = Ui.Button("Export files", () => owner.Run(Export));
        handoff = Ui.Button("Export handoff", () => owner.Run(() => ExportHandoff()));
        compare = Ui.Button("Compare", () => owner.Run(() => Compare()));
        drafts = Ui.Button("View reviewed drafts", () => owner.Run(ViewDrafts));
        remove = Ui.Button("Remove invalid policy", () => owner.Run(RemoveInvalid));
        jumpToIssue = Ui.Button("Inspect affected item", JumpToIssue);
        jumpToIssue.Classes.Add("workspace-quiet");
        jumpToIssue.IsVisible = false;
        ToolTip.SetTip(jumpToIssue, "Place the caret in a diagnostic line to inspect that group or rule.");
        diagnostics.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.CaretIndexProperty)
                UpdateDiagnosticNavigation();
        };
        items.Classes.Add("workspace-list");
        ScrollViewer.SetHorizontalScrollBarVisibility(items, ScrollBarVisibility.Disabled);
        items.ItemTemplate = new FuncDataTemplate<ItemChoice>((choice, _) =>
        {
            if (choice is null)
                return new TextBlock();
            var item = choice.Item;
            var row = new Grid { ColumnDefinitions = new("48,*"), ColumnSpacing = 6 };
            row.Place(Ui.Caption(item.Kind.ToString()), 0);
            var name = Ui.Text(string.IsNullOrEmpty(item.Name) ? "(unnamed)" : item.Name, 15, true);
            name.TextWrapping = TextWrapping.NoWrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            row.Place(name, 0, 1);
            AutomationProperties.SetName(row, item.DisplayName);
            ToolTip.SetTip(row, item.DisplayName);
            return row;
        });
        handoff.Classes.Add("workspace-primary");
        foreach (var button in new[] { label, import, starter, edit, workingCopy, export, compare, drafts, intune, remove })
            button.Classes.Add("workspace-quiet");
        payload.FontFamily = new FontFamily("monospace");
        payload.FontSize = 13;
        var layout = new Grid { RowDefinitions = new("Auto,Auto,Auto,Auto,Auto,*"), RowSpacing = 9 };
        layout.Place(Ui.Text("Policies", 24, true), 0);
        var selectors = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 8 };
        policies.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        selectors.Place(Ui.Stack(Ui.Text("Project policy"), policies), 0);
        selectors.Place(label, 0, 1);
        selectors.Place(Ui.Stack(Ui.Text("Import format"), formats), 0, 2);
        layout.Place(selectors, 1);
        layout.Place(Ui.Actions(handoff, compare, workingCopy, export, import, starter, addInventoryGroup, drafts, intune, remove), 2);
        AutomationProperties.SetName(policies, "Project policy");
        AutomationProperties.SetName(formats, "Policy import format");
        formats.ItemTemplate = new FuncDataTemplate<PolicyFileFormat>((format, _) => Ui.Text(format switch
        {
            PolicyFileFormat.WindowsXmlPair => "Windows XML (Groups and PolicyRules)",
            PolicyFileFormat.MacJson => "macOS JSON",
            PolicyFileFormat.MacMobileConfig => "macOS configuration profile (.mobileconfig)",
            _ => format.ToString()
        }));
        AutomationProperties.SetName(diagnostics, "Policy diagnostics");
        ScrollViewer.SetVerticalScrollBarVisibility(diagnostics, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(policyId, "Local policy ID");
        AutomationProperties.SetName(payload, "Policy item ID and contents");
        sourceReviewNote.IsVisible = false;
        macFeatureSettings.IsVisible = false;
        AutomationProperties.SetLiveSetting(sourceReviewNote, AutomationLiveSetting.Polite);
        layout.Place(Ui.Stack(Ui.Actions(policyId, diagnosticStatus, jumpToIssue, policyGroupsCopy),
            macFeatureSettings, sourceReviewNote, diagnostics), 3);
        layout.Place(search, 4);
        var details = new Grid { ColumnDefinitions = new("2*,1,3*"), ColumnSpacing = 14 };
        details.Place(items, 0);
        details.Place(new Border { Classes = { "workspace-rule" } }, 0, 1);
        var itemDetail = new Grid { RowDefinitions = new("Auto,*") };
        var itemActions = Ui.Stack(detailHint, editReason, edit);
        itemActions.Spacing = 4;
        itemDetail.Place(itemActions, 0);
        var inspectionScroll = new ScrollViewer { Content = Ui.Stack(inspection, sourceHeading, sourceNote, payload) };
        itemDetail.Place(inspectionScroll, 1);
        details.Place(itemDetail, 0, 2);
        layout.Place(details, 5);
        Content = layout;

        policies.SelectionChanged += (_, _) =>
        {
            if (!refreshingPolicies)
                LoadPolicy();
        };
        formats.SelectionChanged += (_, _) => UpdateButtons();
        items.SelectionChanged += (_, _) =>
        {
            selectedDetail = Item is { } item ? editor?.Read(item) : null;
            payload.Text = selectedDetail is { } detail
                ? $"{detail.Item.Kind} ID · {detail.Item.Id}{Environment.NewLine}{detail.Payload}" : "";
            inspection.Children.Clear();
            if (selectedDetail is { } inspected)
            {
                foreach (var field in inspected.Inspection)
                    inspection.Children.Add(Ui.Stack(Ui.Text(field.IsWarning ? $"Review · {field.Label}" : field.Label, 14, true),
                        new SelectableTextBlock { Text = field.Value, TextWrapping = TextWrapping.Wrap }));
            }
            sourceHeading.IsVisible = sourceNote.IsVisible = selectedDetail is not null;
            inspectionScroll.Offset = default;
            editReason.IsVisible = selectedDetail is { CanEdit: false };
            AutomationProperties.SetHelpText(edit, editReason.IsVisible ? ReadOnlyReason : null);
            UpdateButtons();
        };
        search.TextChanged += (_, _) => ShowItems();
        sourceHeading.IsVisible = sourceNote.IsVisible = editReason.IsVisible = false;
    }

    internal bool FocusSearch() => search.Focus(NavigationMethod.Tab);

    internal void Refresh(Guid? selected = null)
    {
        selected ??= Policy?.Id;
        var choices = workflows.Choices(owner.ActivePlatform);
        refreshingPolicies = true;
        try
        {
            policies.ItemsSource = choices;
            policies.SelectedItem = choices.FirstOrDefault(choice => choice.Policy.Id == selected) ?? choices.FirstOrDefault();
        }
        finally { refreshingPolicies = false; }
        PolicyFileFormat[] supported = owner.ActivePlatform switch
        {
            Platform.Windows => [PolicyFileFormat.WindowsXmlPair],
            Platform.MacOS => [PolicyFileFormat.MacJson, PolicyFileFormat.MacMobileConfig],
            _ => []
        };
        if (formats.ItemsSource is not PolicyFileFormat[] current || !current.SequenceEqual(supported))
        {
            formats.ItemsSource = supported;
            if (supported.Length == 1)
                formats.SelectedIndex = 0;
        }
        LoadPolicy();
    }

    private void LoadPolicy()
    {
        var item = loadedInstance == session.OpenInstance && loadedPolicy == Policy?.Id ? Item : null;
        loadedInstance = session.OpenInstance;
        loadedPolicy = Policy?.Id;
        items.ItemsSource = null;
        editor = null;
        comparisonContext = null;
        comparisonBaselines = [];
        policyId.Text = Policy is { } selected ? $"Policy ID · {selected.Id}" : "";
        policyId.IsVisible = Policy is not null;
        diagnosticStatus.Text = Policy is null ? EmptyPolicyGuidance() : "";
        diagnostics.Text = "";
        diagnostics.IsVisible = false;
        try
        {
            if (Policy is { } policy)
            {
                editor = OfflinePolicies.Read(policy);
                var report = editor.Report;
                if (report.Diagnostics.Count == 0)
                    diagnosticStatus.Text = $"{report.Groups} {(report.Groups == 1 ? "group" : "groups")} · " +
                        $"{report.Rules} {(report.Rules == 1 ? "rule" : "rules")} · Offline checks passed · Native validation pending" +
                        (editor.UsesLegacyWindowsGroupsRoot ? " · Legacy Groups root" : "") +
                        (report.MacDefaultEnforcement is { } configured ? $" · macOS default enforcement: {configured}" : "");
                else
                {
                    diagnosticStatus.Text = $"Export blocked · {report.Diagnostics.Count} offline checks need attention";
                    diagnostics.Text = string.Join(Environment.NewLine,
                        report.Diagnostics.Select(issue => $"{issue.Location} · {issue.Message}"));
                    diagnostics.CaretIndex = 0;
                    diagnostics.IsVisible = true;
                }
            }
        }
        catch (Exception error) { diagnosticStatus.Text = Ui.Error(error); }
        var features = editor?.Report.MacFeatureSettings;
        macFeatureSettings.Text = features is { Count: > 0 }
            ? $"Configured macOS features: {string.Join(", ", features.Select(field => $"{field.Label}: {field.Value}"))}"
            : null;
        macFeatureSettings.IsVisible = macFeatureSettings.Text is not null;
        sourceReviewNote.Text = editor?.Report.SourceReviewNote;
        sourceReviewNote.IsVisible = sourceReviewNote.Text is not null;
        ShowItems(item);
        if (remove.IsVisible)
            diagnosticStatus.Text += drafts.IsEnabled
                ? " · Import corrected files as a new policy. Reviewed drafts prevent removal of this copy."
                : " · Import corrected files as a new policy, then remove this copy.";
    }

    private void ShowItems(PolicyItem? preserve = null)
    {
        var choices = editor?.Search(search.Text).Select(item => new ItemChoice(item)).ToArray() ?? [];
        items.ItemsSource = choices;
        if (preserve is not null)
            items.SelectedItem = choices.FirstOrDefault(choice => choice.Item.Kind == preserve.Kind &&
                choice.Item.Index == preserve.Index && choice.Item.Id == preserve.Id);
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        formats.IsEnabled = session.Current is not null && owner.ActivePlatform is not null;
        label.IsEnabled = Policy is not null;
        policies.IsEnabled = policies.ItemCount > 0;
        search.IsEnabled = editor is not null;
        import.IsEnabled = formats.IsEnabled && formats.SelectedItem is PolicyFileFormat;
        starter.Content = owner.ActivePlatform == Platform.MacOS ? "Create macOS JSON starter" : "Create Windows starter";
        starter.IsVisible = owner.ActivePlatform is Platform.Windows or Platform.MacOS;
        starter.IsEnabled = session.Current is not null;
        edit.IsEnabled = selectedDetail?.CanEdit == true;
        edit.IsVisible = selectedDetail is not null;
        addInventoryGroup.IsVisible = Policy is { Platform: Platform.Windows } &&
            editor?.Report.CanExport == true && session.Current is { Inventory.IsEmpty: false };
        handoff.IsEnabled = export.IsEnabled = editor?.Report.CanExport == true;
        workingCopy.IsEnabled = export.IsEnabled;
        policyGroupsCopy.IsVisible = export.IsEnabled && editor?.UsesLegacyWindowsGroupsRoot == true;
        compare.IsEnabled = export.IsEnabled && CurrentComparisonBaselines().Length > 0;
        ToolTip.SetTip(compare, compare.IsEnabled
            ? "Compare this policy with another policy in the project."
            : "Compare requires two policies in the same format that pass offline checks.");
        detailHint.IsVisible = selectedDetail is null && items.ItemCount > 0;
        UpdateDiagnosticNavigation();
        drafts.IsEnabled = Policy is { } policy && session.Current?.DenyDrafts.Any(draft => draft.PolicyId == policy.Id) == true;
        remove.IsVisible = Policy is not null && editor?.Report.CanExport != true;
        remove.IsEnabled = remove.IsVisible && !drafts.IsEnabled;
        intune.IsEnabled = !previewInProgress && owner.ActivePlatform is not null;
    }

    private PolicyItem? ActiveDiagnosticItem()
    {
        if (editor is not { } current || diagnostics.Text is not { } text || !diagnostics.IsVisible)
            return null;
        var line = text.AsSpan(0, Math.Min(diagnostics.CaretIndex, text.Length)).Count('\n');
        return line < current.Report.Diagnostics.Count
            ? current.DiagnosticItem(current.Report.Diagnostics[line])
            : null;
    }

    private void UpdateDiagnosticNavigation()
    {
        jumpToIssue.IsVisible = diagnostics.IsVisible;
        jumpToIssue.IsEnabled = ActiveDiagnosticItem() is not null;
    }

    private void JumpToIssue()
    {
        if (ActiveDiagnosticItem() is not { } item)
            return;
        search.Text = "";
        ShowItems(item);
        if (items.SelectedItem is { } row)
            items.ScrollIntoView(row);
        items.Focus(NavigationMethod.Tab);
    }

    private string EmptyPolicyGuidance() =>
        session.Current is null ? "Open or create a project to import a policy." :
        owner.ActivePlatform is null ? "Choose the policy’s platform to see its import formats." :
        policies.ItemCount == 0 ? owner.ActivePlatform == Platform.Windows
            ? "Import a policy or create a Windows starter for removable media."
            : "Import a policy or create a macOS JSON starter for removable media." :
        "Select a project policy to view its groups and rules.";

    private async Task PreviewIntune()
    {
        if (previewInProgress || owner.ActivePlatform is not { } platform)
            return;
        var openInstance = session.OpenInstance;
        var hasProject = session.Current is not null;
        previewInProgress = true;
        UpdateButtons();
        try
        {
            await using var stream = await openIntuneFixture();
            if (stream is null)
                return;
            var preview = await IntuneImportPreview.ReadFixtureAsync(stream, platform);
            bool SameContext() => session.OpenInstance == openInstance && owner.ActivePlatform == platform;
            if (!SameContext())
            {
                owner.Report("Project or platform changed. Open the Intune preview again.");
                return;
            }

            var summary = new TextBox
            {
                Text = preview.Summary, IsReadOnly = true, AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetName(summary, "Intune target preview");
            var layout = new Grid { RowDefinitions = new("Auto,*,Auto"), Margin = new Thickness(20), RowSpacing = 10 };
            layout.Place(Ui.Text(preview.CanImport && !hasProject
                ? "Offline preview. Open a local project to enable macOS import."
                : "Offline preview from a local fixture."), 0);
            layout.Place(summary, 1);
            var dialog = new Window
            {
                Title = "Intune import preview", Width = 820, Height = 570,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = layout
            };
            var close = Ui.Button("Close preview", () => dialog.Close(false));
            close.IsCancel = true;
            var actions = Ui.Actions(close);
            if (preview.CanImport && hasProject)
                actions.Children.Add(Ui.Button("Confirm local macOS import", () => dialog.Close(true)));
            layout.Place(actions, 2);
            dialog.Opened += (_, _) => close.Focus();
            if (!await dialog.ShowDialog<bool>(owner))
                return;
            if (!SameContext())
            {
                owner.Report("Project or platform changed. Open the Intune preview again.");
                return;
            }

            var policy = preview.ImportMac(workflows, confirmed: true);
            owner.RefreshContext();
            Refresh(policy.Id);
            owner.Report("macOS policy imported into the local project. Save the project to keep it.");
        }
        catch (Exception)
        {
            owner.Report("Intune preview or import failed. Check the fixture format, active platform, and policy validation.");
        }
        finally
        {
            previewInProgress = false;
            UpdateButtons();
        }
    }

    private async Task<Stream?> PickIntuneFixture()
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Choose a local Intune fixture",
            FileTypeFilter = [new FilePickerFileType("Intune fixture JSON") { Patterns = ["*.json"] }]
        });
        return files.Count == 0 ? null : await files[0].OpenReadAsync();
    }

    private async Task CreateStarter()
    {
        if (session.Current is not { } project || owner.ActivePlatform is not { } platform)
            return;
        var openInstance = session.OpenInstance;
        var isWindows = platform == Platform.Windows;
        var platformName = isWindows ? "Windows" : "macOS";
        var scope = isWindows
            ? "This rule matches the entire removable-media device class and denies device and file-system writes. " +
                "It adds no rules for read or execute. Other policies and endpoint defaults still apply."
            : "This JSON rule denies write access for the entire removable-media device class. " +
                "The policy enables removable-media Device Control and sets the default for unmatched operations to Allow.";
        if (!await Ui.Confirm(owner, $"{platformName} starter policy",
                $"Block writing to removable media. {scope}\n\n" +
                "The starter is added to this project only. " +
                (isWindows ? "Review and narrow its scope before handing it off for a pilot."
                    : "Review its scope before handing it off for a pilot."),
                "Create starter"))
            return;
        if (session.OpenInstance != openInstance || !ReferenceEquals(session.Current, project) ||
            owner.ActivePlatform != platform)
        {
            owner.Report($"The project or platform changed. Start again in the {platformName} workspace.");
            return;
        }

        var policy = isWindows ? workflows.CreateWindowsStarter() : workflows.CreateMacStarter();
        owner.RefreshContext();
        Refresh(policy.Id);
        owner.Report($"{platformName} starter selected. Save the project to keep it, or create a working copy " +
            (isWindows ? "to refine its scope." : "to review changes."));
    }

    private async Task Import()
    {
        if (session.Current is null || formats.SelectedItem is not PolicyFileFormat format || owner.ActivePlatform is not { } platform)
            return;
        var openInstance = session.OpenInstance;
        var primary = await Pick(format switch
        {
            PolicyFileFormat.WindowsXmlPair => "Choose Windows Groups XML",
            PolicyFileFormat.MacJson => "Choose macOS policy JSON",
            _ => "Choose macOS mobileconfig"
        }, xml: format != PolicyFileFormat.MacJson);
        if (primary is null)
            return;
        string? secondary = null;
        if (format == PolicyFileFormat.WindowsXmlPair)
        {
            if (!ContextIsCurrent())
                return;
            var rules = await Pick("Choose Windows Policy Rules XML", xml: true);
            if (rules is null)
                return;
            secondary = rules.Value.Text;
        }
        if (!ContextIsCurrent())
            return;
        var policy = workflows.Import(platform, format, primary.Value.Name, primary.Value.Text, secondary);
        owner.RefreshContext();
        Refresh(policy.Id);
        owner.Report("Policy imported into the local project. Save the project to keep it.");

        bool ContextIsCurrent()
        {
            if (session.OpenInstance == openInstance && owner.ActivePlatform == platform && session.Current is not null)
                return true;
            owner.Report("Project or platform changed. Start the policy import again.");
            return false;
        }
    }

    private async Task<(string Name, string Text)?> Pick(string title, bool xml)
    {
        if (pickPolicyPath is not null)
        {
            if (await pickPolicyPath(title) is not { } path)
                return null;
            using var input = File.OpenRead(path);
            return (Path.GetFileName(path), await PolicyFileText.Read(input, xml));
        }

        var files = await owner.StorageProvider.OpenFilePickerAsync(new() { Title = title });
        if (files.Count == 0)
            return null;
        await using var stream = await files[0].OpenReadAsync();
        return (files[0].Name, await PolicyFileText.Read(stream, xml));
    }

    private async Task RemoveInvalid()
    {
        if (!remove.IsEnabled || Choice is not { } choice)
            return;
        var project = session.RequireProject();
        if (!await Ui.Confirm(owner, "Remove invalid policy?",
            $"Remove {choice.Label} ({choice.Policy.Id}) from this project? Any edits to this copy will be lost. Source files will remain unchanged.",
            "Remove from project"))
            return;
        if (!ReferenceEquals(session.Current, project) || Choice != choice || !remove.IsEnabled)
        {
            owner.Report("Project or policy changed. Review the selection again.");
            return;
        }
        session.Update(project with { Policies = project.Policies.Remove(choice.Policy) });
        owner.RefreshContext();
        owner.Report("Policy removed from the project. Save the project to keep this change.");
    }

    private async Task EditLabel()
    {
        if (Choice is not { } choice)
            return;
        var project = session.RequireProject();
        var openInstance = session.OpenInstance;
        var policy = choice.Policy;
        var values = await Ui.EditFields(owner, "Edit local policy label",
            [new("Label in this project only", policy.Name, RequiredMessage: "Enter a policy label.")]);
        if (values is null || values[0] == policy.Name)
            return;
        if (session.OpenInstance != openInstance || !ReferenceEquals(session.Current, project) || Choice != choice)
        {
            owner.Report("Project or policy changed. Review the selection again.");
            return;
        }
        session.Update(project with { Policies = project.Policies.Replace(policy, policy with { Name = values[0] }) });
        owner.RefreshContext();
        owner.Report("Local label updated. Save the project to keep it. Exported policy contents are unchanged.");
    }

    private async Task CreateWorkingCopy(bool usePolicyGroups = false)
    {
        if (Choice is not { } choice || editor is not { Report.CanExport: true } currentEditor ||
            (usePolicyGroups && !currentEditor.UsesLegacyWindowsGroupsRoot))
            return;
        var project = session.RequireProject();
        var openInstance = session.OpenInstance;
        var policy = choice.Policy;
        var copyLabel = usePolicyGroups ? "PolicyGroups copy" : "working copy";
        var values = await Ui.EditFields(owner, usePolicyGroups ? "Create PolicyGroups copy" : "Create policy working copy",
            [new("Label for the local copy", $"{policy.Name.Trim()} ({copyLabel})", RequiredMessage: "Enter a policy label.")],
            action: "Create copy",
            description: usePolicyGroups
                ? "Use the PolicyGroups root documented for Group Policy. The copy keeps the group definitions and rules. Validate the exported files on your target Defender build."
                : null);
        if (values is null)
            return;
        if (session.OpenInstance != openInstance || !ReferenceEquals(session.Current, project) || Choice != choice)
        {
            owner.Report("The project or selected policy changed. Start again with the current policy.");
            return;
        }

        var copy = policy with
        {
            Id = Guid.NewGuid(), Name = values[0],
            Primary = usePolicyGroups ? currentEditor.ExportNormalizedWindowsGroupsXml() : policy.Primary
        };
        session.Update(project with { Policies = project.Policies.Add(copy) });
        owner.RefreshContext();
        Refresh(copy.Id);
        owner.Report("Working copy selected. Save the project to keep it, or use Compare to select the original.");
    }

    private async Task Edit()
    {
        if (Policy is not { } policy || selectedDetail is not { CanEdit: true } detail || editor is not { } currentEditor)
            return;
        var project = session.RequireProject();
        var openInstance = session.OpenInstance;
        var item = detail.Item;
        var groups = currentEditor.Search(null).Where(candidate => candidate.Kind == PolicyItemKind.Group &&
            Guid.TryParse(candidate.Id, out _)).ToArray();
        var fields = new List<Ui.EditField>();
        if (detail.CanRename)
            fields.Add(new("Name", item.Name, PreserveWhitespace: true));
        if (detail.Include is not null)
            fields.Add(new("Included group IDs (comma or newline separated)", detail.Include, Multiline: true,
                Assist: groups.Length > 0
                    ? input => NamedGroups("Included groups", groups, input, allowReplacement: policy.Platform == Platform.Windows)
                    : null,
                AdvancedLabel: "Advanced included group IDs"));
        if (detail.Exclude is not null)
            fields.Add(new("Excluded group IDs (comma or newline separated)", detail.Exclude, Multiline: true,
                Assist: groups.Length > 0 ? input => NamedGroups("Excluded groups", groups, input) : null,
                AdvancedLabel: "Advanced excluded group IDs"));
        var values = await Ui.EditFields(owner, "Edit policy item", fields, description:
            policy.Platform == Platform.Windows && item.Kind == PolicyItemKind.Rule
                ? "A device must match every included group and none of the excluded groups for this rule to apply."
                : null);
        if (values is null)
            return;
        if (session.OpenInstance != openInstance || !ReferenceEquals(session.Current, project) ||
            Policy != policy || Item != item)
        {
            owner.Report("The selected policy item changed. Open the editor again.");
            return;
        }
        var index = 0;
        var changes = new PolicyEdit(detail.CanRename ? values[index++] : item.Name,
            detail.Include is null ? null : values[index++], detail.Exclude is null ? null : values[index]);
        if (changes.Name == item.Name && SameReferences(detail.Include, changes.Include) &&
            SameReferences(detail.Exclude, changes.Exclude))
        {
            owner.Report("No policy changes to apply.");
            return;
        }

        workflows.Edit(policy, item, changes);
        owner.RefreshContext();
        owner.Report("Policy item updated in the local project.");

        static bool SameReferences(string? before, string? after) => after is null ||
            PolicyEditorService.ParseGroupReferences(before ?? "").SequenceEqual(PolicyEditorService.ParseGroupReferences(after));
    }

    private async Task AddInventoryGroup()
    {
        if (Policy is not { Platform: Platform.Windows } policy || editor?.Report.CanExport != true)
            return;
        var project = session.RequireProject();
        var openInstance = session.OpenInstance;
        var result = await InventoryPolicyGroupDialog.Show(owner, Choice!.Label, project.Inventory);
        if (result is null)
            return;
        if (session.OpenInstance != openInstance || !ReferenceEquals(session.Current, project) || Policy != policy)
        {
            owner.Report("The project or selected policy changed. Start again with the current policy.");
            return;
        }

        var id = workflows.AddInventoryGroup(policy, result.Name, result.Match);
        owner.RefreshContext();
        search.Text = "";
        items.SelectedItem = items.Items.OfType<ItemChoice>().FirstOrDefault(choice => choice.Item.Id == id);
        owner.Report("Policy group created. To change rule scope, select a rule and choose Edit selected item. Save the project to keep your changes.");
    }

    private static Control NamedGroups(string label, IReadOnlyList<PolicyItem> groups, TextBox input,
        bool allowReplacement = false)
    {
        var chooser = new ComboBox
        {
            ItemsSource = groups, PlaceholderText = "Choose a policy group",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };
        chooser.ItemTemplate = new FuncDataTemplate<PolicyItem>((group, _) =>
        {
            if (group is null)
                return new TextBlock();
            var name = Ui.Text($"{DisplayName(group)} · {group.Id}");
            name.TextWrapping = TextWrapping.NoWrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(name, name.Text);
            return name;
        });
        var membership = Ui.Caption("");
        AutomationProperties.SetLiveSetting(membership, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(chooser, label);
        var change = Ui.Button("Add group", Toggle);
        AutomationProperties.SetName(change, $"Change {label.ToLowerInvariant()} membership");
        var actions = new Grid { ColumnDefinitions = new(allowReplacement ? "*,Auto,Auto" : "*,Auto"), ColumnSpacing = 8 };
        actions.Place(chooser, 0);
        actions.Place(change, 0, 1);
        Button? replace = null;
        if (allowReplacement)
        {
            replace = Ui.Button("Use only this group", () =>
            {
                if (chooser.SelectedItem is PolicyItem group)
                    input.Text = group.Id;
            });
            ToolTip.SetTip(replace, "Replace the included groups with this group when you apply the edit.");
            actions.Place(replace, 0, 2);
        }

        chooser.SelectionChanged += (_, _) => Update();
        input.TextChanged += (_, _) => Update();
        Update();
        return Ui.Stack(Ui.Text(label, 14, true), membership, actions);

        void Update()
        {
            var group = chooser.SelectedItem as PolicyItem;
            var references = PolicyEditorService.ParseGroupReferences(input.Text ?? "");
            change.IsEnabled = group is not null;
            change.Content = group is not null && references.Any(reference => SameGroup(reference, group))
                ? "Remove group" : "Add group";
            if (replace is not null)
                replace.IsEnabled = group is not null && references.Length > 0 &&
                    (references.Length != 1 || !SameGroup(references[0], group));
            var names = references.Select(reference =>
            {
                var matches = groups.Where(candidate => SameGroup(reference, candidate)).Take(2).ToArray();
                return matches.Length == 1 ? DisplayName(matches[0]) : "Unresolved group";
            });
            membership.Text = references.Length == 0 ? "No groups selected." : string.Join(", ", names);
        }

        void Toggle()
        {
            if (chooser.SelectedItem is not PolicyItem group)
                return;
            var references = PolicyEditorService.ParseGroupReferences(input.Text ?? "");
            input.Text = string.Join(", ", references.Any(reference => SameGroup(reference, group))
                ? references.Where(reference => !SameGroup(reference, group))
                : references.Append(group.Id));
        }

        static string DisplayName(PolicyItem group) =>
            string.IsNullOrWhiteSpace(group.Name) ? "(unnamed)" : group.Name;

        static bool SameGroup(string reference, PolicyItem group) =>
            Guid.TryParse(reference, out var id) && id == Guid.Parse(group.Id);
    }

    private OfflinePolicies.PolicyChoice[] CurrentComparisonBaselines()
    {
        if (session.Current is not { } project || Policy is not { } candidate)
            return [];

        if (comparisonContext is not { } context || !ReferenceEquals(context.Project, project) ||
            context.Candidate != candidate)
        {
            comparisonBaselines = project.Policies.Contains(candidate) ? workflows.ComparisonBaselines(candidate) : [];
            comparisonContext = (project, candidate);
        }
        return comparisonBaselines;
    }

    private async Task Compare(OfflinePolicies.PolicyChoice? baseline = null)
    {
        if (Choice is not { } candidate || editor is not { Report.CanExport: true } candidateEditor)
            return;

        var baselines = CurrentComparisonBaselines();
        if (baselines.Length == 0)
            return;

        var project = session.RequireProject();
        var openInstance = session.OpenInstance;
        var choice = await PolicyComparisonWindow.Show(owner, candidate, candidateEditor, baselines, baseline);
        if (choice is null)
            return;
        if (session.OpenInstance != openInstance || !ReferenceEquals(session.Current, project) || Policy != candidate.Policy)
        {
            owner.Report("The project or selected policy changed. Compare the policies again.");
            return;
        }

        await ExportHandoff(choice);
    }

    private async Task ExportHandoff(PolicyComparisonWindow.HandoffChoice? comparison = null)
    {
        if (Policy is not { } policy || editor is not { Report.CanExport: true } currentEditor)
            return;
        var project = session.RequireProject();
        var openInstance = session.OpenInstance;
        var parent = await owner.PickHandoffParent();
        if (parent is null)
        {
            owner.Report("Handoff canceled. No files were written.");
            return;
        }
        if (session.OpenInstance != openInstance || !ReferenceEquals(session.Current, project) || Policy != policy)
        {
            owner.Report("The project or selected policy changed. Start the handoff again.");
            return;
        }

        var baselineDigest = comparison is null ? null : OfflinePolicies.PolicyDigest(comparison.Baseline.Policy);
        var folder = await Task.Run(() =>
            new PolicyHandoff(policyExport).Publish(parent, policy, currentEditor, comparison?.Comparison, baselineDigest));
        owner.Report($"Verified policy handoff saved to '{folder}'.");
    }

    private async Task Export()
    {
        if (Choice is not { } choice || editor?.Report.Format is not { } format)
            return;
        var project = session.RequireProject();
        var openInstance = session.OpenInstance;
        var target = $"{MainWindow.PlatformLabel(choice.Policy.Platform)} · {choice.Label}";
        var prefix = new string(choice.Label.Take(48).Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        var files = editor.Export(format);
        var destinations = new List<PolicyExport.Destination>();
        try
        {
            for (var index = 0; index < files.Count; index++)
            {
                var file = files[index];
                var step = files.Count > 1 ? $" ({index + 1} of {files.Count})" : "";
                var guidance = files.Count > 1 ? " Both locations are required before writing the files." : "";
                owner.Report($"Choose where to save {target} · {file.Name}{step}.{guidance}");
                var path = await owner.PickExportPath(new()
                {
                    Title = $"Export {file.Name}{step} — {target}",
                    SuggestedFileName = prefix.Length == 0 ? file.Name : $"{prefix}-{file.Name}",
                    ShowOverwritePrompt = false
                });
                if (path is null)
                {
                    owner.Report("Policy export canceled. No files were written.");
                    return;
                }
                if (!StillSelected())
                    return;
                destinations.Add(PolicyExport.Destination.Capture(path, file.Text));
            }
            var existing = destinations.Where(destination => destination.File is not null)
                .Select(destination => destination.SelectedPath).ToArray();
            if (existing.Length > 0)
            {
                PolicyExport.ValidateDestinations(destinations);
                var action = existing.Length == 1 ? "Replace file" : "Replace files";
                var message = string.Join(Environment.NewLine, new[]
                {
                    $"Export {target} ({choice.Policy.Id})",
                    "Existing files will be moved to backup paths. The app reports those paths after export.",
                    ""
                }.Concat(existing));
                if (!await Ui.Confirm(owner, "Replace existing policy files?", message, action))
                {
                    owner.Report("Policy export canceled. No files were written.");
                    return;
                }
            }
            if (!StillSelected())
                return;
            var backups = policyExport.Publish(destinations);
            owner.Report(string.Join(Environment.NewLine, new[] { $"Local policy files exported. {target}" }
                .Concat(backups.Select(path => $"Previous file moved to backup path '{path}'."))));
        }
        finally
        {
            foreach (var destination in destinations)
                destination.Dispose();
        }

        bool StillSelected()
        {
            if (session.OpenInstance == openInstance && ReferenceEquals(session.Current, project) && Choice == choice)
                return true;
            owner.Report("Project or policy changed. Start the export again. No files were written.");
            return false;
        }
    }

    internal async Task ViewDrafts()
    {
        if (Choice is not { } choice)
            return;
        var project = session.RequireProject();
        var openInstance = session.OpenInstance;
        var current = OfflinePolicies.PolicyDigest(choice.Policy);
        string ReviewStatus(ProjectDenyDraft draft) => draft.Provenance switch
        {
            null => "Policy revision unavailable (legacy draft)",
            var proof when proof.PolicySha256 != current => "Stale review — policy changed",
            _ when !OfflinePolicies.HasReviewBinding(draft) => "Re-review required — missing or inconsistent evidence binding",
            _ => "Reviewed against current policy"
        };

        var reviews = project.DenyDrafts.Where(draft => draft.PolicyId == choice.Policy.Id).ToArray();
        var list = new ListBox
        {
            ItemsSource = reviews.Select(draft =>
                    $"{ReviewStatus(draft)} · {draft.ObservedPolicyName} · Rule ID {draft.RuleId} · {draft.Operation} · " +
                    $"{draft.IdentifierKind}: {draft.Identifier} {draft.Product} · " +
                    $"{draft.Source}, row {draft.RowNumber} · {draft.OtherMatches} other matches, " +
                    $"{draft.MissingIdentifiers} rows without comparable identifiers").ToArray(),
            ItemTemplate = new FuncDataTemplate<string>((draft, _) =>
            {
                var evidence = new SelectableTextBlock
                {
                    Text = draft, TextWrapping = TextWrapping.Wrap, Focusable = true
                };
                // Select the row before the text control handles the press for text selection.
                evidence.AddHandler(PointerPressedEvent, (_, e) =>
                {
                    if (e.Pointer.Type == PointerType.Mouse &&
                        e.GetCurrentPoint(evidence).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed &&
                        evidence.FindAncestorOfType<ListBoxItem>() is { } row)
                        row.IsSelected = true;
                }, RoutingStrategies.Tunnel);
                return evidence;
            })
        };
        AutomationProperties.SetName(list, "Reviewed local drafts");
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var layout = new Grid { RowDefinitions = new("Auto,*,Auto"), Margin = new Thickness(20), RowSpacing = 12 };
        var dialog = new Window
        {
            Title = "Local reviewed drafts", Width = 760, Height = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = layout
        };
        var heading = Ui.Text(choice.Label, 18, true);
        heading.MaxLines = 2;
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        var header = Ui.Stack(heading, new SelectableTextBlock
        {
            Text = $"Policy ID · {choice.Policy.Id}", Focusable = true
        });
        header.Children.Add(Ui.Caption("These reviews record evidence. Policy changes are made separately."));
        if (reviews.Any(draft => draft.Provenance?.PolicySha256 != current || !OfflinePolicies.HasReviewBinding(draft)))
            header.Children.Add(Ui.Text("To review the current policy, open Hunting and select the deny event. " +
                "Choose Load project policies, select this policy, rule and operation, then choose Review draft."));
        layout.Place(header, 0);
        layout.Place(list, 1);
        var close = Ui.Button("Close", () => dialog.Close());
        close.IsCancel = true;
        var propose = Ui.Button("Propose exception", () => dialog.Close(reviews[list.SelectedIndex]));
        propose.IsEnabled = false;
        list.SelectionChanged += (_, _) => propose.IsEnabled = list.SelectedIndex >= 0;
        layout.Place(Ui.Actions(close, propose), 2);
        dialog.Opened += (_, _) => close.Focus();
        var draft = await dialog.ShowDialog<ProjectDenyDraft?>(owner);
        if (draft is null || !Current(draft))
            return;
        ReviewedMediaProposal.RequireUncontestedReview(project, draft);
        var proposal = ReviewedMediaProposal.Create(choice.Policy, draft);
        if (!await Ui.Confirm(owner, "Preview removable-media exception", proposal.Preview,
            "Create working copy", summary: proposal.Summary) ||
            !Current(draft, checkHistory: true))
            return;

        session.Update(project with { Policies = project.Policies.Add(proposal.Copy) });
        owner.RefreshContext();
        Refresh(proposal.Copy.Id);
        owner.Report("Exception working copy selected. Save the project to keep it.");
        await Compare(choice);

        bool Current(ProjectDenyDraft selected, bool checkHistory = false)
        {
            if (session.OpenInstance == openInstance && session.Current is { } currentProject &&
                Choice == choice && currentProject.Policies.Contains(choice.Policy) && currentProject.DenyDrafts.Contains(selected))
            {
                if (checkHistory)
                    ReviewedMediaProposal.RequireUncontestedReview(currentProject, selected);
                if (ReferenceEquals(currentProject, project))
                    return true;
            }
            owner.Report("The project, source policy, or reviewed draft changed. Reopen the current reviewed draft.");
            return false;
        }
    }

    private sealed record ItemChoice(PolicyItem Item)
    {
        public override string ToString() => Item.DisplayName;
    }
}
