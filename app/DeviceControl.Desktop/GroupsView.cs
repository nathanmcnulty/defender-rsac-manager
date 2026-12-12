using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed class GroupsView : UserControl
{
    private readonly MainWindow owner;
    private readonly ProjectSession session;
    private readonly TextBox groupSearch = Ui.Input("Search groups");
    private readonly TextBox deviceSearch = Ui.Input("Search name, VID:PID, or serial");
    private readonly ListBox groupList = new();
    private readonly ListBox deviceList = new();
    private readonly TextBlock groupInfo = Ui.Text("");
    private readonly TextBlock inventoryInfo = Ui.Text("");
    private readonly TextBlock detail = Ui.Text("");
    private readonly Button membership;
    private readonly Button create;
    private readonly Button rename;
    private readonly Button deleteGroup;
    private readonly Button addDevice;
    private readonly Button editDevice;
    private readonly Button deleteDevice;
    private readonly Button import;
    private readonly Button practiceCsv;
    private bool refreshing;

    private PeripheralGroup? Group => groupList.SelectedItem as PeripheralGroup;
    private Peripheral? Device => deviceList.SelectedItem as Peripheral;

    internal GroupsView(MainWindow owner, ProjectSession session)
    {
        this.owner = owner;
        this.session = session;
        groupList.ItemTemplate = new FuncDataTemplate<PeripheralGroup>((group, _) =>
            Ui.Text(group is null ? "" : $"{group.Name}  ·  {group.MemberIds.Length} " +
                (group.MemberIds.Length == 1 ? "device" : "devices")));
        deviceList.ItemTemplate = new FuncDataTemplate<Peripheral>((device, _) =>
            device is null ? new TextBlock() : Ui.Stack(
                Ui.Text(device.Name, 14, true),
                Ui.Text($"{device.VendorId}:{device.ProductId}{(device.SerialNumber is null ? "" : $"  ·  {device.SerialNumber}")}", 12),
                Ui.Text(Group?.MemberIds.Contains(device.Id) == true ? "In selected group" : "", 12)));
        AutomationProperties.SetName(groupList, "Groups on the active platform");
        AutomationProperties.SetName(deviceList, "Shared inventory");
        AutomationProperties.SetLiveSetting(groupInfo, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(inventoryInfo, AutomationLiveSetting.Polite);

        create = ActionButton("_Add group", () => EditGroup(null));
        rename = ActionButton("_Rename", () => EditGroup(Group));
        deleteGroup = ActionButton("Delete group", DeleteGroup);
        addDevice = ActionButton("_Add device", () => EditDevice(null));
        editDevice = ActionButton("_Edit device", () => EditDevice(Device));
        deleteDevice = ActionButton("Delete device", DeleteDevice);
        membership = ActionButton("Add to group", ToggleMembership);
        import = ActionButton("Import _CSV", () => ImportCsv(owner.ReadInventoryCsv));
        practiceCsv = ActionButton("Try practice CSV", () => ImportCsv(
            () => Task.FromResult<(string Source, string Text)?>(SampleProject.ReadInventory()), practice: true));

        var groups = Column(Ui.Text("Groups", 20, true), groupSearch,
            Ui.Actions(create, rename, deleteGroup), groupInfo, groupList);
        var inventory = Column(Ui.Text("Shared inventory", 20, true), deviceSearch,
            Ui.Actions(addDevice, editDevice, deleteDevice, import, practiceCsv), inventoryInfo, deviceList, Ui.Stack(detail, membership));
        var layout = new Grid { ColumnDefinitions = new("2*,3*"), ColumnSpacing = 22 };
        layout.Place(groups, 0);
        layout.Place(inventory, 0, 1);
        Content = layout;

        groupSearch.TextChanged += (_, _) => Refresh();
        deviceSearch.TextChanged += (_, _) => Refresh();
        groupList.SelectionChanged += (_, _) =>
        {
            if (!refreshing)
                Refresh();
        };
        deviceList.SelectionChanged += (_, _) =>
        {
            if (!refreshing)
                UpdateActions();
        };
    }

    private static Grid Column(Control heading, Control search, Control actions, Control guidance, Control list, Control? footer = null)
    {
        var panel = new Grid { RowDefinitions = new("Auto,Auto,Auto,Auto,*,Auto"), RowSpacing = 8 };
        panel.Place(heading, 0);
        panel.Place(search, 1);
        panel.Place(actions, 2);
        panel.Place(guidance, 3);
        panel.Place(list, 4);
        if (footer is not null)
            panel.Place(footer, 5);
        return panel;
    }

    private Button ActionButton(string label, Func<Task> operation) => Ui.Button(label, () => owner.Run(operation));

    internal bool FocusSearch() => deviceSearch.Focus(NavigationMethod.Tab);

    internal void SelectPracticeGroup(Guid groupId)
    {
        groupSearch.Clear();
        deviceSearch.Clear();
        Refresh(groupId);
    }

    internal void Refresh(Guid? groupId = null, Guid? deviceId = null)
    {
        if (refreshing)
            return;
        refreshing = true;
        try
        {
            groupId ??= Group?.Id;
            deviceId ??= Device?.Id;
            var project = session.Current;
            var query = groupSearch.Text?.Trim() ?? "";
            var platform = owner.ActivePlatform;
            var platformGroups = project?.Groups.Where(group => group.Platform == platform).ToArray() ?? [];
            var groups = query.Length == 0 ? platformGroups
                : platformGroups.Where(group => group.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            groupList.ItemsSource = groups;
            groupList.SelectedItem = groups.FirstOrDefault(group => group.Id == groupId);
            var devices = project is null ? [] : Inventory.Search(project, deviceSearch.Text).ToArray();
            deviceList.ItemsSource = devices;
            deviceList.SelectedItem = devices.FirstOrDefault(device => device.Id == deviceId);
            groupInfo.Text = platform switch
            {
                null => "",
                _ when project is null => "",
                _ when platformGroups.Length == 0 =>
                    $"No groups for {MainWindow.PlatformLabel(platform.Value)} yet. Select Add group to create one.",
                _ when groups.Length == 0 => "No groups match your search. Clear or change the search.",
                _ when Group is null => "Select a group to manage its devices or import a CSV.",
                _ => ""
            };
            groupInfo.IsVisible = groupInfo.Text.Length > 0;
            UpdateActions();
        }
        finally { refreshing = false; }
    }

    private void UpdateActions()
    {
        var project = session.Current;
        deviceSearch.IsEnabled = addDevice.IsEnabled = project is not null;
        groupSearch.IsEnabled = create.IsEnabled = project is not null && owner.ActivePlatform is not null;
        rename.IsEnabled = deleteGroup.IsEnabled = import.IsEnabled = Group is not null;
        practiceCsv.IsVisible = SampleProject.IsPracticeGroup(Group);
        editDevice.IsEnabled = deleteDevice.IsEnabled = Device is not null;
        membership.IsEnabled = Group is not null && Device is not null;
        membership.Content = Group?.MemberIds.Contains(Device?.Id ?? Guid.Empty) == true
            ? "Remove from group" : "Add to group";
        inventoryInfo.Text = project switch
        {
            null => "",
            _ when project.Inventory.IsEmpty => Group is null
                ? "The shared inventory is empty. Select Add device to enter a device."
                : "The shared inventory is empty. Select Add device or Import CSV.",
            _ when deviceList.ItemCount == 0 => "No devices match your search. Clear or change the search.",
            _ when Device is null => Group is null
                ? "Select a device to view its group memberships."
                : "Select a device to add it to or remove it from the selected group.",
            _ => ""
        };
        inventoryInfo.IsVisible = inventoryInfo.Text.Length > 0;
        detail.Text = Device is { } device && project is not null
            ? MembershipDescription(Inventory.GetDetail(project, device.Id)!) : "";
        detail.IsVisible = detail.Text.Length > 0;
    }

    private static string MembershipDescription(PeripheralDetail device)
    {
        var groups = device.Groups.Select(group => $"{group.Name} ({(group.Platform == Platform.Windows ? "Windows" : "macOS")})");
        return device.Groups.IsEmpty ? "This device is outside all groups." : $"Memberships · {string.Join(", ", groups.Take(5))}" +
            (device.Groups.Length > 5 ? $" and {device.Groups.Length - 5} more" : "");
    }

    private async Task EditGroup(PeripheralGroup? group)
    {
        if (session.Current is null || owner.ActivePlatform is not { } platform)
            return;
        var openInstance = session.OpenInstance;
        var action = group is null ? "Add group" : "Rename group";
        var values = await Ui.EditFields(owner, action,
            [new("Group name", group?.Name, RequiredMessage: "Enter a group name.")], action);
        if (values is null)
            return;
        if (session.OpenInstance != openInstance || owner.ActivePlatform != platform || session.Current is not { } project)
        {
            owner.Report("Project or platform changed. Open the group editor again.");
            return;
        }
        if (group is null)
        {
            var created = session.AddGroup(platform, values[0]);
            if (!created.Name.Contains(groupSearch.Text?.Trim() ?? "", StringComparison.OrdinalIgnoreCase))
                groupSearch.Clear();
            owner.RefreshContext();
            Refresh(created.Id);
            groupList.ScrollIntoView(created);
            owner.Report($"Added “{created.Name}”. Select Save to keep your changes.");
        }
        else
            Commit(project with { Groups = project.Groups.Replace(group, group with { Name = values[0] }) },
                "Group updated.", group.Id);
    }

    private async Task DeleteGroup()
    {
        if (Group is not { } group || !await Ui.Confirm(owner, "Delete group", $"Delete “{group.Name}” from the active platform?", "Delete"))
            return;
        var project = session.RequireProject();
        Commit(project with { Groups = project.Groups.Remove(group) }, "Group deleted. Devices are still in the shared inventory.");
    }

    private async Task EditDevice(Peripheral? device)
    {
        if (session.Current is null)
            return;
        var openInstance = session.OpenInstance;
        var values = await Ui.Edit(owner, device is null ? "Add inventory device" : "Edit inventory device",
            ("Device name", device?.Name), ("Vendor ID (four hex digits)", device?.VendorId),
            ("Product ID (four hex digits)", device?.ProductId), ("Serial number (optional)", device?.SerialNumber));
        if (values is null)
            return;
        if (session.OpenInstance != openInstance || session.Current is not { } project)
        {
            owner.Report("Project changed. Open the device editor again.");
            return;
        }
        var updated = new Peripheral(device?.Id ?? Guid.NewGuid(), values[0], values[1].ToUpperInvariant(),
            values[2].ToUpperInvariant(), values[3].Length == 0 ? null : values[3]);
        Commit(project with { Inventory = device is null ? project.Inventory.Add(updated) : project.Inventory.Replace(device, updated) },
            "Shared inventory updated.", deviceId: updated.Id);
    }

    private async Task DeleteDevice()
    {
        if (Device is not { } device || !await Ui.Confirm(owner, "Delete device",
            $"Delete “{device.Name}” from the shared inventory and remove it from every group?", "Delete"))
            return;
        var project = session.RequireProject();
        foreach (var group in Inventory.GetDetail(project, device.Id)!.Groups)
            project = Inventory.SetMembership(project, group.Platform, group.Id, group.MemberIds.Remove(device.Id));
        Commit(project with { Inventory = project.Inventory.Remove(device) }, "Device and its memberships deleted.");
    }

    private Task ToggleMembership()
    {
        if (Group is { } group && Device is { } device)
        {
            var members = group.MemberIds.Contains(device.Id)
                ? group.MemberIds.Remove(device.Id) : group.MemberIds.Add(device.Id);
            Commit(Inventory.SetMembership(session.RequireProject(), group.Platform, group.Id, members),
                $"Membership updated for {group.Name}.");
        }
        return Task.CompletedTask;
    }

    private async Task ImportCsv(Func<Task<(string Source, string Text)?>> read, bool practice = false)
    {
        if (Group is not { } group || session.Current is null || (practice && !SampleProject.IsPracticeGroup(group)))
            return;
        var openInstance = session.OpenInstance;
        if (await read() is not { } csv)
            return;
        if (ResolveDestination() is not { } destination)
        {
            owner.Report(CsvWindow.ContextChanged);
            return;
        }
        var count = await new CsvWindow(owner, session, destination, csv.Source, csv.Text, ResolveDestination, practice)
            .ShowDialog<int>(owner);
        if (count > 0)
        {
            owner.RefreshContext();
            var name = ResolveDestination()?.Name ?? destination.Name;
            owner.Report($"Imported {count} selected CSV {(count == 1 ? "row" : "rows")} into {name}.");
        }

        PeripheralGroup? ResolveDestination() =>
            session.OpenInstance == openInstance && owner.ActivePlatform == group.Platform
                ? session.Current?.Groups.FirstOrDefault(candidate => candidate.Id == group.Id && candidate.Platform == group.Platform)
                : null;
    }

    private void Commit(Project project, string status, Guid? groupId = null, Guid? deviceId = null)
    {
        session.Update(project);
        owner.RefreshContext();
        if (groupId is not null || deviceId is not null)
            Refresh(groupId, deviceId);
        owner.Report(status);
    }
}
