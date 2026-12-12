using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace DeviceControl.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--smoke-fixtures"])
            return Smoke.RunFixtures();

        var nativeSmoke = args is ["--smoke"];
        if (!nativeSmoke && args.Length != 0)
        {
            Console.Error.WriteLine("Usage: DeviceControl.Desktop [--smoke | --smoke-fixtures]");
            return 2;
        }

        using var watchdog = nativeSmoke ? new Timer(_ =>
        {
            Console.Error.WriteLine("DESKTOP_SMOKE_FAILED: desktop startup or layout timed out");
            Environment.Exit(1);
        }, null, TimeSpan.FromSeconds(20), Timeout.InfiniteTimeSpan) : null;
        try
        {
            var code = AppBuilder.Configure<App>().UsePlatformDetect()
                .StartWithClassicDesktopLifetime(args);
            if (!nativeSmoke || code != 0)
                return code;
            if (!Smoke.NativePassed)
                throw new InvalidOperationException("The native shell did not complete all view checks.");
            Console.WriteLine("DESKTOP_SMOKE_OK");
            return 0;
        }
        catch (Exception error) when (nativeSmoke)
        {
            Console.Error.WriteLine($"DESKTOP_SMOKE_FAILED: {error.Message}");
            return 1;
        }
    }
}

internal sealed class App : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(new WorkspaceStyles());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;
            if (desktop.Args is ["--smoke"])
                window.Opened += (_, _) => Dispatcher.UIThread.Post(async () => await Smoke.RunNative(window, desktop));
        }
        base.OnFrameworkInitializationCompleted();
    }
}
