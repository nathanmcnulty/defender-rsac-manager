using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using DeviceControl.Hunting;
using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed class CsvWindow : Window
{
    internal sealed record ApplyResult(int DevicesAdded, int MembershipsAdded, int UnchangedRows);

    internal const string ContextChanged = "Project or platform changed. Start the CSV import again.";

    private const string MappingPrompt = "Map the name, vendor ID and product ID before previewing.";
    private readonly TextBlock status = Ui.Text("");

    internal CsvWindow(Window owner, ProjectSession session, PeripheralGroup group, string source, string csv,
        Func<PeripheralGroup?> resolveDestination, bool practice = false)
    {
        Title = "Map and preview inventory CSV";
        Classes.Add("workspace");
        Width = 800;
        Height = practice ? 455 : 640;
        MinWidth = 620;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        if (owner.Screens.ScreenFromWindow(owner) is { } screen)
        {
            // Leave room for window decorations and avoid centering on an oversized owner.
            var area = screen.WorkingArea.Size.ToSize(screen.Scaling);
            Width = Math.Clamp(area.Width - 32, MinWidth, Width);
            Height = Math.Clamp(area.Height - 48, MinHeight, Height);
            if (owner.Bounds.Width > area.Width || owner.Bounds.Height > area.Height)
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        var headers = CsvImport.ReadHeaders(new StringReader(csv));
        var marked = headers.Any(HuntingResults.IsCsvSourceHeader);
        var originHelp = practice ? "Built-in synthetic inventory for this practice group." : marked
            ? "Hunting marker detected. This file will be treated as a Hunting export regardless of the origin selected."
            : "Leave Unclassified if the source is unknown. Choose Independent inventory only if you know the file came from an inventory source outside Hunting.";
        var origin = new ComboBox
        {
            ItemsSource = new[] { "Unclassified", "Independent inventory" },
            SelectedIndex = practice ? 1 : 0,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetName(origin, "CSV origin");
        AutomationProperties.SetHelpText(origin, originHelp);
        var name = Picker(headers);
        var vendor = Picker(headers);
        var product = Picker(headers);
        var serial = Picker(headers, optional: true);
        var destinationLabel = Ui.Text(DestinationText(group), 17, true);
        destinationLabel.MaxLines = 2;
        destinationLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(destinationLabel, destinationLabel.Text);
        var rows = new ListBox { Classes = { "workspace-list" } };
        AutomationProperties.SetName(rows, "CSV preview rows");
        if (!marked)
        {
            name.SelectedItem = UniqueHeader(headers, "Name", "Device name");
            vendor.SelectedItem = UniqueHeader(headers, "Vendor", "Vendor ID");
            product.SelectedItem = UniqueHeader(headers, "Product", "Product ID");
            serial.SelectedItem = UniqueHeader(headers, "Serial", "Serial number") ?? "(Unmapped)";
        }
        status.Text = name.SelectedItem is not null && vendor.SelectedItem is not null && product.SelectedItem is not null
            ? "Review the column mappings, then preview the rows."
            : MappingPrompt;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var selectionStatus = Ui.Text("0 rows selected");
        AutomationProperties.SetLiveSetting(selectionStatus, AutomationLiveSetting.Polite);
        ImportPreview? preview = null;
        PreviewRow[] previewRows = [];
        var readyCount = 0;
        var selectedCount = 0;
        var updatingSelection = false;
        var selectReady = new Button { Content = "Select ready rows", IsEnabled = false };
        var clearSelection = new Button { Content = "Clear selection", IsEnabled = false };
        var apply = Ui.Button("Apply selected", () =>
        {
            if (preview is null || selectedCount == 0)
                return;
            Run(() =>
            {
                var destination = RequireDestination();
                var inventoryCount = session.RequireProject().Inventory.Length;
                session.Apply(preview, previewRows.Where(row => row.IsSelected).Select(row => row.Import.Line),
                    destination.Platform, destination.Id);
                var devicesAdded = session.RequireProject().Inventory.Length - inventoryCount;
                var membershipsAdded = RequireDestination().MemberIds.Length - destination.MemberIds.Length;
                Close(new ApplyResult(devicesAdded, membershipsAdded, selectedCount - membershipsAdded));
            });
        });
        apply.Classes.Add("workspace-primary");
        apply.IsEnabled = false;
        selectReady.Click += (_, _) => ChangeSelection(selectReadyRows: true);
        Action<int> selectionChanged = delta =>
        {
            selectedCount += delta;
            if (!updatingSelection)
                UpdateSelection();
        };
        rows.ItemTemplate = new FuncDataTemplate<PreviewRow>((item, _) =>
        {
            if (item is null)
                return new TextBlock();
            var row = item.Import;
            var device = row.Peripheral;
            var description = $"Line {row.Line} · {row.Status}";
            if (device is not null)
            {
                description += $" · Device: {device.Name} · {device.VendorId}:{device.ProductId}";
                if (device.SerialNumber is { } serialNumber)
                    description += $" · {serialNumber}";
            }
            if (row.DuplicateOfLine is { } earlier)
                description += $" · Reuses line {earlier}";
            else if (row.Status == ImportStatus.Duplicate)
                description += " · Reuses existing inventory";
            if (row.Status == ImportStatus.Invalid)
                description += " · " + string.Join(" ", row.Issues.Select(issue => issue.Message));
            var label = Ui.Text(description);
            if (row.Status == ImportStatus.Invalid)
            {
                label.Bind(TextBlock.ForegroundProperty, new Binding(nameof(Foreground))
                {
                    RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor)
                    {
                        AncestorType = typeof(ListBoxItem)
                    }
                });
            }
            var box = new CheckBox
            {
                Content = label,
                IsEnabled = row.Status != ImportStatus.Invalid
            };
            AutomationProperties.SetName(box, description);
            box.Bind(CheckBox.IsCheckedProperty, new Binding(nameof(PreviewRow.IsSelected))
            {
                Source = item,
                Mode = BindingMode.TwoWay
            });
            return box;
        });
        rows.AddHandler(KeyDownEvent, (_, e) =>
        {
            // Arrow navigation focuses ListBoxItem; Space should also work from that focus target.
            if (e.Key == Key.Space && e.Source is ListBoxItem { Content: PreviewRow row })
            {
                row.IsSelected = !row.IsSelected;
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        var previewButton = Ui.Button("Preview rows", Preview);
        void Preview()
        {
            Reset();
            Run(() =>
            {
                var destination = RequireDestination();
                if (name.SelectedItem is not string n || vendor.SelectedItem is not string v ||
                    product.SelectedItem is not string p)
                    throw new InvalidOperationException(MappingPrompt);
                var mapping = new CsvMapping(n, v, p, serial.SelectedIndex > 0 ? (string?)serial.SelectedItem : null);
                var project = session.RequireProject();
                using var reader = new StringReader(csv);
                var independent = origin.SelectedIndex == 1;
                preview = independent && !marked
                    ? CsvImport.Preview(project, reader, mapping)
                    : CsvImport.Preview(project, reader, mapping, (line, sourceHeaders, values, sourceMapping) =>
                        MapRecord(destination.Platform, source, line, sourceHeaders, values, sourceMapping,
                            independent ? CsvOrigin.IndependentInventory : CsvOrigin.Unclassified));
                previewRows = preview.Rows.Select(row => new PreviewRow(row, selectionChanged)).ToArray();
                readyCount = preview.Rows.Count(row => row.Status == ImportStatus.Ready);
                var duplicates = preview.Rows.Count(row => row.Status == ImportStatus.Duplicate);
                var invalid = previewRows.Length - readyCount - duplicates;
                rows.ItemsSource = previewRows;
                var guidance = previewRows.Length == 0 ? "No data rows found."
                    : readyCount + duplicates == 0 ? "Review the issues in the preview."
                    : "Select ready rows adds to your selection. Check duplicates individually to reuse inventory.";
                status.Text = $"{readyCount} ready · {duplicates} duplicate · {invalid} invalid. {guidance}";
                UpdateSelection();
            });
        }
        clearSelection.Click += (_, _) =>
        {
            if (clearSelection.IsFocused)
                (selectReady.IsEnabled ? selectReady : practice ? (Control)rows : previewButton).Focus(NavigationMethod.Tab);
            ChangeSelection(selectReadyRows: false);
        };
        foreach (var picker in new[] { name, vendor, product, serial, origin })
            picker.SelectionChanged += (_, _) =>
            {
                var hadPreview = preview is not null;
                Reset();
                status.Text = hadPreview ? "Mapping or origin changed. Preview the rows again."
                    : name.SelectedIndex < 0 || vendor.SelectedIndex < 0 || product.SelectedIndex < 0 ? MappingPrompt
                    : "Preview the rows to review them before applying.";
            };

        var originRow = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12 };
        originRow.Place(LabeledPicker("CSV origin", origin), 0);
        originRow.Place(Ui.Text(originHelp), 0, 1);
        var mappingFields = Ui.Stack(
            Ui.Actions(LabeledPicker("Name (required)", name), LabeledPicker("Vendor ID (required)", vendor),
                LabeledPicker("Product ID (required)", product), LabeledPicker("Serial number (optional)", serial)),
            originRow);
        mappingFields.Spacing = 6;
        if (practice)
            mappingFields.Children.Add(previewButton);
        Control mapping = practice
            ? new Expander { Header = "Column mapping", Content = mappingFields, MaxWidth = 760 }
            : mappingFields;
        var selectionTools = practice ? Ui.Actions(selectReady, clearSelection)
            : Ui.Actions(previewButton, selectReady, clearSelection);
        var mappingControls = Ui.Stack(mapping, selectionTools, status);
        mappingControls.Spacing = 6;
        var layout = new Grid
        {
            RowDefinitions = new("Auto,Auto,*,Auto"),
            Margin = new Thickness(12),
            RowSpacing = 6
        };
        var summary = Ui.Stack(destinationLabel, Ui.Caption(source));
        summary.Spacing = 2;
        layout.Place(summary, 0);
        // Bound wrapped controls so the virtualized preview always has its own viewport.
        layout.Place(new ScrollViewer { Content = mappingControls, MaxHeight = 230 }, 1);
        layout.Place(rows, 2);
        var cancel = Ui.Button("Cancel", () => Close());
        cancel.Classes.Add("workspace-quiet");
        cancel.IsCancel = true;
        selectionStatus.VerticalAlignment = VerticalAlignment.Center;
        layout.Place(Ui.Actions(apply, cancel, selectionStatus), 3);
        Content = layout;
        if (practice)
            Preview();
        Opened += (_, _) =>
        {
            var first = practice ? (selectReady.IsEnabled ? (Control)selectReady : rows) : name;
            first.Focus(NavigationMethod.Tab);
        };

        PeripheralGroup RequireDestination()
        {
            var destination = resolveDestination() ?? throw new InvalidOperationException(ContextChanged);
            destinationLabel.Text = DestinationText(destination);
            ToolTip.SetTip(destinationLabel, destinationLabel.Text);
            return destination;
        }

        void Reset()
        {
            preview = null;
            rows.ItemsSource = null;
            previewRows = [];
            readyCount = 0;
            selectedCount = 0;
            UpdateSelection();
        }

        void ChangeSelection(bool selectReadyRows)
        {
            updatingSelection = true;
            foreach (var row in previewRows)
            {
                if (!selectReadyRows || row.Import.Status == ImportStatus.Ready)
                    row.IsSelected = selectReadyRows;
            }
            updatingSelection = false;
            UpdateSelection();
        }

        void UpdateSelection()
        {
            selectReady.IsEnabled = readyCount > 0;
            clearSelection.IsEnabled = apply.IsEnabled = selectedCount > 0;
            selectionStatus.Text = selectedCount == 1 ? "1 row selected" : $"{selectedCount} rows selected";
        }
    }

    private static (PeripheralCandidate? Candidate, ValidationIssue? Error) MapRecord(
        Platform platform, string source, long line, IReadOnlyList<string> headers, IReadOnlyList<string> values,
        CsvMapping mapping, CsvOrigin origin)
    {
        var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < headers.Count; i++)
            fields.Add(headers[i], values[i]);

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
            return (null, new("csv", "Rows from Hunting or an unknown source require macOS field validation before import."));
        if (input.HasAmbiguousCsvSerial)
            return (null, new("serialNumber", "The serial may have changed during spreadsheet export. Use the original serial from the source."));
        return (null, new("csv", "Use a device name, four hexadecimal characters for each ID, and the original serial number if provided."));
    }

    private static string DestinationText(PeripheralGroup group) =>
        $"Destination · {MainWindow.PlatformLabel(group.Platform)} / {group.Name}";

    private static Control LabeledPicker(string label, ComboBox picker)
    {
        AutomationProperties.SetName(picker, label);
        return new StackPanel { Spacing = 3, Children = { Ui.Text(label), picker } };
    }

    private static string? UniqueHeader(IEnumerable<string> headers, params string[] labels)
    {
        var matches = headers.Where(header => labels.Contains(header, StringComparer.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static ComboBox Picker(IEnumerable<string> headers, bool optional = false) => new()
    {
        ItemsSource = optional ? new[] { "(Unmapped)" }.Concat(headers).ToArray() : headers.ToArray(),
        SelectedIndex = optional ? 0 : -1,
        PlaceholderText = "Choose a column",
        Width = 172,
        ItemTemplate = new FuncDataTemplate<string>((header, _) =>
        {
            var label = new TextBlock { Text = header, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(label, header);
            return label;
        })
    };

    private sealed class PreviewRow(ImportRow import, Action<int> selectionChanged) : INotifyPropertyChanged
    {
        private static readonly PropertyChangedEventArgs SelectionProperty = new(nameof(IsSelected));
        private bool isSelected;

        internal ImportRow Import { get; } = import;
        public event PropertyChangedEventHandler? PropertyChanged;

        public bool IsSelected
        {
            get => isSelected;
            set
            {
                if (isSelected == value || Import.Status == ImportStatus.Invalid)
                    return;
                isSelected = value;
                selectionChanged(value ? 1 : -1);
                PropertyChanged?.Invoke(this, SelectionProperty);
            }
        }
    }

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception error) { status.Text = Ui.Error(error); }
    }
}
