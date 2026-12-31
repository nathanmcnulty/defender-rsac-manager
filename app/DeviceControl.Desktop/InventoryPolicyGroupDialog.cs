using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using DeviceControl.Desktop.Policies;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal static class InventoryPolicyGroupDialog
{
    internal sealed record Result(string Name, UsbInventoryMatch Match);

    private sealed record DeviceChoice(Peripheral Device)
    {
        internal UsbInventoryMatch? Match { get; } =
            UsbInventoryMatch.FromIdentifiers(Device.VendorId, Device.ProductId, Device.SerialNumber);

        public override string ToString() =>
            $"{Device.Name} · {Device.VendorId}:{Device.ProductId} · {Device.SerialNumber ?? "No serial number"}";
    }

    internal static Task<Result?> Show(Window owner, string policyLabel, Platform platform, IEnumerable<Peripheral> inventory)
    {
        var devices = new ComboBox
        {
            PlaceholderText = "Select an inventory device",
            ItemsSource = inventory.OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
                .Select(device => new DeviceChoice(device)).ToArray(),
            MaxDropDownHeight = 220,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(devices, "Inventory device");
        var name = Ui.Input("Policy group name");
        var matchText = Ui.Text("Select a device to preview its match criteria.");
        AutomationProperties.SetLiveSetting(matchText, AutomationLiveSetting.Polite);
        var body = Ui.Stack(Ui.Caption($"Add a removable-media group to {policyLabel}."),
            Ui.Text("Inventory device"), devices, Ui.Text("Policy group name"), name,
            Ui.Text("Match criteria", 14, true), matchText,
            Ui.Caption("To use the new group, add it to a policy rule."));
        var panel = Ui.Stack(new ScrollViewer
        {
            Content = body,
            MaxHeight = Math.Clamp(owner.Bounds.Height - 108, 165, 430),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        });
        panel.Margin = new Thickness(24);
        var dialog = Ui.Dialog("Create group from inventory", panel);
        var create = Ui.Button("Create group", () =>
        {
            if (devices.SelectedItem is DeviceChoice { Match: { } match } && !string.IsNullOrWhiteSpace(name.Text))
                dialog.Close(new Result(name.Text.Trim(), match));
        });
        create.IsDefault = true;
        create.IsEnabled = false;
        var cancel = Ui.Button("Cancel", () => dialog.Close());
        cancel.IsCancel = true;
        panel.Children.Add(Ui.Actions(create, cancel));
        string? suggestedName = null;
        devices.SelectionChanged += (_, _) =>
        {
            var selected = devices.SelectedItem as DeviceChoice;
            var useSuggestion = string.IsNullOrWhiteSpace(name.Text) || name.Text == suggestedName;
            suggestedName = selected?.Device.Name;
            if (useSuggestion)
                name.Text = suggestedName;
            matchText.Text = selected?.Match is { } match
                ? $"All conditions must match\nRemovable media\n{VendorAndProduct(match)}\nSerial number: {match.SerialNumber}"
                : "Choose a device with four-digit USB vendor and product IDs and a literal serial number. Serial numbers can use letters, digits, periods, underscores and hyphens.";
            UpdateCreate();
        };
        name.TextChanged += (_, _) => UpdateCreate();
        dialog.Opened += (_, _) => devices.Focus(NavigationMethod.Tab);
        return dialog.ShowDialog<Result?>(owner);

        string VendorAndProduct(UsbInventoryMatch match) => platform == Platform.Windows
            ? $"USB vendor and product: {match.VendorId}_{match.ProductId}"
            : $"USB vendor ID: {match.VendorId}\nUSB product ID: {match.ProductId}";

        void UpdateCreate() => create.IsEnabled = devices.SelectedItem is DeviceChoice { Match: not null } &&
            !string.IsNullOrWhiteSpace(name.Text);
    }
}
