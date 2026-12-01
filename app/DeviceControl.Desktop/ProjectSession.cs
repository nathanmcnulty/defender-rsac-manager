using DeviceControl.Projects;

namespace DeviceControl.Desktop;

internal sealed class ProjectSession
{
    private ProjectStore? store;
    private ProjectSnapshot? snapshot;
    internal Project? Current { get; private set; }
    internal long OpenInstance { get; private set; }
    internal string? Path => store?.Path;
    internal int? FormatVersion => snapshot?.FormatVersion;
    internal bool IsDirty => Current is not null && !ReferenceEquals(Current, snapshot?.Project);

    internal void Create(string path, string name)
    {
        var next = new ProjectStore(path);
        Install(next, next.Create(Project.Create(name.Trim())));
        OpenInstance++;
    }

    internal PeripheralGroup AddGroup(Platform platform, string name)
    {
        var project = RequireProject();
        var group = new PeripheralGroup(Guid.NewGuid(), name, platform, []);
        Update(project with { Groups = project.Groups.Add(group) });
        return group;
    }

    internal void Open(string path)
    {
        var next = new ProjectStore(path);
        Install(next, next.Load());
        OpenInstance++;
    }

    internal void Close()
    {
        store = null;
        snapshot = null;
        Current = null;
        OpenInstance++;
    }

    internal void Save()
    {
        if (store is not null && snapshot is not null && IsDirty)
            Install(store, store.Save(snapshot, RequireProject()));
    }

    private void Install(ProjectStore next, ProjectSnapshot version)
    {
        store = next;
        snapshot = version;
        Current = version.Project;
    }

    internal Project RequireProject() => Current ?? throw new InvalidOperationException("Open or create a project first.");

    internal void Update(Project project)
    {
        var issues = ProjectValidation.Validate(project);
        if (!issues.IsEmpty)
            throw new ProjectValidationException(issues);
        Current = project;
    }

    internal void Apply(ImportPreview preview, IEnumerable<long> lines, Platform platform, Guid groupId) =>
        Update(InventoryImport.Apply(RequireProject(), preview, lines, platform, groupId));
}
