using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using DeviceControl.Hunting;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed class CsvWindow : Window
{
    internal const string ContextChanged = "Project or platform changed. Start the CSV import again.";

    private readonly ListBox rows = new();
    private readonly HashSet<long> selected = [];
    private readonly TextBlock status = Ui.Text("");
    private ImportPreview? preview;

    internal CsvWindow(ProjectSession session, PeripheralGroup group, string source, string csv,
        Func<PeripheralGroup?> resolveDestination)
    {
        Title = "Map and preview inventory CSV";
        Width = 800;
        Height = 610;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var headers = CsvImport.ReadHeaders(new StringReader(csv));
        var marked = headers.Any(HuntingResults.IsCsvSourceHeader);
        var origin = new ComboBox
        {
            ItemsSource = new[] { "Unclassified", "Independent inventory" },
            SelectedIndex = 0
        };
        Avalonia.Automation.AutomationProperties.SetName(origin, "CSV origin");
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
                var destination = RequireDestination();
                if (name.SelectedItem is not string n || vendor.SelectedItem is not string v ||
                    product.SelectedItem is not string p)
                    throw new InvalidOperationException("Map the name, vendor ID and product ID before previewing.");
                var mapping = new CsvMapping(n, v, p, serial.SelectedIndex > 0 ? (string?)serial.SelectedItem : null);
                var project = session.RequireProject();
                using var reader = new StringReader(csv);
                var independent = origin.SelectedIndex == 1;
                preview = independent && !marked
                    ? CsvImport.Preview(project, reader, mapping)
                    : CsvImport.Preview(project, reader, mapping, (line, sourceHeaders, values, sourceMapping) =>
                        MapRecord(destination.Platform, source, line, sourceHeaders, values, sourceMapping,
                            independent ? CsvOrigin.IndependentInventory : CsvOrigin.Unclassified));
                rows.ItemsSource = preview.Rows;
                status.Text = $"{preview.Rows.Count(r => r.Status == ImportStatus.Ready)} ready · " +
                    $"{preview.Rows.Count(r => r.Status == ImportStatus.Duplicate)} duplicate · " +
                    $"{preview.Rows.Count(r => r.Status == ImportStatus.Invalid)} invalid. Select rows to apply.";
            });
        });
        foreach (var picker in new[] { name, vendor, product, serial, origin })
            picker.SelectionChanged += (_, _) => { Reset(); status.Text = ""; };

        var layout = new Grid { RowDefinitions = new("Auto,Auto,Auto,Auto,*,Auto,Auto"), Margin = new Thickness(20), RowSpacing = 10 };
        layout.Place(destinationLabel, 0);
        layout.Place(Ui.Actions(Ui.Stack(Ui.Text("Name"), name), Ui.Stack(Ui.Text("Vendor ID"), vendor),
            Ui.Stack(Ui.Text("Product ID"), product), Ui.Stack(Ui.Text("Serial number"), serial)), 1);
        layout.Place(Ui.Actions(Ui.Stack(Ui.Text("CSV origin"), origin),
            Ui.Text(marked ? "Hunting provenance detected. Hunting restrictions apply."
                : "Choose Independent inventory only when you know the file’s origin.")), 2);
        layout.Place(previewButton, 3);
        layout.Place(rows, 4);
        layout.Place(status, 5);
        var cancel = Ui.Button("Cancel", () => Close(0));
        cancel.IsCancel = true;
        layout.Place(Ui.Actions(apply, cancel), 6);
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

    private static (PeripheralCandidate? Candidate, ValidationIssue? Error) MapRecord(
        Platform platform, string source, long line, IReadOnlyList<string> headers, IReadOnlyList<string> values,
        CsvMapping mapping, CsvOrigin origin)
    {
        var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < headers.Count; i++)
            fields.TryAdd(headers[i], values[i]); // Projects already rejects ambiguous mapped headers.

        var input = MappingInput.FromCsv(platform == Platform.Windows ? DevicePlatform.Windows : DevicePlatform.MacOS,
            new CsvEvidence(source, checked((int)line), fields, origin), key => key switch
            {
                "MediaName" => mapping.Name,
                "MediaVendorId" => mapping.VendorId,
                "MediaProductId" => mapping.ProductId,
                "MediaSerialNumber" => mapping.SerialNumber,
                _ => null
            });
        if (input.ToPeripheralCandidate() is { } candidate)
            return (new(candidate.Name, candidate.VendorId, candidate.ProductId, candidate.SerialNumber), null);
        if (input.RequiresPlatformValidation)
            return (null, new("csv", "Hunting and unclassified CSV require macOS field validation before import."));
        if (input.HasAmbiguousCsvSerial)
            return (null, new("serialNumber", "The serial may be spreadsheet-escaped. Use the original source value."));
        return (null, new("csv", "This row requires a name, four-digit hex IDs, and a literal serial if mapped."));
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
