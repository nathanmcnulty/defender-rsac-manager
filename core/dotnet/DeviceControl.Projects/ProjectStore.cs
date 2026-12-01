using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeviceControl.Projects;

public sealed class ProjectConflictException(string message) : IOException(message);

public sealed class ProjectValidationException(ImmutableArray<ValidationIssue> issues)
    : Exception("The project contains validation errors.")
{
    public ImmutableArray<ValidationIssue> Issues { get; } = issues;
}

public sealed class ProjectSnapshot
{
    internal ProjectSnapshot(string path, Project project, string revision)
    {
        Path = path;
        Project = project;
        Revision = revision;
    }

    internal string Path { get; }
    public Project Project { get; }
    public string Revision { get; }
}

public sealed class ProjectStore
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<Platform>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private sealed record ProjectFile(int Version, Project Project);

    public ProjectStore(string path) => Path = System.IO.Path.GetFullPath(path);

    public string Path { get; }

    public ProjectSnapshot Load()
    {
        var bytes = ReadFile();
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        CheckPropertyNames(root);
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number))
            throw new JsonException("A numeric project version is required.");
        if (number != CurrentVersion)
            throw new NotSupportedException($"Project version {number} is unsupported.");

        var file = root.Deserialize<ProjectFile>(JsonOptions);
        var project = file?.Project ?? throw new JsonException("The project data is missing.");
        EnsureValid(project);
        return new(Path, project, RevisionOf(bytes));
    }

    public ProjectSnapshot Create(Project project) => Write(project, expected: null);

    public ProjectSnapshot Save(ProjectSnapshot expected, Project project)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Path != Path || expected.Project.Id != project.Id)
            throw new ArgumentException("The snapshot must belong to this project file.", nameof(expected));
        return Write(project, expected);
    }

    private ProjectSnapshot Write(Project project, ProjectSnapshot? expected)
    {
        EnsureValid(project);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ProjectFile(CurrentVersion, project), JsonOptions);
        using var writeLock = new FileStream(Path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (expected is not null)
        {
            byte[] current;
            try
            {
                current = ReadFile();
            }
            catch (FileNotFoundException)
            {
                throw new ProjectConflictException("The project file was removed.");
            }

            if (RevisionOf(current) != expected.Revision)
                throw new ProjectConflictException("The project changed. Reload it before saving.");
        }

        var temporaryPath = System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(Path)!, $".device-control-{Guid.NewGuid():N}.tmp");
        var temporary = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (temporary)
            {
                temporary.Write(bytes);
                temporary.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, Path, overwrite: expected is not null);
        }
        finally
        {
            File.Delete(temporaryPath);
        }

        return new(Path, project, RevisionOf(bytes));
    }

    private byte[] ReadFile()
    {
        using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static string RevisionOf(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void EnsureValid(Project project)
    {
        var issues = ProjectValidation.Validate(project);
        if (!issues.IsEmpty)
            throw new ProjectValidationException(issues);
    }

    private static void CheckPropertyNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new JsonException($"Duplicate property '{property.Name}'.");
                CheckPropertyNames(property.Value);
            }
        }

        if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                CheckPropertyNames(item);
    }
}
