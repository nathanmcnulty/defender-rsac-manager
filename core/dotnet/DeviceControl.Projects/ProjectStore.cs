using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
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
        Converters = { new PlatformJsonConverter() }
    };

    private sealed class PlatformJsonConverter : JsonConverter<Platform>
    {
        public override Platform Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                var name = reader.GetString();
                if (string.Equals(name, "windows", StringComparison.OrdinalIgnoreCase))
                    return Platform.Windows;
                if (string.Equals(name, "macOS", StringComparison.OrdinalIgnoreCase))
                    return Platform.MacOS;
            }

            throw new JsonException("A single supported platform name is required.");
        }

        public override void Write(Utf8JsonWriter writer, Platform value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value switch
            {
                Platform.Windows => "windows",
                Platform.MacOS => "macOS",
                _ => throw new JsonException("Unsupported platform.")
            });
    }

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
        var replacing = expected is not null;
        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        // A replacement inode can inherit different group or ACL entries from the directory.
        var unixMode = OperatingSystem.IsWindows() || !replacing
            ? privateMode
            : File.GetUnixFileMode(Path) & privateMode;
        var temporary = OperatingSystem.IsWindows()
            ? CreateWindowsTemporaryFile(temporaryPath, replacing)
            : new FileStream(temporaryPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = unixMode
            });
        try
        {
            using (temporary)
            {
                // Restore owner bits masked by umask before any project bytes are written.
                if (!OperatingSystem.IsWindows() && replacing)
                    File.SetUnixFileMode(temporary.SafeFileHandle, unixMode);
                if (OperatingSystem.IsMacOS())
                    SetMacOSTemporaryAcl(temporary, replacing);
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

    private void SetMacOSTemporaryAcl(FileStream temporary, bool replacing)
    {
        // macOS extended ACL grants are independent of the Unix mode bits.
        const int aclTypeExtended = 0x100;
        const int noEntry = 2;
        var acl = replacing ? acl_get_file(Path, aclTypeExtended) : IntPtr.Zero;
        if (replacing && acl == IntPtr.Zero && Marshal.GetLastPInvokeError() != noEntry)
            throw new IOException("Could not read the project ACL.", Marshal.GetLastPInvokeError());
        if (acl == IntPtr.Zero)
            acl = acl_init(0);
        if (acl == IntPtr.Zero)
            throw new IOException("Could not create an empty project ACL.", Marshal.GetLastPInvokeError());

        try
        {
            if (acl_set_fd(temporary.SafeFileHandle, acl) != 0)
                throw new IOException("Could not set the temporary project ACL.", Marshal.GetLastPInvokeError());
        }
        finally
        {
            acl_free(acl);
        }
    }

    [DllImport("libSystem.B.dylib", SetLastError = true)]
    private static extern IntPtr acl_get_file([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int type);

    [DllImport("libSystem.B.dylib", SetLastError = true)]
    private static extern IntPtr acl_init(int count);

    [DllImport("libSystem.B.dylib", SetLastError = true)]
    private static extern int acl_set_fd(Microsoft.Win32.SafeHandles.SafeFileHandle file, IntPtr acl);

    [DllImport("libSystem.B.dylib")]
    private static extern int acl_free(IntPtr acl);

    [SupportedOSPlatform("windows")]
    private FileStream CreateWindowsTemporaryFile(string temporaryPath, bool replacing)
    {
        FileSecurity security;
        if (replacing)
        {
            security = new FileInfo(Path).GetAccessControl(
                AccessControlSections.Access | AccessControlSections.Owner | AccessControlSections.Group);
            // Keep the destination's effective rules and prevent the directory from adding grants.
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
        }
        else
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new IOException("Cannot determine the current Windows user.");
            security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        return new FileInfo(temporaryPath).Create(
            FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.Synchronize,
            FileShare.None, 4096, FileOptions.None, security);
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
