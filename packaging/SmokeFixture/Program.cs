using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace PackagingSmoke;

internal sealed class FixtureApp : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is not ["--smoke"])
        {
            Console.Error.WriteLine("Launch the packaging fixture with --smoke.");
            return 2;
        }

        return AppBuilder.Configure<FixtureApp>()
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args);
    }

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new Window
            {
                Title = "Avalonia packaging fixture",
                Width = 420,
                Height = 160,
                Content = new TextBlock { Text = "Synthetic package smoke" }
            };

            window.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (!window.IsVisible || window.TryGetPlatformHandle() is null)
                {
                    desktop.Shutdown(1);
                    return;
                }

                var projectDirectory = Environment.GetEnvironmentVariable("DEVICECONTROL_SMOKE_PROJECT_DIR");
                if (projectDirectory is null || !Path.IsPathFullyQualified(projectDirectory))
                {
                    desktop.Shutdown(1);
                    return;
                }

                var project = Path.Combine(projectDirectory, "fixture-project.txt");
                const string syntheticProject = "Synthetic packaging fixture project";
                if (!File.Exists(project))
                    File.WriteAllText(project, syntheticProject);
                if (File.ReadAllText(project) != syntheticProject)
                {
                    desktop.Shutdown(1);
                    return;
                }

                Console.WriteLine("SMOKE PASS FixtureWindow");
                desktop.Shutdown(0);
            }, DispatcherPriority.Background);
            desktop.MainWindow = window;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
