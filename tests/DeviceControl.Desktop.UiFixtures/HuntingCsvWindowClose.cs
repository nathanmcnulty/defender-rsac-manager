using Avalonia.Controls.ApplicationLifetimes;
using DeviceControl.Desktop;
using DeviceControl.Desktop.Hunting;
using DeviceControl.Projects;

internal sealed partial class FixtureApp
{
    private static async Task ExerciseHuntingCsvWindowClose(IClassicDesktopStyleApplicationLifetime desktop, string root)
    {
        var window = new MainWindow();
        window.Show();
        window.Session.Create(Path.Combine(root, "csv-close.dcproject"), "CSV close fixture");
        window.Session.AddGroup(Platform.Windows, "Unsaved group");
        window.SelectView(2);
        var editor = (HuntingEditor)window.ActiveView!;
        window.Close();
        var confirmation = desktop.Windows.Single(dialog => dialog.Owner == window && dialog.Title == "Unsaved project");

        var path = Path.Combine(root, "close-during-export.csv");
        File.WriteAllText(path, "original");
        using var destination = new HuntingCsvDestination(path);
        var backedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var publication = editor.PublishCsvAsync(destination, writer => writer.Write("replacement"), default, (source, target) =>
        {
            backedUp.SetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Timed out waiting to resume CSV publication.");
            ExportFileMove.ToVacantPath(source, target);
        });
        string? backup;
        try
        {
            await backedUp.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(!File.Exists(path), "CSV close fixture did not pause between backup and publication.");
            Click(confirmation, "Discard changes");
            await Idle();
            Require(window.IsVisible && window.Session.IsDirty && window.StatusText?.Contains("CSV export") == true,
                "Discard approval bypassed an in-progress CSV export.");

            window.Session.Save();
            window.SelectView(0);
            window.RefreshContext();
            window.Close();
            Require(window.IsVisible, "Closing after leaving Hunting interrupted CSV publication.");
        }
        finally
        {
            resume.Set();
            backup = await publication;
        }

        Require(File.ReadAllText(path) == "replacement" && backup is not null && File.ReadAllText(backup) == "original",
            "Close attempts damaged the CSV or backup.");
        window.Close();
        await WaitFor(() => !window.IsVisible);
        Console.WriteLine("UI_FIXTURE_OK HuntingCsvWindowClose");
    }
}
