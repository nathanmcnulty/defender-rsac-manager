using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace DeviceControl.Desktop;

internal static class Ui
{
    internal static TextBlock Text(string text, double size = 14, bool bold = false) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        TextWrapping = TextWrapping.Wrap
    };

    internal static TextBlock Caption(string text)
    {
        var label = Text(text, 13);
        label.Classes.Add("workspace-muted");
        return label;
    }

    internal static Button Button(string text, Action action)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => action();
        return button;
    }

    internal static TextBox Input(string label, string? value = null)
    {
        var input = new TextBox { PlaceholderText = label, Text = value };
        AutomationProperties.SetName(input, label);
        return input;
    }

    internal static StackPanel Stack(params Control[] controls) => new StackPanel { Spacing = 10 }.With(controls);

    private static StackPanel With(this StackPanel panel, Control[] controls)
    {
        panel.Children.AddRange(controls);
        return panel;
    }

    internal static WrapPanel Actions(params Control[] controls)
    {
        var panel = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        panel.Children.AddRange(controls);
        return panel;
    }

    internal static void Place(this Grid grid, Control child, int row, int column = 0)
    {
        Grid.SetRow(child, row);
        Grid.SetColumn(child, column);
        grid.Children.Add(child);
    }

    internal static Window Dialog(string title, Control content) => new()
    {
        Title = title,
        Content = content,
        Width = 480,
        SizeToContent = SizeToContent.Height,
        CanResize = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner
    };

    internal static Task<bool> Confirm(Window owner, string title, string message, string action,
        string? summary = null)
    {
        var panel = Stack();
        if (summary is not null)
            panel.Children.Add(Text(summary));
        panel.Children.Add(new ScrollViewer
        {
            Content = Text(message),
            MaxHeight = 250,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        });
        panel.Margin = new Thickness(24);
        var dialog = Dialog(title, panel);
        var cancel = Button("Cancel", () => dialog.Close(false));
        cancel.IsCancel = true;
        panel.Children.Add(Actions(cancel, Button(action, () => dialog.Close(true))));
        dialog.Opened += (_, _) => cancel.Focus();
        return dialog.ShowDialog<bool>(owner);
    }

    internal sealed record EditField(string Label, string? Value, bool Multiline = false, string? RequiredMessage = null,
        Func<TextBox, Control>? Assist = null, string? AdvancedLabel = null, bool PreserveWhitespace = false);

    internal static Task<string[]?> Edit(Window owner, string title, params (string Label, string? Value)[] fields) =>
        EditFields(owner, title, fields.Select(field => new EditField(field.Label, field.Value)).ToArray());

    internal static Task<string[]?> EditFields(Window owner, string title, IReadOnlyList<EditField> fields,
        string action = "Apply", string? description = null)
    {
        var panel = Stack();
        panel.Margin = new Thickness(24);
        var body = Stack();
        if (description is not null)
            body.Children.Add(Text(description));
        panel.Children.Add(fields.Any(field => field.Assist is not null)
            ? new ScrollViewer
            {
                Content = body,
                MaxHeight = Math.Clamp(owner.Bounds.Height - 102, 148, 400),
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
            }
            : body);
        var dialog = Dialog(title, panel);
        var inputs = fields.Select(field => Input(field.Label, field.Value)).ToArray();
        var errors = new TextBlock?[fields.Count];
        for (var index = 0; index < fields.Count; index++)
        {
            var field = fields[index];
            var input = inputs[index];
            input.AcceptsReturn = field.Multiline;
            if (field.Multiline)
                input.MinHeight = 64;
            if (field.Assist is { } assist)
            {
                body.Children.Add(assist(input));
                body.Children.Add(new Expander
                {
                    Header = field.AdvancedLabel ?? field.Label,
                    Content = input,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                });
            }
            else
            {
                body.Children.Add(Text(field.RequiredMessage is null ? field.Label : $"{field.Label} (required)"));
                body.Children.Add(input);
            }
            if (field.RequiredMessage is not { } requiredMessage)
                continue;
            var error = Text(requiredMessage);
            error.IsVisible = false;
            AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
            errors[index] = error;
            body.Children.Add(error);
            input.TextChanged += (_, _) =>
            {
                if (error.IsVisible && !string.IsNullOrWhiteSpace(input.Text))
                {
                    error.IsVisible = false;
                    AutomationProperties.SetHelpText(input, "");
                }
            };
        }
        var cancel = Button("Cancel", () => dialog.Close());
        cancel.IsCancel = true;
        var apply = Button(action, () =>
        {
            var values = inputs.Select((input, index) =>
                (fields[index].PreserveWhitespace ? input.Text : input.Text?.Trim()) ?? "").ToArray();
            for (var index = 0; index < values.Length; index++)
            {
                if (!string.IsNullOrWhiteSpace(values[index]) || errors[index] is not { } error)
                    continue;
                var input = inputs[index];
                AutomationProperties.SetHelpText(input, error.Text);
                error.IsVisible = true;
                input.Focus(NavigationMethod.Tab);
                return;
            }
            dialog.Close(values);
        });
        apply.IsDefault = true;
        panel.Children.Add(Actions(apply, cancel));
        dialog.Opened += (_, _) =>
        {
            if (fields[0].Assist is null)
                inputs[0].Focus(NavigationMethod.Tab);
            else
                body.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault()?.Focus(NavigationMethod.Tab);
        };
        return dialog.ShowDialog<string[]?>(owner);
    }

    internal static string Error(Exception error) => error is DeviceControl.Projects.ProjectValidationException validation
        ? string.Join(Environment.NewLine, validation.Issues.Take(4).Select(issue => $"{issue.Path}: {issue.Message}"))
        : error.Message;
}
