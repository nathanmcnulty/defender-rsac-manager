using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using DeviceControl.Desktop.Policies;

namespace DeviceControl.Desktop;

internal static class PolicyComparisonWindow
{
    internal sealed record HandoffChoice(OfflinePolicies.PolicyChoice Baseline, PolicyComparison Comparison);

    internal static Task<HandoffChoice?> Show(Window owner, OfflinePolicies.PolicyChoice candidate,
        PolicyEditorService candidateEditor, IReadOnlyList<OfflinePolicies.PolicyChoice> baselines,
        OfflinePolicies.PolicyChoice? initialBaseline = null)
    {
        var choices = new ComboBox { ItemsSource = baselines, PlaceholderText = "Choose a baseline policy" };
        AutomationProperties.SetName(choices, "Baseline policy");
        var report = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetName(report, "Policy comparison");
        ScrollViewer.SetVerticalScrollBarVisibility(report, ScrollBarVisibility.Auto);
        var layout = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 12, Margin = new(20) };
        layout.Place(Ui.Stack(Ui.Text($"Candidate · {candidate.Label}", 16, true), choices), 0);
        layout.Place(report, 1);
        var dialog = new Window
        {
            Title = "Compare policies",
            Width = 640,
            Height = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = layout
        };
        HandoffChoice? selected = null;
        var close = Ui.Button("Close", () => dialog.Close());
        close.IsCancel = true;
        var export = Ui.Button("Export compared handoff", () => dialog.Close(selected));
        export.IsEnabled = false;
        layout.Place(Ui.Actions(export, close), 2);
        report.Text = "Choose a project policy as the baseline for this comparison.";
        choices.SelectionChanged += (_, _) =>
        {
            selected = null;
            export.IsEnabled = false;
            if (choices.SelectedItem is not OfflinePolicies.PolicyChoice baseline)
                return;
            try
            {
                var comparison = PolicyComparison.Compare(OfflinePolicies.Read(baseline.Policy), candidateEditor);
                report.Text = Format(comparison);
                selected = new(baseline, comparison);
                export.IsEnabled = true;
            }
            catch (Exception exception)
            {
                report.Text = Ui.Error(exception);
            }
        };
        choices.SelectedItem = baselines.FirstOrDefault(baseline => baseline.Policy.Id == initialBaseline?.Policy.Id);
        dialog.Opened += (_, _) => choices.Focus(NavigationMethod.Tab);
        return dialog.ShowDialog<HandoffChoice?>(owner);
    }

    private static string Format(PolicyComparison comparison)
    {
        if (!comparison.FilesDiffer)
            return "The exported policy files match.";

        var lines = new List<string>();
        if (comparison.OrderChanged)
            lines.Add("The order of existing groups or rules changed.");
        if (comparison.Changes.Count == 0)
            lines.Add("The exported files differ outside the group and rule summaries.");

        foreach (var change in comparison.Changes)
        {
            var item = change.Item;
            lines.Add($"{change.Kind} · {item.Kind} · {item.Name} · {item.Id}");
            var before = change.Before?.Inspection ?? [];
            var after = change.After?.Inspection ?? [];
            if (change.Before is { } old && change.After is { } current && old.Item.Name != current.Item.Name)
                lines.Add($"  Name · {old.Item.Name} → {current.Item.Name}");
            if (before.SequenceEqual(after))
                lines.Add("  Source differs. Inspect the original fields for this item.");
            else
            {
                AddFields(lines, "Before", before);
                AddFields(lines, "After", after);
            }
            lines.Add("");
        }

        lines.Add("Review the exported source for document settings and additional conditions. Validate endpoint behavior separately.");
        return string.Join(Environment.NewLine, lines);
    }

    private static void AddFields(List<string> lines, string title, IReadOnlyList<PolicyInspectionField> fields)
    {
        if (fields.Count == 0)
            return;
        lines.Add($"  {title}");
        foreach (var field in fields)
            lines.Add($"    {field.Label} · {field.Value.ReplaceLineEndings(" / ")}");
    }
}
