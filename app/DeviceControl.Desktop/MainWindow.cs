using DeviceControl.Desktop.Hunting;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DeviceControl.Hunting;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed class MainWindow : Window
{
    private static readonly FilePickerFileType ProjectFile = new("Device Control project") { Patterns = ["*.dcproject"] };
    private readonly ProjectSession session = new();
    private readonly ContentControl body = new();
    private readonly TextBlock projectLabel = Ui.Text("No project open", 21, true);
    private readonly Border projectHeader = new() { Classes = { "workspace-header" } };
    private readonly Border statusPanel = new() { Classes = { "workspace-status" }, IsVisible = false };
    private long? conflictInstance;
    private readonly TextBlock projectGuidance = Ui.Text("");
    private readonly SelectableTextBlock status = new()
    {
        FontSize = 14,
        TextWrapping = TextWrapping.Wrap,
        IsVisible = false
    };
    private readonly ListBox navigation = new()
    {
        ItemsSource = new[] { "Groups", "Policies", "Hunting" },
        Classes = { "workspace-nav" },
        ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal })
    };
    private readonly ComboBox platform = new() { ItemsSource = new[] { "Windows", "macOS" }, PlaceholderText = "Select platform" };
    private readonly Button save;
    private readonly Button saveCopy;
    private readonly Button close;
    private readonly Control welcome;
    private readonly GroupsView groups;
    private readonly PoliciesView policies;
    private readonly HuntingEditor hunting;
    private readonly OfflinePolicies offlinePolicies;
    private readonly Func<Task<string?>>? pickOpenPath;
    private readonly Func<Task<string?>>? pickNewProjectPath;
    private readonly Func<FilePickerSaveOptions, Task<string?>>? pickExportPath;
    private readonly Func<Task<string?>>? pickHandoffParent;
    private bool closeConfirmationPending;
    private bool confirmedClose;

    internal Platform? ActivePlatform => platform.SelectedIndex switch
    {
        0 => Platform.Windows,
        1 => Platform.MacOS,
        _ => null
    };
    internal static string PlatformLabel(Platform value) => value == Platform.Windows ? "Windows" : "macOS";
    internal void SelectPlatform(Platform value) => platform.SelectedIndex = value == Platform.Windows ? 0 : 1;
    internal ProjectSession Session => session;
    internal Control? ActiveView => body.Content as Control;
    internal string? StatusText => status.Text;

    internal MainWindow(Func<Task<string?>>? pickOpenPath = null,
        Func<FilePickerSaveOptions, Task<string?>>? pickExportPath = null, PolicyExport? policyExport = null,
        Func<Task<Stream?>>? openIntuneFixture = null, Func<string, Task<string?>>? pickPolicyPath = null,
        Func<Task<string?>>? pickNewProjectPath = null, Func<Task<string?>>? pickHandoffParent = null)
    {
        this.pickOpenPath = pickOpenPath;
        this.pickNewProjectPath = pickNewProjectPath;
        this.pickExportPath = pickExportPath;
        this.pickHandoffParent = pickHandoffParent;
        Title = "Device Control Manager";
        Width = 1160;
        Height = 770;
        MinWidth = 820;
        MinHeight = 560;
        Classes.Add("workspace");

        offlinePolicies = new(session);
        policies = new(this, session, offlinePolicies, policyExport ?? new(), openIntuneFixture, pickPolicyPath);
        hunting = new(new HuntingEditorOptions
        {
            ConfirmCsvOverwriteAsync = path => Ui.Confirm(this, "Replace CSV",
                $"Replace the existing report at “{path}”?", "Replace CSV"),
            GetDraftTargets = () => offlinePolicies.Targets(ActivePlatform),
            SaveDraftAsync = (draft, token) =>
            {
                token.ThrowIfCancellationRequested();
                var added = offlinePolicies.SaveDraft(draft, ActivePlatform);
                if (added)
                    RefreshContext(resetHunting: false);
                return Task.FromResult(added);
            },
            OpenDraftTarget = target => Run(() => OpenDraftTarget(target)),
            PreviewCandidatesAsync = PreviewCandidate
        });
        groups = new GroupsView(this, session);
        welcome = BuildWelcome();
        save = Ui.Button("_Save", Save);
        saveCopy = Ui.Button("Save a copy", () => Run(SaveCopy));
        close = Ui.Button("_Close project", () => Run(CloseProject));
        save.Classes.Add("workspace-primary");
        var newProject = Ui.Button("_New project", () => Run(NewProject));
        var openProject = Ui.Button("_Open project", () => Run(OpenProject));
        foreach (var button in new[] { newProject, openProject, saveCopy, close })
            button.Classes.Add("workspace-quiet");
        var projectActions = Ui.Actions(save, saveCopy, close, newProject, openProject);
        projectActions.ItemSpacing = 3;
        var platformControls = Ui.Actions(Ui.Caption("Platform"), platform);
        platformControls.Children[0].VerticalAlignment = VerticalAlignment.Center;
        platformControls.VerticalAlignment = VerticalAlignment.Center;
        projectActions.VerticalAlignment = VerticalAlignment.Center;
        var header = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 14 };
        projectLabel.VerticalAlignment = VerticalAlignment.Center;
        projectLabel.TextWrapping = TextWrapping.NoWrap;
        projectLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        header.Place(projectLabel, 0);
        header.Place(projectActions, 0, 1);
        header.Place(platformControls, 0, 2);
        projectHeader.Padding = new Thickness(20, 7);
        var projectHeaderContent = Ui.Stack(header, projectGuidance);
        projectHeaderContent.Spacing = 5;
        projectHeader.Child = projectHeaderContent;
        AutomationProperties.SetName(platform, "Active platform");
        AutomationProperties.SetName(navigation, "Workspace navigation");
        AutomationProperties.SetLiveSetting(projectGuidance, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        statusPanel.Child = status;
        statusPanel.Margin = new Thickness(20, 0, 20, 12);

        var bar = new Grid { ColumnDefinitions = new("Auto,*"), Classes = { "workspace-bar" } };
        bar.Place(BuildBrand(), 0);
        bar.Place(navigation, 0, 1);
        var layout = new Grid { RowDefinitions = new("Auto,Auto,*,Auto") };
        layout.Place(bar, 0);
        layout.Place(projectHeader, 1);
        body.Margin = new Thickness(20, 14, 20, 12);
        layout.Place(body, 2);
        layout.Place(statusPanel, 3);
        Content = layout;

        navigation.SelectionChanged += (_, _) => ShowView();
        platform.SelectionChanged += (_, _) =>
        {
            RefreshContext();
            if (ActivePlatform is { } selected)
                Report($"{PlatformLabel(selected)} is active.");
        };
        Closing += (_, args) =>
        {
            if (hunting.IsPublishingCsv)
            {
                args.Cancel = true;
                Report("Wait for the hunting CSV export to finish, then close the window again.");
                return;
            }
            if (confirmedClose || (!closeConfirmationPending && !session.IsDirty))
                return;
            args.Cancel = true;
            if (!closeConfirmationPending)
                Run(ConfirmWindowClose);
        };
        KeyDown += OnKeyDown;
        SelectView(0);
        RefreshContext();
    }

    private static Control BuildBrand()
    {
        var mark = new PathIcon
        {
            Width = 18,
            Height = 20,
            Foreground = Brushes.White,
            Data = Geometry.Parse("M10,1 L18,4 L18,10 C18,15 14,18 10,20 C6,18 2,15 2,10 L2,4 Z M9,7 L9,14 L11,14 L11,7 Z"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var icon = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(8),
            Background = Brush.Parse("#277762"),
            Child = mark
        };
        var title = Ui.Text("Device Control", 16, true);
        title.Foreground = Brushes.White;
        title.VerticalAlignment = VerticalAlignment.Center;
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 9,
            Margin = new Thickness(18, 5, 24, 5),
            Children = { icon, title }
        };
    }

    private Control BuildWelcome()
    {
        var sample = Ui.Button("Try the offline sample", () => Run(CreateSample));
        sample.Classes.Add("workspace-primary");
        var exercise = Ui.Stack(
            Ui.Text("Learn with a sample", 21, true),
            Ui.Caption("Practice CSV import, policy editing and Hunting with synthetic data. Save the sample to a new local project file."),
            sample);
        var newProject = Ui.Button("_New project", () => Run(NewProject));
        var openProject = Ui.Button("_Open project", () => Run(OpenProject));
        newProject.Classes.Add("workspace-secondary");
        openProject.Classes.Add("workspace-quiet");
        var ownProject = Ui.Stack(
            Ui.Text("Work on your own project", 21, true),
            Ui.Caption("Create a blank project for your inventory and policies, or open a saved .dcproject file."),
            Ui.Actions(newProject, openProject));
        var choices = new Grid { ColumnDefinitions = new("*,1,*"), ColumnSpacing = 24 };
        choices.Place(exercise, 0);
        choices.Place(new Border { Classes = { "workspace-rule" } }, 0, 1);
        choices.Place(ownProject, 0, 2);
        var content = Ui.Stack(
            Ui.Text("Get started", 34, true),
            Ui.Caption("Manage removable storage policies and device inventory on this computer."),
            choices);
        content.MaxWidth = 840;
        content.HorizontalAlignment = HorizontalAlignment.Left;
        content.Margin = new Thickness(8, 14);
        content.Spacing = 16;
        return new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
    }

    internal void SelectView(int index)
    {
        navigation.SelectedIndex = index;
        ShowView();
    }

    private async Task OpenDraftTarget(LocalPolicyTarget target)
    {
        if (session.Current is not { } project || project.Id.ToString() != target.ProjectId ||
            !Guid.TryParse(target.PolicyId, out var policyId) ||
            !project.Policies.Any(policy => policy.Id == policyId && policy.Platform == Platform.Windows) ||
            !project.DenyDrafts.Any(draft => draft.PolicyId == policyId))
        {
            Report("This review's target policy is no longer in the open project.");
            return;
        }

        SelectPlatform(Platform.Windows);
        SelectView(1);
        policies.Refresh(policyId);
        await policies.ViewDrafts();
    }

    private void ShowView()
    {
        body.Content = navigation.SelectedIndex switch
        {
            1 => policies,
            2 => hunting,
            _ => session.Current is null ? welcome : groups
        };
        projectHeader.IsVisible = !ReferenceEquals(body.Content, welcome);
        UpdateProjectGuidance();
    }

    internal void RefreshContext(bool resetHunting = true)
    {
        projectLabel.Text = session.Current is { } project
            ? $"{project.Name}{(session.IsDirty ? " · Unsaved changes" : "")}"
            : "No project open";
        if (!session.IsDirty || conflictInstance != session.OpenInstance)
            conflictInstance = null;
        ToolTip.SetTip(projectLabel, session.Path);
        save.IsEnabled = session.IsDirty;
        saveCopy.IsEnabled = session.Current is not null;
        close.IsEnabled = session.Current is not null;
        ShowView();
        groups.Refresh();
        policies.Refresh();
        if (resetHunting)
            hunting.ResetProjectContext();
    }

    private void UpdateProjectGuidance()
    {
        projectGuidance.Text = (conflictInstance, session.Current, ActivePlatform, navigation.SelectedIndex) switch
        {
            (not null, _, _, _) => "Project file changed or removed. Choose Save a copy to keep your edits.",
            (_, null, _, not 0) => "Select New project to start or Open project to continue.",
            (_, not null, null, _) => "Choose Windows or macOS in Active platform to manage groups.",
            _ => ""
        };
        projectGuidance.IsVisible = projectGuidance.Text.Length > 0;
    }

    internal void Report(string message)
    {
        status.Text = message;
        status.IsVisible = statusPanel.IsVisible = true;
    }

    internal async void Run(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception error) { Report(Ui.Error(error)); }
    }

    private Task<bool> CanLeave() => session.IsDirty
        ? Ui.Confirm(this, "Unsaved project", "Discard unsaved project changes?", "Discard changes")
        : Task.FromResult(true);

    private async Task<bool> ValidateDiscard(long openInstance, Project? approvedChanges, string contextChanged)
    {
        while (openInstance == session.OpenInstance && session.IsDirty &&
            !ReferenceEquals(approvedChanges, session.Current))
        {
            approvedChanges = session.Current;
            if (!await CanLeave())
                return false;
        }

        if (openInstance == session.OpenInstance)
            return true;

        Report(contextChanged);
        return false;
    }

    private async Task NewProject()
    {
        var openInstance = session.OpenInstance;
        var approvedChanges = session.IsDirty ? session.Current : null;
        if (!await CanLeave())
            return;
        var input = await Ui.EditFields(this, "New local project",
            [new("Project name", null, RequiredMessage: "Enter a project name.")], "Choose save location");
        if (input is null)
            return;
        var path = await PickNewProjectPath();
        if (path is null)
            return;
        if (!await ValidateDiscard(openInstance, approvedChanges, "Project changed. Start the new project again."))
            return;

        session.Create(path, input[0]);
        RefreshContext();
        Report($"Created {Path.GetFileName(path)}. Project is saved in format {session.FormatVersion}.");
    }

    private async Task CreateSample()
    {
        var openInstance = session.OpenInstance;
        var path = await PickNewProjectPath(suggestedName: $"{SampleProject.Name}.dcproject");
        if (path is null)
            return;
        if (!IsVisible || openInstance != session.OpenInstance || session.Current is not null)
        {
            Report("Project changed. Start the sample again.");
            return;
        }

        var project = SampleProject.Create();
        session.Create(path, project);
        SelectPlatform(Platform.Windows);
        SelectView(0);
        RefreshContext();
        groups.SelectPracticeGroup(project.Groups.Single(group => group.Platform == Platform.Windows).Id);
        Report("Sample saved. Try the practice CSV, edit a policy, or run an offline Hunting preset.");
    }

    private async Task<string?> PickNewProjectPath(bool copy = false, string? suggestedName = null)
    {
        if (pickNewProjectPath is not null)
            return await pickNewProjectPath();
        var title = copy ? "Save a copy to a new project file" : suggestedName is null
            ? "Save new local project"
            : "Save the offline sample";
        using var file = await StorageProvider.SaveFilePickerAsync(new()
        {
            Title = title,
            SuggestedFileName = copy ? $"{Path.GetFileNameWithoutExtension(session.Path)} copy" : suggestedName ?? "Project",
            DefaultExtension = "dcproject",
            FileTypeChoices = [ProjectFile]
        });
        return file is null ? null : LocalPath(file);
    }

    private async Task OpenProject()
    {
        var openInstance = session.OpenInstance;
        var approvedChanges = session.IsDirty ? session.Current : null;
        if (!await CanLeave())
            return;
        var path = await (pickOpenPath ?? PickProjectPath)();
        if (path is null)
            return;

        if (!await ValidateDiscard(openInstance, approvedChanges, "Project changed. Start the open again."))
            return;

        session.Open(path);
        if (ActivePlatform is null && session.RequireProject().Groups.SingleOrDefault(group =>
            group.Platform == Platform.Windows && SampleProject.IsPracticeGroup(group)) is { } practiceGroup)
        {
            SelectPlatform(Platform.Windows);
            SelectView(0);
            groups.SelectPracticeGroup(practiceGroup.Id);
        }
        RefreshContext();
        var upgrade = session.FormatVersion == 1 ? " · Upgrades on next save" : "";
        Report($"Opened {Path.GetFileName(path)} · Project format {session.FormatVersion}{upgrade}");
    }

    private async Task<string?> PickProjectPath()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Open local project",
            FileTypeFilter = [ProjectFile, FilePickerFileTypes.All]
        });
        return files.Count == 0 ? null : LocalPath(files[0]);
    }

    internal async Task<(string Source, string Text)?> ReadInventoryCsv()
    {
        if (pickOpenPath is not null)
            return await pickOpenPath() is { } path ? (Path.GetFileName(path), await File.ReadAllTextAsync(path)) : null;

        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Choose an inventory CSV",
            FileTypeFilter = [new("CSV") { Patterns = ["*.csv"] }]
        });
        if (files.Count == 0)
            return null;
        using var file = files[0];
        using var reader = new StreamReader(await file.OpenReadAsync());
        return (file.Name, await reader.ReadToEndAsync());
    }

    internal async Task<string?> PickExportPath(FilePickerSaveOptions options)
    {
        if (pickExportPath is not null)
            return await pickExportPath(options);
        using var file = await StorageProvider.SaveFilePickerAsync(options);
        return file is null ? null : file.TryGetLocalPath()
            ?? throw new IOException("Choose local filesystem destinations for policy export.");
    }

    internal async Task<string?> PickHandoffParent()
    {
        if (pickHandoffParent is not null)
            return await pickHandoffParent();
        var folders = await StorageProvider.OpenFolderPickerAsync(new()
        {
            Title = "Choose where to create the policy handoff folder",
            AllowMultiple = false
        });
        using var folder = folders.FirstOrDefault();
        return folder is null ? null : folder.TryGetLocalPath()
            ?? throw new IOException("Choose a local folder for the policy handoff.");
    }

    private async Task CloseProject()
    {
        if (!await ValidateDiscard(session.OpenInstance, null, "Project changed. Start the close again."))
            return;
        session.Close();
        navigation.SelectedIndex = 0;
        RefreshContext();
        Report("Project closed.");
    }

    private async Task ConfirmWindowClose()
    {
        closeConfirmationPending = true;
        try
        {
            if (!await ValidateDiscard(session.OpenInstance, null, "Project changed. Start the close again."))
                return;
            confirmedClose = true;
            Close();
        }
        finally
        {
            confirmedClose = false;
            closeConfirmationPending = false;
        }
    }

    private async Task<CandidatePreviewResult> PreviewCandidate(CandidatePreviewRequest request, CancellationToken token)
    {
        var project = session.RequireProject();
        if (request.Platform != ActivePlatform)
            throw new InvalidOperationException("Match the candidate platform to the active workspace platform.");
        var preview = InventoryImport.Preview(project, [request.Candidate]);
        var row = preview.Rows.Single();
        var destinations = project.Groups.Where(group => group.Platform == request.Platform).ToArray();
        if (row.Status == ImportStatus.Invalid || destinations.Length == 0)
            return new(row.Status, destinations.Length > 0 ? row.Issues :
                row.Issues.Add(new("group", "Create a destination group on the active platform to apply this candidate.")));

        var choice = new ComboBox
        {
            ItemsSource = destinations,
            PlaceholderText = "Choose destination group",
            DisplayMemberBinding = new Avalonia.Data.Binding(nameof(PeripheralGroup.Name))
        };
        AutomationProperties.SetName(choice, "Destination group");
        var panel = Ui.Stack(Ui.Text($"{request.Evidence.Source} · Row {request.Evidence.RecordNumber}"),
            Ui.Text($"{PlatformLabel(request.Platform)} · {row.Status} · {row.Peripheral!.Name} · " +
                $"{row.Peripheral.VendorId}:{row.Peripheral.ProductId} · {row.Peripheral.SerialNumber}"));
        if (!row.Issues.IsEmpty)
            panel.Children.Add(Ui.Text(string.Join(" ", row.Issues.Select(issue => issue.Message))));
        panel.Children.Add(Ui.Text("Destination group"));
        panel.Children.Add(choice);
        panel.Margin = new Thickness(20);
        var dialog = Ui.Dialog("Review hunting inventory candidate", panel);
        var apply = Ui.Button("Apply candidate", () => dialog.Close(choice.SelectedItem));
        apply.IsEnabled = false;
        choice.SelectionChanged += (_, _) => apply.IsEnabled = choice.SelectedItem is PeripheralGroup;
        var cancel = Ui.Button("Cancel", () => dialog.Close());
        cancel.IsCancel = true;
        panel.Children.Add(Ui.Actions(apply, cancel));
        dialog.Opened += (_, _) => choice.Focus(NavigationMethod.Tab);
        if (await dialog.ShowDialog<PeripheralGroup?>(this) is not { } group)
            return new(row.Status, row.Issues) { WasCanceled = true };

        token.ThrowIfCancellationRequested();
        session.Apply(preview, [row.Line], request.Platform, group.Id);
        RefreshContext(resetHunting: false);
        Report("Hunting candidate added to the selected group.");
        return new(row.Status, row.Issues);
    }

    private async Task SaveCopy()
    {
        var openInstance = session.OpenInstance;
        var project = session.RequireProject();
        var path = await PickNewProjectPath(copy: true);
        if (path is null)
            return;
        if (!IsVisible || session.OpenInstance != openInstance || !ReferenceEquals(session.Current, project))
        {
            Report("Project changed. Start Save a copy again.");
            return;
        }

        session.SaveCopy(path);
        RefreshContext();
        Report($"Saved copy. Now editing {session.Path}");
    }

    private void Save() => Run(() =>
    {
        if (session.IsDirty)
        {
            try { session.Save(); }
            catch (ProjectConflictException)
            {
                conflictInstance = session.OpenInstance;
                UpdateProjectGuidance();
                status.IsVisible = statusPanel.IsVisible = false;
                saveCopy.Focus(NavigationMethod.Tab);
                return Task.CompletedTask;
            }
            RefreshContext(resetHunting: false);
            Report($"Saved {Path.GetFileName(session.Path)}");
        }
        return Task.CompletedTask;
    });

    private void OnKeyDown(object? sender, KeyEventArgs args)
    {
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (args.KeyModifiers != command)
            return;
        switch (args.Key)
        {
            case Key.N: Run(NewProject); break;
            case Key.O: Run(OpenProject); break;
            case Key.S: Save(); break;
            case Key.D1: SelectView(0); break;
            case Key.D2: SelectView(1); break;
            case Key.D3: SelectView(2); break;
            case Key.F:
                args.Handled = navigation.SelectedIndex switch
                {
                    1 => policies.FocusSearch(),
                    2 => hunting.FocusResultsFilter(),
                    _ => groups.FocusSearch()
                };
                return;
            default: return;
        }
        args.Handled = true;
    }

    private static string LocalPath(IStorageFile file) => file.TryGetLocalPath()
        ?? throw new IOException("Choose a project file on the local filesystem.");
}
