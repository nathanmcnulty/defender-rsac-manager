using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed class CsvWindow : Window
{
    internal const string ContextChanged = "Project or platform changed. Start the CSV import again.";

    private readonly ListBox rows = new();
    private readonly HashSet<long> selected = [];
    private readonly TextBlock status = Ui.Text("");
    private ImportPreview? preview;

    internal CsvWindow(ProjectSession session, PeripheralGroup group, string csv, Func<PeripheralGroup?> resolveDestination)
    {
        Title = "Map and preview inventory CSV";
        Width = 800;
        Height = 610;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var headers = CsvImport.ReadHeaders(new StringReader(csv));
        var name = Picker(headers);
        var vendor = Picker(headers);
        var product = Picker(headers);
        var serial = Picker(headers, optional: true);
        var destinationLabel = Ui.Text(DestinationText(group), 17, true);
        var apply = Ui.Button("Apply selected", () =>
        {
            if (preview is null || selected.Count == 0)
                return;
            Run(() =>
            {
                var destination = RequireDestination();
                session.Apply(preview, selected, destination.Platform, destination.Id);
                Close(selected.Count);
            });
        });
        apply.IsEnabled = false;
        rows.ItemTemplate = new FuncDataTemplate<ImportRow>((item, _) =>
        {
            if (item is null)
                return new TextBlock();
            var device = item.Peripheral;
            var description = $"Line {item.Line} · {item.Status}";
            if (device is not null)
                description += $" · {device.Name} · {device.VendorId}:{device.ProductId} · {device.SerialNumber}";
            if (item.DuplicateOfLine is { } earlier)
                description += $" · Reuses line {earlier}";
            else if (item.Status == ImportStatus.Duplicate)
                description += " · Reuses existing inventory";
            if (!item.Issues.IsEmpty)
                description += " · " + string.Join(" ", item.Issues.Select(issue => issue.Message));
            var box = new CheckBox
            {
                Content = Ui.Text(description),
                IsEnabled = item.Status != ImportStatus.Invalid,
                IsChecked = selected.Contains(item.Line)
            };
            box.IsCheckedChanged += (_, _) =>
            {
                if (box.IsChecked == true)
                    selected.Add(item.Line);
                else
                    selected.Remove(item.Line);
                apply.IsEnabled = preview is not null && selected.Count > 0;
            };
            return box;
        });
        var previewButton = Ui.Button("Preview rows", () =>
        {
            Reset();
            Run(() =>
            {
                RequireDestination();
                if (name.SelectedItem is not string n || vendor.SelectedItem is not string v ||
                    product.SelectedItem is not string p)
                    throw new InvalidOperationException("Map the name, vendor ID and product ID before previewing.");
                preview = CsvImport.Preview(session.RequireProject(), new StringReader(csv),
                    new(n, v, p, serial.SelectedIndex > 0 ? (string?)serial.SelectedItem : null));
                rows.ItemsSource = preview.Rows;
                status.Text = $"{preview.Rows.Count(r => r.Status == ImportStatus.Ready)} ready · " +
                    $"{preview.Rows.Count(r => r.Status == ImportStatus.Duplicate)} duplicate · " +
                    $"{preview.Rows.Count(r => r.Status == ImportStatus.Invalid)} invalid. Select rows to apply.";
            });
        });
        foreach (var picker in new[] { name, vendor, product, serial })
            picker.SelectionChanged += (_, _) => { Reset(); status.Text = ""; };

        var layout = new Grid { RowDefinitions = new("Auto,Auto,Auto,*,Auto,Auto"), Margin = new Thickness(20), RowSpacing = 10 };
        layout.Place(destinationLabel, 0);
        layout.Place(Ui.Actions(Ui.Stack(Ui.Text("Name"), name), Ui.Stack(Ui.Text("Vendor ID"), vendor),
            Ui.Stack(Ui.Text("Product ID"), product), Ui.Stack(Ui.Text("Serial number"), serial)), 1);
        layout.Place(previewButton, 2);
        layout.Place(rows, 3);
        layout.Place(status, 4);
        var cancel = Ui.Button("Cancel", () => Close(0));
        cancel.IsCancel = true;
        layout.Place(Ui.Actions(apply, cancel), 5);
        Content = layout;

        PeripheralGroup RequireDestination()
        {
            var destination = resolveDestination() ?? throw new InvalidOperationException(ContextChanged);
            destinationLabel.Text = DestinationText(destination);
            return destination;
        }

        void Reset()
        {
            preview = null;
            rows.ItemsSource = null;
            selected.Clear();
            apply.IsEnabled = false;
        }
    }

    private static string DestinationText(PeripheralGroup group) =>
        $"Destination · {MainWindow.PlatformLabel(group.Platform)} / {group.Name}";

    private static ComboBox Picker(IEnumerable<string> headers, bool optional = false) => new()
    {
        ItemsSource = optional ? new[] { "(Unmapped)" }.Concat(headers).ToArray() : headers.ToArray(),
        SelectedIndex = optional ? 0 : -1,
        MinWidth = 135,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception error) { status.Text = Ui.Error(error); }
    }
}
