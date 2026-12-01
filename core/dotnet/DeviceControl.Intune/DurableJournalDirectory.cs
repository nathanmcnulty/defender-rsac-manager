using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeviceControl.Intune;

internal sealed class DurableJournalDirectory : IDisposable
{
    // Linux x64 flags, errno values, and statfs(2) filesystem magic.
    private const int WriteOnly = 0x1;
    private const int Create = 0x40;
    private const int Exclusive = 0x80;
    private const int DirectoryOnly = 0x10000;
    private const int NoFollow = 0x20000;
    private const int CloseOnExec = 0x80000;
    private const uint PrivateFile = 0x180; // 0600
    private const uint PrivateDirectory = 0x1C0; // 0700
    private const uint RenameNoReplace = 1;
    private const int NoEntry = 2;
    private const int AlreadyExists = 17;
    private const long ProcFilesystem = 0x9FA0;
    private const long ExtFilesystem = 0xEF53;

    private readonly List<SafeFileHandle> handles = [];

    public DurableJournalDirectory(string directory, string procFdDirectory)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Durable file journal writes require Linux x64.");

        try
        {
            // Keep the existing platform requirement, but never resolve a
            // journal name through procfs.
            using var proc = OpenDirectory(procFdDirectory, "open the procfs descriptor directory");
            if (FilesystemType(proc) != ProcFilesystem)
                throw new IOException("Durable file journal writes require a procfs descriptor directory.");

            AddDirectory(OpenDirectory("/", "open the journal root directory"));
            foreach (var component in directory.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var descriptor = OpenAt(Current, component, DirectoryOnly | NoFollow | CloseOnExec, 0);
                if (descriptor < 0 && Marshal.GetLastPInvokeError() == NoEntry)
                {
                    if (MkdirAt(Current, component, PrivateDirectory) != 0 &&
                        Marshal.GetLastPInvokeError() != AlreadyExists)
                        throw NativeFailure("create a journal directory");

                    descriptor = OpenAt(Current, component, DirectoryOnly | NoFollow | CloseOnExec, 0);
                }

                if (descriptor < 0)
                    throw NativeFailure("open a journal directory");
                AddDirectory(Own(descriptor));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private SafeFileHandle Current => handles[^1];

    public FileStream? TryCreateFile(string name)
    {
        var descriptor = OpenAt(Current, name, WriteOnly | Create | Exclusive | NoFollow | CloseOnExec, PrivateFile);
        if (descriptor < 0)
        {
            if (Marshal.GetLastPInvokeError() == AlreadyExists)
                return null;
            throw NativeFailure("create a journal file");
        }

        var handle = Own(descriptor);
        try
        {
            return new FileStream(handle, FileAccess.Write);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public void Publish(string temporary, string destination)
    {
        if (RenameAt2(Current, temporary, Current, destination, RenameNoReplace) != 0)
            throw NativeFailure("publish a journal snapshot");
    }

    public void DeleteTemporary(string name)
    {
        if (UnlinkAt(Current, name, 0) != 0 && Marshal.GetLastPInvokeError() != NoEntry)
            throw NativeFailure("delete a temporary journal file");
    }

    public void FlushPublication()
    {
        // Persist the claim and snapshot names first, then each ancestor's entry
        // for its child, including directories created by a concurrent caller.
        for (var index = handles.Count - 1; index >= 0; index--)
        {
            if (Fsync(handles[index]) != 0)
                throw NativeFailure("flush a journal directory");
        }
    }

    public void Dispose()
    {
        foreach (var handle in handles)
            handle.Dispose();
    }

    private static SafeFileHandle OpenDirectory(string path, string action)
    {
        var descriptor = Open(path, DirectoryOnly | NoFollow | CloseOnExec);
        if (descriptor < 0)
            throw NativeFailure(action);
        return Own(descriptor);
    }

    private void AddDirectory(SafeFileHandle handle)
    {
        handles.Add(handle);
        if (FilesystemType(handle) != ExtFilesystem)
            throw new IOException("Durable file journal writes require ext-family filesystems along the journal path.");
    }

    private static SafeFileHandle Own(int descriptor) => new((IntPtr)descriptor, ownsHandle: true);

    private static long FilesystemType(SafeFileHandle handle)
    {
        // Linux x64 struct statfs begins with the native long f_type. Reserve
        // space for the entire struct even though only the first field is read.
        var stat = new byte[256];
        if (Fstatfs(handle, stat) != 0)
            throw NativeFailure("identify a journal filesystem");
        return BitConverter.ToInt64(stat);
    }

    private static IOException NativeFailure(string action) =>
        new($"Could not {action}.", new Win32Exception(Marshal.GetLastPInvokeError()));

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(SafeFileHandle directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int flags, uint mode);

    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MkdirAt(SafeFileHandle directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        uint mode);

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(SafeFileHandle source, [MarshalAs(UnmanagedType.LPUTF8Str)] string oldName,
        SafeFileHandle destination, [MarshalAs(UnmanagedType.LPUTF8Str)] string newName, uint flags);

    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(SafeFileHandle directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int flags);

    [DllImport("libc", EntryPoint = "fstatfs", SetLastError = true)]
    private static extern int Fstatfs(SafeFileHandle handle, [Out] byte[] stat);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(SafeFileHandle handle);
}
