using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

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
        if (OperatingSystem.IsWindows())
        {
            PublishWindows(temporaryPath, bytes, replacing);
        }
        else
        {
            var temporary = OperatingSystem.IsMacOS()
                ? CreateMacOSTemporaryFile(temporaryPath, unixMode)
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
                    // Restore owner bits masked by umask before writing project bytes.
                    if (replacing)
                        File.SetUnixFileMode(temporary.SafeFileHandle, unixMode);
                    temporary.Write(bytes);
                    temporary.Flush(flushToDisk: true);
                    if (OperatingSystem.IsMacOS() && replacing)
                        RestoreMacOSAcl(temporary.SafeFileHandle);
                }

                File.Move(temporaryPath, Path, overwrite: replacing);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        return new(Path, project, RevisionOf(bytes));
    }

    private const string Darwin = "libSystem.B.dylib";
    private const int AclTypeExtended = 0x100;
    private const int NoEntry = 2;

    [SupportedOSPlatform("macos")]
    internal static FileStream CreateMacOSTemporaryFile(string path, UnixFileMode mode)
    {
        const int aclNoInherit = 1 << 17;
        const int filesecMode = 4;
        const int filesecAcl = 5;
        const int openWriteExclusive = 0x1 | 0x200 | 0x800 | 0x1000000; // WRONLY | CREAT | EXCL | CLOEXEC

        var acl = acl_init(0);
        if (acl == IntPtr.Zero)
            throw NativeError("Could not allocate a private project ACL.");
        try
        {
            var security = filesec_init();
            if (security == IntPtr.Zero)
                throw NativeError("Could not allocate project file security.");
            try
            {
                // Darwin's creation path consumes NO_INHERIT before composing the new ACL.
                var permissions = (ushort)mode;
                if (acl_get_flagset_np(acl, out var flags) != 0 ||
                    acl_add_flag_np(flags, aclNoInherit) != 0 ||
                    filesec_set_mode(security, filesecMode, ref permissions) != 0 ||
                    filesec_set_acl(security, filesecAcl, ref acl) != 0)
                    throw NativeError("Could not prepare private project file security.");

                var fd = openx_np(path, openWriteExclusive, security);
                if (fd < 0)
                    throw NativeError("Could not create a private temporary project file.");

                var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
                try
                {
                    var actual = acl_get_fd(handle);
                    if (actual == IntPtr.Zero)
                        throw NativeError("Could not verify the temporary project ACL.");
                    try
                    {
                        var emptySize = acl_size(acl);
                        if (emptySize < 0 || acl_size(actual) != emptySize ||
                            (File.GetUnixFileMode(handle) & ~mode) != 0)
                            throw new IOException("The filesystem did not honor private project file creation.");
                    }
                    finally
                    {
                        acl_free(actual);
                    }

                    return new FileStream(handle, FileAccess.Write);
                }
                catch
                {
                    handle.Dispose();
                    File.Delete(path);
                    throw;
                }
            }
            finally
            {
                filesec_free(security);
            }
        }
        finally
        {
            acl_free(acl);
        }
    }

    private void RestoreMacOSAcl(SafeFileHandle temporary)
    {
        var acl = acl_get_file(Path, AclTypeExtended);
        if (acl == IntPtr.Zero)
        {
            if (Marshal.GetLastPInvokeError() == NoEntry)
                return;
            throw NativeError("Could not read the project ACL.");
        }

        try
        {
            if (acl_set_fd(temporary, acl) != 0)
                throw NativeError("Could not restore the project ACL.");
        }
        finally
        {
            acl_free(acl);
        }
    }

    [DllImport(Darwin, SetLastError = true)]
    private static extern IntPtr acl_get_file([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int type);

    [DllImport(Darwin, SetLastError = true)]
    private static extern IntPtr acl_init(int count);

    [DllImport(Darwin, SetLastError = true)]
    private static extern IntPtr acl_get_fd(SafeFileHandle file);

    [DllImport(Darwin, SetLastError = true)]
    private static extern nint acl_size(IntPtr acl);

    [DllImport(Darwin, SetLastError = true)]
    private static extern int acl_get_flagset_np(IntPtr acl, out IntPtr flags);

    [DllImport(Darwin, SetLastError = true)]
    private static extern int acl_add_flag_np(IntPtr flags, int flag);

    [DllImport(Darwin, SetLastError = true)]
    private static extern int acl_set_fd(SafeFileHandle file, IntPtr acl);

    [DllImport(Darwin)]
    private static extern int acl_free(IntPtr acl);

    [DllImport(Darwin, SetLastError = true)]
    private static extern IntPtr filesec_init();

    [DllImport(Darwin)]
    private static extern void filesec_free(IntPtr security);

    [DllImport(Darwin, EntryPoint = "filesec_set_property", SetLastError = true)]
    private static extern int filesec_set_mode(IntPtr security, int property, ref ushort value);

    [DllImport(Darwin, EntryPoint = "filesec_set_property", SetLastError = true)]
    private static extern int filesec_set_acl(IntPtr security, int property, ref IntPtr value);

    [DllImport(Darwin, SetLastError = true)]
    private static extern int openx_np([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, IntPtr security);

    [SupportedOSPlatform("windows")]
    private void PublishWindows(string temporaryPath, byte[] bytes, bool replacing)
    {
        const AccessControlSections sections = AccessControlSections.Access |
            AccessControlSections.Owner | AccessControlSections.Group;

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException("Cannot determine the current Windows user.");
        var privateSecurity = new FileSecurity();
        privateSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        privateSecurity.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        const FileSystemRights rights = FileSystemRights.Write | FileSystemRights.Synchronize |
            FileSystemRights.Delete | FileSystemRights.ReadPermissions | FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership;
        var temporary = new FileInfo(temporaryPath).Create(
            FileMode.CreateNew, rights, FileShare.None, 4096, FileOptions.None, privateSecurity);

        var published = false;
        try
        {
            using (temporary)
            {
                var stagingSecurity = temporary.GetAccessControl();
                if (stagingSecurity.GetSecurityDescriptorSddlForm(AccessControlSections.Access) !=
                    privateSecurity.GetSecurityDescriptorSddlForm(AccessControlSections.Access))
                    throw new IOException("The filesystem did not honor private project file creation.");

                temporary.Write(bytes);
                temporary.Flush(flushToDisk: true);

                if (replacing)
                {
                    var original = new FileInfo(Path).GetAccessControl(sections);
                    var restoreSections = AccessControlSections.Access;
                    if (!Equals(original.GetOwner(typeof(SecurityIdentifier)), stagingSecurity.GetOwner(typeof(SecurityIdentifier))))
                        restoreSections |= AccessControlSections.Owner;
                    if (!Equals(original.GetGroup(typeof(SecurityIdentifier)), stagingSecurity.GetGroup(typeof(SecurityIdentifier))))
                        restoreSections |= AccessControlSections.Group;
                    var descriptor = new RawSecurityDescriptor(original.GetSecurityDescriptorBinaryForm(), 0);
                    var dacl = descriptor.DiscretionaryAcl ??
                        throw new IOException("The project has no DACL to preserve.");
                    if (!original.AreAccessRulesProtected)
                    {
                        // Let Windows inherit from the actual parent. Passing inherited
                        // entries as input risks treating them as explicit grants.
                        for (var index = dacl.Count - 1; index >= 0; index--)
                            if ((dacl[index].AceFlags & AceFlags.Inherited) != 0)
                                dacl.RemoveAce(index);
                    }
                    var descriptorBytes = new byte[descriptor.BinaryLength];
                    descriptor.GetBinaryForm(descriptorBytes, 0);
                    var restore = new FileSecurity();
                    restore.SetSecurityDescriptorBinaryForm(descriptorBytes, restoreSections);
                    try
                    {
                        // The exclusive handle blocks data opens during the DACL transition.
                        temporary.SetAccessControl(restore);
                        if (temporary.GetAccessControl().GetSecurityDescriptorSddlForm(sections) !=
                            original.GetSecurityDescriptorSddlForm(sections))
                            throw new IOException("The filesystem could not preserve the project security descriptor.");
                        RenameWindowsFile(temporary.SafeFileHandle, Path, replacing);
                        published = true;
                    }
                    finally
                    {
                        // A failed rename can leave a staging name with the restored DACL.
                        // Remove its contents before releasing the exclusive handle.
                        if (!published)
                        {
                            temporary.SetLength(0);
                            temporary.Flush(flushToDisk: true);
                        }
                    }
                }
                else
                {
                    RenameWindowsFile(temporary.SafeFileHandle, Path, replacing);
                    published = true;
                }
            }
        }
        finally
        {
            if (!published)
                File.Delete(temporaryPath);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RenameWindowsFile(SafeFileHandle file, string path, bool replace)
    {
        const int fileRenameInfo = 3;
        // FILE_RENAME_INFO has a DWORD flags union, an aligned HANDLE, and a
        // DWORD byte count followed immediately by the UTF-16 destination name.
        var name = Encoding.Unicode.GetBytes(path + '\0');
        var lengthOffset = 2 * IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(int);
        var buffer = new byte[nameOffset + name.Length];
        buffer[0] = replace ? (byte)1 : (byte)0;
        BitConverter.TryWriteBytes(buffer.AsSpan(lengthOffset), name.Length - sizeof(char));
        name.CopyTo(buffer, nameOffset);
        if (!SetFileInformationByHandle(file, fileRenameInfo, buffer, buffer.Length))
            throw NativeError("Could not publish the project file.");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass,
        byte[] information, int size);

    private static IOException NativeError(string message) =>
        new(message, new Win32Exception(Marshal.GetLastPInvokeError()));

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
