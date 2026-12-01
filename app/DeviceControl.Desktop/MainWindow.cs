using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed class MainWindow : Window
{
    private static readonly FilePickerFileType ProjectFile = new("Device Control project") { Patterns = ["*.dcproject"] };
    private readonly ProjectSession session = new();
    private readonly ContentControl body = new();
    private readonly TextBlock projectLabel = Ui.Text("No project open", 17, true);
    private readonly TextBlock status = Ui.Text("Create a project or open a saved project to begin.");
    private readonly ListBox navigation = new()
    {
        ItemsSource = new[] { "Groups", "Policies", "Hunting" },
        ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal })
    };
    private readonly ComboBox platform = new() { ItemsSource = new[] { "Windows", "macOS" }, SelectedIndex = 0 };
    private readonly Button save;
    private readonly GroupsView groups;
    private readonly Control? policies;
    private readonly Control? hunting;
    private bool confirmedClose;

    internal Platform ActivePlatform => platform.SelectedIndex == 1 ? Platform.MacOS : Platform.Windows;
    internal Control? ActiveView => body.Content as Control;
    internal bool ModulesAvailable => policies is not null && hunting is not null;

    internal MainWindow()
    {
        Title = "Device Control Manager";
        Width = 1160;
        Height = 770;
        MinWidth = 820;
        MinHeight = 560;

#if DESKTOP_POLICIES
        policies = new Policies.PoliciesView();
#endif
#if DESKTOP_HUNTING
        hunting = new Hunting.HuntingView();
#endif
        groups = new GroupsView(this, session);
        save = Ui.Button("_Save", Save);
        var projectActions = Ui.Actions(
            Ui.Button("_New project", () => Run(NewProject)),
            Ui.Button("_Open project", () => Run(OpenProject)),
            save);
        var platformPicker = Ui.Stack(Ui.Text("Active platform", 13, true), platform);
        platformPicker.HorizontalAlignment = HorizontalAlignment.Right;
        AutomationProperties.SetName(platform, "Active platform");
        AutomationProperties.SetName(navigation, "Workspace navigation");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var projectHeader = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 20 };
        projectHeader.Place(Ui.Stack(Ui.Text("Device Control Manager", 25, true), projectLabel, projectActions), 0);
        projectHeader.Place(platformPicker, 0, 1);
        var layout = new Grid
        {
            Margin = new Thickness(24, 18),
            RowDefinitions = new("Auto,Auto,*,Auto"),
            RowSpacing = 12
        };
        layout.Place(projectHeader, 0);
        layout.Place(navigation, 1);
        layout.Place(body, 2);
        layout.Place(new Border { Padding = new Thickness(0, 6), Child = status }, 3);
        Content = layout;

        navigation.SelectionChanged += (_, _) => ShowView();
        platform.SelectionChanged += (_, _) =>
        {
            RefreshContext();
            Report($"{platform.SelectedItem} is active.");
        };
        Closing += async (_, args) =>
        {
            if (!session.IsDirty || confirmedClose)
                return;
            args.Cancel = true;
            confirmedClose = await CanLeave();
            if (confirmedClose)
                Close();
        };
        KeyDown += OnKeyDown;
        SelectView(0);
        RefreshContext();
    }

    internal void SelectView(int index)
    {
        navigation.SelectedIndex = index;
        ShowView();
    }

    private void ShowView()
    {
        body.Content = navigation.SelectedIndex switch
        {
            1 => policies ?? Ui.Text("Policies is unavailable in this build.", 17),
            2 => hunting ?? Ui.Text("Hunting is unavailable in this build.", 17),
            _ => groups
        };
    }

    internal void RefreshContext()
    {
        projectLabel.Text = session.Current is { } project
            ? $"{project.Name}{(session.IsDirty ? " · Unsaved changes" : "")}"
            : "No project open";
        ToolTip.SetTip(projectLabel, session.Path);
        save.IsEnabled = session.IsDirty;
        groups.Refresh();
#if DESKTOP_POLICIES
        ((Policies.PoliciesView)policies!).SetContext(session.Current, ActivePlatform);
#endif
#if DESKTOP_HUNTING
        ((Hunting.HuntingView)hunting!).SetContext(session.Current, ActivePlatform);
#endif
    }

    internal void Report(string message) => status.Text = message;

    internal async void Run(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception error) { Report(Ui.Error(error)); }
    }

    private Task<bool> CanLeave() => session.IsDirty
        ? Ui.Confirm(this, "Unsaved project", "Discard unsaved project changes?", "Discard changes")
        : Task.FromResult(true);

    private async Task NewProject()
    {
        if (!await CanLeave())
            return;
        var input = await Ui.Edit(this, "New local project", ("Project name", null));
        if (input is null)
            return;
        if (string.IsNullOrWhiteSpace(input[0]))
        {
            Report("Enter a project name before creating a project.");
            return;
        }
        var file = await StorageProvider.SaveFilePickerAsync(new()
        {
            Title = "Save new local project", SuggestedFileName = "Project",
            DefaultExtension = "dcproject", FileTypeChoices = [ProjectFile]
        });
        if (file is null)
            return;
        session.Create(LocalPath(file), input[0]);
        RefreshContext();
        Report($"Created {file.Name} · Project format {ProjectStore.CurrentVersion}");
    }

    private async Task OpenProject()
    {
        if (!await CanLeave())
            return;
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Open local project", FileTypeFilter = [ProjectFile, FilePickerFileTypes.All]
        });
        if (files.Count == 0)
            return;
        session.Open(LocalPath(files[0]));
        RefreshContext();
        Report($"Opened {files[0].Name} · Project format {ProjectStore.CurrentVersion}");
    }

    private void Save() => Run(() =>
    {
        if (session.IsDirty)
        {
            session.Save();
            RefreshContext();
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
            case Key.F when navigation.SelectedIndex == 0: groups.FocusSearch(); break;
            default: return;
        }
        args.Handled = true;
    }

    private static string LocalPath(IStorageFile file) => file.TryGetLocalPath()
        ?? throw new IOException("Choose a project file on the local filesystem.");
}
