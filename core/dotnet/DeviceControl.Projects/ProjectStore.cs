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
    internal ProjectSnapshot(string path, Project project, string revision, int formatVersion,
        UnixProjectFile.Identity? identity)
    {
        Path = path;
        Project = project;
        Revision = revision;
        FormatVersion = formatVersion;
        Identity = identity;
    }

    internal string Path { get; }
    internal UnixProjectFile.Identity? Identity { get; }
    public Project Project { get; }
    public string Revision { get; }
    public int FormatVersion { get; }
}

public sealed class ProjectStore
{
    public const int CurrentVersion = 3;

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

    internal Action? BeforeSavePublication { get; init; }

    public ProjectSnapshot Load()
    {
        using var stream = OpenProject();
        var identity = OperatingSystem.IsWindows() ? null : (UnixProjectFile.Identity?)UnixProjectFile.Stat(stream.SafeFileHandle).FileIdentity;
        var bytes = ReadFile(stream);
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        CheckPropertyNames(root);
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number))
            throw new JsonException("A numeric project version is required.");
        if (number is not (1 or 2 or CurrentVersion))
            throw new NotSupportedException($"Project version {number} is unsupported.");
        if (number == 1 && root.TryGetProperty("project", out var legacyProject) &&
            legacyProject.ValueKind == JsonValueKind.Object &&
            (legacyProject.TryGetProperty("policies", out _) || legacyProject.TryGetProperty("denyDrafts", out _)))
            throw new JsonException("Version 1 projects cannot contain policies or deny drafts.");

        if (number == 2 && root.TryGetProperty("project", out var versionTwo) &&
            versionTwo.ValueKind == JsonValueKind.Object &&
            versionTwo.TryGetProperty("denyDrafts", out var drafts) && drafts.ValueKind == JsonValueKind.Array &&
            drafts.EnumerateArray().Any(draft => draft.ValueKind == JsonValueKind.Object &&
                draft.TryGetProperty("provenance", out _)))
            throw new JsonException("Draft provenance requires project version 3.");

        var file = root.Deserialize<ProjectFile>(JsonOptions);
        var project = file?.Project ?? throw new JsonException("The project data is missing.");
        EnsureValid(project);
        return new(Path, project, RevisionOf(bytes), number, identity);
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
        var version = expected?.FormatVersion == CurrentVersion || project.DenyDrafts.Any(d => d.Provenance != null)
            ? CurrentVersion : 2;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ProjectFile(version, project), JsonOptions);
        using var writeLock = new FileStream(Path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var replacing = expected is not null;
        using var original = replacing ? OpenForSave() : null;
        UnixProjectFile.Status? originalStatus = null;
        if (!OperatingSystem.IsWindows() && original is not null)
            originalStatus = UnixProjectFile.Stat(original.SafeFileHandle);
        if (expected is not null && (expected.Identity != originalStatus?.FileIdentity ||
            RevisionOf(ReadFile(original!)) != expected.Revision))
            throw new ProjectConflictException("The project changed. Reload it before saving.");

        var temporaryPath = System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(Path)!, $".device-control-{Guid.NewGuid():N}.tmp");
        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        // A replacement inode can inherit different group or ACL entries from the directory.
        var unixMode = originalStatus is { } status ? status.Mode & privateMode : privateMode;
        UnixProjectFile.Identity? identity = null;
        if (OperatingSystem.IsWindows())
        {
            original?.Dispose();
            PublishWindows(temporaryPath, bytes, expected?.Revision);
        }
        else
        {
            var temporary = OperatingSystem.IsMacOS()
                ? CreateMacOSTemporaryFile(temporaryPath, unixMode, restoreMode: replacing)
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
                    if (originalStatus is { } destination)
                        UnixProjectFile.PreserveOwnership(temporary.SafeFileHandle, destination.Owner);
                    // Restore owner bits masked by umask before writing project bytes.
                    if (replacing && !OperatingSystem.IsMacOS())
                        File.SetUnixFileMode(temporary.SafeFileHandle, unixMode);
                    if (OperatingSystem.IsMacOS() && original is not null)
                        ReplaceMacOSProject(original.SafeFileHandle, temporary, bytes);
                    else
                    {
                        temporary.Write(bytes);
                        temporary.Flush(flushToDisk: true);
                    }

                    identity = UnixProjectFile.Stat(temporary.SafeFileHandle).FileIdentity;
                }

                if (expected is not null)
                {
                    BeforeSavePublication?.Invoke();
                    // Keep the lock and original handle through publication. Read through a
                    // fresh no-follow handle and verify it still identifies the original file.
                    using (var current = OpenForSave())
                    {
                        if (UnixProjectFile.Stat(current.SafeFileHandle) != originalStatus)
                            throw new ProjectConflictException("The project path changed. Reload it before saving.");
                        CheckStagedSaveRevision(current, expected.Revision);
                    }
                    if (UnixProjectFile.StatLeaf(Path) != originalStatus)
                        throw new ProjectConflictException("The project path changed. Reload it before saving.");
                    File.Move(temporaryPath, Path, overwrite: true);
                }
                else
                    UnixProjectFile.PublishNew(temporaryPath, Path);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        return new(Path, project, RevisionOf(bytes), version, identity);
    }

    private const string Darwin = "libSystem.B.dylib";
    private const int FileSecMode = 4;
    private const int FileSecAcl = 5;
    private const int NoEntry = 2;

    [SupportedOSPlatform("macos")]
    internal static FileStream CreateMacOSTemporaryFile(string path, UnixFileMode mode, bool restoreMode = false)
    {
        const int aclNoInherit = 1 << 17;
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
                    filesec_set_mode(security, FileSecMode, ref permissions) != 0 ||
                    filesec_set_acl(security, FileSecAcl, ref acl) != 0)
                    throw NativeError("Could not prepare private project file security.");

                var fd = openx_np(path, openWriteExclusive, security);
                if (fd < 0)
                    throw NativeError("Could not create a private temporary project file.");

                var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
                try
                {
                    if (restoreMode)
                        File.SetUnixFileMode(handle, mode);
                    var actual = ReadMacOSAcl(handle, out var actualMode);
                    try
                    {
                        var emptySize = acl_size(acl);
                        var modeMatches = restoreMode ? actualMode == mode : (actualMode & ~mode) == 0;
                        if (!modeMatches || emptySize < 0 ||
                            (actual != IntPtr.Zero && acl_size(actual) != emptySize))
                            throw new IOException("The filesystem did not honor private project file creation.");
                    }
                    finally
                    {
                        if (actual != IntPtr.Zero)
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

    private static void ReplaceMacOSProject(SafeFileHandle original, FileStream temporary, byte[] bytes)
    {
        var acl = ReadMacOSAcl(original, out _);
        try
        {
            temporary.Write(bytes);
            temporary.Flush(flushToDisk: true);
            if (acl != IntPtr.Zero && acl_set_fd(temporary.SafeFileHandle, acl) != 0)
                throw NativeError("Could not restore the project ACL.");
        }
        finally
        {
            if (acl != IntPtr.Zero)
                acl_free(acl);
        }
    }

    private static IntPtr ReadMacOSAcl(SafeFileHandle handle, out UnixFileMode mode)
    {
        var security = filesec_init();
        if (security == IntPtr.Zero)
            throw NativeError("Could not allocate project file security.");
        try
        {
            // Only FILESEC_ACL lookup after a successful stat can report an absent ACL.
            var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? fstatx_np_inode64(handle, out _, security)
                : fstatx_np(handle, out _, security);
            if (result != 0)
                throw NativeError("Could not read project file security.");
            // A successful extended stat populates MODE even when there is no ACL.
            // Require it so an unpopulated filesec is never mistaken for an absent ACL.
            if (filesec_get_mode(security, FileSecMode, out var nativeMode) != 0)
                throw NativeError("Could not read project file mode.");
            mode = (UnixFileMode)(nativeMode & 0xFFF); // Darwin ALLPERMS
            if (filesec_get_acl(security, FileSecAcl, out var acl) == 0)
                return acl;
            if (Marshal.GetLastPInvokeError() == NoEntry)
                return IntPtr.Zero;
            throw NativeError("Could not read the project ACL.");
        }
        finally
        {
            filesec_free(security);
        }
    }

    // The 64-bit-inode Darwin stat layout is 144 bytes on arm64 and x64.
    // fstatx populates the filesec object separately, so we need no stat fields here.
    [StructLayout(LayoutKind.Sequential, Size = 144)]
    private struct DarwinStat;

    [DllImport(Darwin, SetLastError = true)]
    private static extern int fstatx_np(SafeFileHandle file, out DarwinStat stat, IntPtr security);

    [DllImport(Darwin, EntryPoint = "fstatx_np$INODE64", SetLastError = true)]
    private static extern int fstatx_np_inode64(SafeFileHandle file, out DarwinStat stat, IntPtr security);

    [DllImport(Darwin, EntryPoint = "filesec_get_property", SetLastError = true)]
    private static extern int filesec_get_mode(IntPtr security, int property, out ushort mode);

    [DllImport(Darwin, EntryPoint = "filesec_get_property", SetLastError = true)]
    private static extern int filesec_get_acl(IntPtr security, int property, out IntPtr acl);

    [DllImport(Darwin, SetLastError = true)]
    private static extern IntPtr acl_init(int count);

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
    private void PublishWindows(string temporaryPath, byte[] bytes, string? expectedRevision)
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

                if (expectedRevision is not null)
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
                        VerifyWindowsDescriptor(original, temporary.GetAccessControl());
                        BeforeSavePublication?.Invoke();
                        using (var current = OpenForSave())
                            CheckStagedSaveRevision(current, expectedRevision);
                        RenameWindowsFile(temporary.SafeFileHandle, Path, replace: true);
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
                    RenameWindowsFile(temporary.SafeFileHandle, Path, replace: false);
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
    private static void VerifyWindowsDescriptor(FileSecurity original, FileSecurity observed)
    {
        var expected = new RawSecurityDescriptor(original.GetSecurityDescriptorBinaryForm(), 0);
        var actual = new RawSecurityDescriptor(observed.GetSecurityDescriptorBinaryForm(), 0);
        var expectedAcl = expected.DiscretionaryAcl;
        var actualAcl = actual.DiscretionaryAcl;
        var expectedFlags = expected.ControlFlags;
        var actualFlags = actual.ControlFlags;

        // SetSecurityInfo can set the auto-inheritance marker when it restores a DACL.
        // In particular, File.Copy can leave an unprotected DACL with inherited ACEs
        // and no marker. Accept its addition while still comparing protection, every
        // ordered ACE (including its inheritance flags), and all other control bits.
        expectedFlags |= actualFlags & ControlFlags.DiscretionaryAclAutoInherited;

        var differences = new List<string>();
        if (expectedFlags != actualFlags)
            differences.Add($"control flags ({expectedFlags ^ actualFlags})");
        if (!Equals(expected.Owner, actual.Owner))
            differences.Add("owner");
        if (!Equals(expected.Group, actual.Group))
            differences.Add("group");
        if (original.AreAccessRulesCanonical != observed.AreAccessRulesCanonical)
            differences.Add("DACL canonicality");
        if (expectedAcl is null || actualAcl is null)
            differences.Add("DACL presence");
        else
        {
            if (expectedAcl.Revision != actualAcl.Revision)
                differences.Add("DACL revision");
            if (!expectedAcl.Cast<GenericAce>().SequenceEqual(actualAcl.Cast<GenericAce>()))
                differences.Add("ordered DACL entries");
        }

        if (differences.Count != 0)
            throw new IOException($"The filesystem could not preserve the project security descriptor ({string.Join(", ", differences)}).");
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

    private FileStream OpenProject() => OperatingSystem.IsWindows()
        ? new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
        : UnixProjectFile.Open(Path);

    private FileStream OpenForSave()
    {
        try
        {
            return OpenProject();
        }
        catch (FileNotFoundException)
        {
            throw new ProjectConflictException("The project file was removed.");
        }
    }

    private static void CheckStagedSaveRevision(FileStream current, string expectedRevision)
    {
        if (Convert.ToHexString(SHA256.HashData(current)) != expectedRevision)
            throw new ProjectConflictException("The project changed. Reload it before saving.");
    }

    private static byte[] ReadFile(FileStream stream)
    {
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
