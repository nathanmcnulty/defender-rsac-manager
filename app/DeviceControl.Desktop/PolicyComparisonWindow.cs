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
        var summary = Ui.Caption("");
        summary.IsVisible = false;
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        var layout = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 12, Margin = new(20) };
        layout.Place(Ui.Stack(Ui.Text($"Candidate · {candidate.Label}", 16, true), choices, summary), 0);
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
        const string chooseBaseline = "Choose a project policy as the baseline for this comparison.";
        report.Text = chooseBaseline;
        choices.SelectionChanged += (_, _) =>
        {
            selected = null;
            export.IsEnabled = false;
            summary.IsVisible = false;
            report.Text = chooseBaseline;
            if (choices.SelectedItem is not OfflinePolicies.PolicyChoice baseline)
                return;
            try
            {
                var comparison = PolicyComparison.Compare(OfflinePolicies.Read(baseline.Policy), candidateEditor);
                report.Text = Format(comparison);
                summary.Text = Summarize(comparison);
                summary.IsVisible = true;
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

    private static string Summarize(PolicyComparison comparison)
    {
        if (!comparison.FilesDiffer)
            return "Exported files match.";
        if (comparison.Changes.Count == 0)
            return "Exported files differ. Review the source and ordering.";
        var counts = comparison.Changes.GroupBy(change => change.Kind).OrderBy(group => group.Key)
            .Select(group => $"{group.Count()} {group.Key.ToString().ToLowerInvariant()}");
        var summary = $"Exported files differ · {string.Join(" · ", counts)}";
        return comparison.OrderChanged ? $"{summary} · Item order changed" : summary;
    }

    internal static string Format(PolicyComparison comparison)
    {
        if (!comparison.FilesDiffer)
            return "The exported policy files match.";

        var lines = new List<string>();
        if (comparison.OrderChanged)
            lines.Add("The order of existing groups or rules changed.");
        if (comparison.Changes.Count == 0)
            lines.Add("The exported files differ outside the group and rule summaries.");

        foreach (var change in comparison.Changes.Where(change => change.Kind == PolicyChangeKind.Modified))
            AddChangedFields(lines, change);

        if (comparison.Changes.Count > 0)
            lines.Add("Full item details");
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

    private static void AddChangedFields(List<string> lines, PolicyItemChange change)
    {
        var before = change.Before!;
        var after = change.After!;
        lines.Add($"{after.Item.Kind} · {after.Item.Name} · {after.Item.Id}");
        var firstField = lines.Count;
        if (before.Item.Name != after.Item.Name)
            lines.Add($"  Name: {before.Item.Name} → {after.Item.Name}");

        var previous = before.Inspection.ToLookup(field => field.Label, StringComparer.Ordinal);
        var current = after.Inspection.ToLookup(field => field.Label, StringComparer.Ordinal);
        foreach (var label in previous.Select(group => group.Key).Union(current.Select(group => group.Key), StringComparer.Ordinal))
        {
            var oldFields = previous[label].ToArray();
            var newFields = current[label].ToArray();
            if (!oldFields.SequenceEqual(newFields))
            {
                var repeated = oldFields.Length > 1 || newFields.Length > 1;
                lines.Add($"  {label}: {FieldValues(oldFields, repeated)} → {FieldValues(newFields, repeated)}");
            }
        }
        if (lines.Count == firstField)
            lines.Add(before.Inspection.SequenceEqual(after.Inspection)
                ? "  Source differs. Review the original fields for this item."
                : "  Inspected fields appear in a different order.");
        lines.Add("");
    }

    private static string FieldValues(IReadOnlyList<PolicyInspectionField> fields, bool repeated) =>
        string.Join(" / ", fields.Select((field, index) =>
        {
            var value = field.Value.ReplaceLineEndings(" / ");
            var position = repeated ? $"[{index + 1}] " : "";
            var warning = field.IsWarning ? " (review source)" : "";
            return $"{position}{value}{warning}";
        }).DefaultIfEmpty("(none)"));

    private static void AddFields(List<string> lines, string title, IReadOnlyList<PolicyInspectionField> fields)
    {
        if (fields.Count == 0)
            return;
        lines.Add($"  {title}");
        foreach (var field in fields)
            lines.Add($"    {field.Label} · {field.Value.ReplaceLineEndings(" / ")}");
    }
}
