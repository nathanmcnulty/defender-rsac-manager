using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Themes.Fluent;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) =>
        AppBuilder.Configure<BenchmarkApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}

public sealed class BenchmarkApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new DeviceWindow();
        base.OnFrameworkInitializationCompleted();
    }
}

internal sealed class DeviceWindow : Window
{
    private const int PageSize = 25;
    private readonly Button import = new() { Content = "Import devices" };
    private readonly TextBox filter = new() { PlaceholderText = "Filter devices", Width = 260, IsEnabled = false };
    private readonly Button previous = new() { Content = "Previous" };
    private readonly Button next = new() { Content = "Next" };
    private readonly TextBlock status = new();
    private readonly StackPanel body = new();
    private string[][] devices = [];
    private string[][] matches = [];
    private int page = 1;
    private bool imported;

    public DeviceWindow()
    {
        Title = "Device benchmark";
        Width = 960;
        Height = 760;
        var root = new StackPanel { Margin = new Thickness(20), Spacing = 8 };
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        toolbar.Children.Add(import);
        toolbar.Children.Add(filter);
        toolbar.Children.Add(previous);
        toolbar.Children.Add(next);
        root.Children.Add(toolbar);
        root.Children.Add(status);
        root.Children.Add(CreateRow(["Device", "Platform", "Team", "Status"]));
        root.Children.Add(body);
        Content = new ScrollViewer { Content = root };
        import.Click += (_, _) => Import();
        filter.TextChanged += (_, _) => ApplyFilter();
        previous.Click += (_, _) => MovePage(-1);
        next.Click += (_, _) => MovePage(1);
        Render();
        var results = Environment.GetEnvironmentVariable("DESKTOP_BENCH_EVENTS");
        if (!string.IsNullOrEmpty(results))
            Opened += async (_, _) => await RunBenchmark(results);
    }

    private void Import()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "devices.tsv");
            var importedDevices = File.ReadAllLines(path).Skip(1).Select(line => line.Split('\t')).ToArray();
            if (importedDevices.Any(row => row.Length != 4))
                throw new InvalidDataException("Expected four columns per device.");
            devices = importedDevices;
            imported = true;
            filter.IsEnabled = true;
            ApplyFilter();
        }
        catch (Exception error)
        {
            status.Text = $"Import failed: {error.Message}";
        }
    }

    private void ApplyFilter()
    {
        var query = filter.Text ?? "";
        matches = devices.Where(row => row.Any(cell => cell.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        page = 1;
        Render();
    }

    private void MovePage(int offset)
    {
        page = Math.Clamp(page + offset, 1, PageCount);
        Render();
    }

    private int PageCount => Math.Max(1, (matches.Length + PageSize - 1) / PageSize);

    private void Render()
    {
        body.Children.Clear();
        foreach (var row in matches.Skip((page - 1) * PageSize).Take(PageSize))
            body.Children.Add(CreateRow(row));
        status.Text = imported ? $"{matches.Length} devices · Page {page} of {PageCount}" : "Import devices to begin";
        previous.IsEnabled = page > 1;
        next.IsEnabled = page < PageCount;
    }

    private static Grid CreateRow(string[] values)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), Height = 24 };
        for (var i = 0; i < values.Length; i++)
        {
            var cell = new TextBlock { Text = values[i] };
            Grid.SetColumn(cell, i);
            row.Children.Add(cell);
        }
        return row;
    }

    private Task AfterFrames()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RequestAnimationFrame(_ => RequestAnimationFrame(_ => completion.SetResult()));
        return completion.Task;
    }

    private async Task RunBenchmark(string results)
    {
        void Emit(object message) => File.AppendAllText(results, JsonSerializer.Serialize(message) + "\n");

        async Task Measure(string name, Action action)
        {
            var start = Stopwatch.GetTimestamp();
            action();
            await AfterFrames();
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var rows = body.Children.Cast<Grid>()
                .Select(row => row.Children.Cast<TextBlock>().Select(cell => cell.Text).ToArray()).ToArray();
            Emit(new { name, elapsed_ms = elapsed, status = status.Text, rows });
        }

        await AfterFrames();
        Emit(new { name = "ready", unix_ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        await Task.Delay(1500);
        await Measure("import", Import);
        foreach (var query in new[] { "engineering", "blocked", "device-099" })
            await Measure($"filter:{query}", () => filter.Text = query);
        await Measure("next", () => MovePage(1));
        Emit(new { name = "done" });
    }
}
