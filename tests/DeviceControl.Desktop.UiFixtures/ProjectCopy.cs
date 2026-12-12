using DeviceControl.Desktop;
using DeviceControl.Projects;

internal sealed partial class FixtureApp
{
    private static async Task ExerciseSaveCopy(MainWindow window, ScriptedPicker pickers, string root)
    {
        var source = Path.Combine(root, "copy-source.dcproject");
        var target = Path.Combine(root, "copy-recovered.dcproject");
        var occupied = Path.Combine(root, "copy-existing.dcproject");
        var store = new ProjectStore(source);
        var original = store.Create(Project.Create("Local project"));
        var session = window.Session;
        session.Open(source);
        session.AddGroup(Platform.Windows, "Local change");
        window.RefreshContext();
        var instance = session.OpenInstance;
        var external = store.Save(original, original.Project with { Name = "External change" });
        var externalBytes = File.ReadAllBytes(source);
        Click(window, "_Save");
        Require(session.IsDirty && Status(window, "Choose Save a copy"), "Stale save offered no recovery.");

        window.Report("Other activity");
        window.RefreshContext();
        Require(Status(window, "Choose Save a copy"), "Other feedback hid the conflict.");

        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pickers.NewProjectSelection = () => pending.Task;
        Click(window, "Save a copy");
        session.AddGroup(Platform.Windows, "Intervening change");
        window.RefreshContext();
        var edited = session.Current;
        pending.SetResult(target);
        await WaitFor(() => Status(window, "Start Save a copy again.") || File.Exists(target));
        Require(!File.Exists(target) && !File.Exists(target + ".lock") && session.IsDirty &&
            ReferenceEquals(session.Current, edited), "A stale picker wrote a copy or lost an intervening edit.");

        File.WriteAllText(occupied, "Existing data");
        foreach (var path in new string?[] { null, occupied, source })
        {
            pickers.NewProjectSelection = () => Task.FromResult(path);
            Click(window, "Save a copy");
            Require(Status(window, "Choose Save a copy") && session.OpenInstance == instance && session.Path == source && session.IsDirty &&
                ReferenceEquals(session.Current, edited) && File.ReadAllText(occupied) == "Existing data" &&
                store.Load().Revision == external.Revision, "Canceled or failed copy changed a file or the session.");
        }

        pickers.NewProjectSelection = () => Task.FromResult<string?>(target);
        Click(window, "Save a copy");
        var recovered = new ProjectStore(target);
        var project = recovered.Load().Project;
        Require(!Status(window, "Choose Save a copy") && session.OpenInstance != instance && session.Path == target && !session.IsDirty &&
            project.Id == original.Project.Id && project.Name == original.Project.Name && project.Groups.Length == 2,
            "The recovered copy did not preserve the edited project or become active.");
        session.AddGroup(Platform.Windows, "After recovery");
        window.RefreshContext();
        Click(window, "_Save");
        Require(!session.IsDirty && recovered.Load().Project.Groups.Length == 3 &&
            File.ReadAllBytes(source).SequenceEqual(externalBytes), "Save after recovery did not update only the copy.");
        Console.WriteLine("UI_FIXTURE_OK ProjectSaveCopy");
    }
}
