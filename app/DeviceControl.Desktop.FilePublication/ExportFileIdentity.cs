using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeviceControl.Desktop;

internal readonly record struct ExportFileIdentity(ulong Volume, ulong FileLow, ulong FileHigh = 0)
{
    internal static ExportFileIdentity? Read(string path, bool directory = false)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return ReadWindows(path, directory);
            if (OperatingSystem.IsLinux())
                return ReadLinux(path, directory);
            if (OperatingSystem.IsMacOS())
                return ReadMacOS(path, directory);
        }
        catch (EntryPointNotFoundException error)
        {
            throw new IOException($"Cannot verify filesystem identity for '{path}'.", error);
        }
        throw new IOException($"Filesystem identity is unsupported for '{path}'.");
    }

    private static SafeFileHandle OpenWindows(string path, bool readContents = false)
    {
        const uint readAttributes = 0x80, genericRead = 0x80000000, shareReadWriteDelete = 7, openExisting = 3;
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        return CreateFile(path, readContents ? genericRead : readAttributes, shareReadWriteDelete, IntPtr.Zero, openExisting,
            backupSemantics | openReparsePoint, IntPtr.Zero);
    }

    internal static ExportFilePin? Pin(string path, bool readContents = false)
    {
        SafeFileHandle? handle = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                handle = OpenWindows(path, readContents);
                if (handle.IsInvalid)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == 2)
                        return null;
                    throw NativeError(path, error);
                }
            }
            else
            {
                // Readable handles use O_NONBLOCK so a competing FIFO cannot block verification.
                // Identity-only handles use Linux O_PATH or Darwin O_EVTONLY.
                const int linuxNoFollow = 0x20000, linuxCloseOnExec = 0x80000, linuxNonblock = 0x800, linuxPath = 0x200000;
                const int macNoFollow = 0x100, macCloseOnExec = 0x1000000, macNonblock = 0x4, macEventOnly = 0x8000;
                var descriptor = OperatingSystem.IsLinux()
                    ? OpenLinux(path, linuxNoFollow | linuxCloseOnExec | (readContents ? linuxNonblock : linuxPath))
                    : OperatingSystem.IsMacOS()
                        ? OpenMacOS(path, macNoFollow | macCloseOnExec | (readContents ? macNonblock : macEventOnly))
                        : throw new IOException($"Filesystem identity is unsupported for '{path}'.");
                if (descriptor < 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == 2)
                        return null;
                    // Darwin reports ELOOP for a leaf symlink opened with O_NOFOLLOW.
                    if (OperatingSystem.IsMacOS() && error == 62)
                        throw WrongType(path, directory: false);
                    throw NativeError(path, error);
                }
                handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
            }

            var pin = new ExportFilePin(handle, Read(handle, path));
            handle = null; // Transfer ownership of the validated handle.
            return pin;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private static ExportFileIdentity? ReadWindows(string path, bool directory)
    {
        using var handle = OpenWindows(path);
        if (handle.IsInvalid)
            return MissingOrThrow(path, directory, Marshal.GetLastPInvokeError());

        return ReadWindows(handle, path, directory);
    }

    private static ExportFileIdentity ReadWindows(SafeFileHandle handle, string path, bool directory)
    {
        if (!GetAttributes(handle, 9, out var attributes, 8))
            throw NativeError(path, Marshal.GetLastPInvokeError());
        if ((attributes.Flags & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            attributes.Flags.HasFlag(FileAttributes.Directory) != directory)
            throw WrongType(path, directory);
        if (!GetId(handle, 18, out var identity, 24))
            throw NativeError(path, Marshal.GetLastPInvokeError());
        return Verified(path, identity.Volume, identity.FileLow, identity.FileHigh);
    }

    internal static ExportFileIdentity Read(SafeFileHandle handle, string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return ReadWindows(handle, path, directory: false);
            if (OperatingSystem.IsLinux())
            {
                const int atEmptyPath = 0x1000;
                if (StatxHandle(handle, "", atEmptyPath, TypeAndInode, out var info) != 0)
                    throw NativeError(path, Marshal.GetLastPInvokeError());
                return FromLinux(info, path, directory: false);
            }
            if (OperatingSystem.IsMacOS())
            {
                var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                    ? FStatInode64(handle, out var info)
                    : FStat(handle, out info);
                if (result != 0)
                    throw NativeError(path, Marshal.GetLastPInvokeError());
                return FromMacOS(info, path, directory: false);
            }
        }
        catch (EntryPointNotFoundException error)
        {
            throw new IOException($"Cannot verify filesystem identity for '{path}'.", error);
        }
        throw new IOException($"Filesystem identity is unsupported for '{path}'.");
    }

    private const uint TypeAndInode = 0x101;

    private static ExportFileIdentity? ReadLinux(string path, bool directory)
    {
        const int currentDirectory = -100, noFollow = 0x100;
        if (Statx(currentDirectory, path, noFollow, TypeAndInode, out var info) != 0)
            return MissingOrThrow(path, directory, Marshal.GetLastPInvokeError());
        return FromLinux(info, path, directory);
    }

    private static ExportFileIdentity FromLinux(LinuxStat info, string path, bool directory)
    {
        if ((info.Mask & TypeAndInode) != TypeAndInode)
            throw new IOException($"The filesystem did not report an identity for '{path}'.");
        CheckUnixType(path, directory, info.Mode);
        return Verified(path, ((ulong)info.DeviceMajor << 32) | info.DeviceMinor, info.Inode);
    }

    private static ExportFileIdentity? ReadMacOS(string path, bool directory)
    {
        var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? LStatInode64(path, out var info)
            : LStat(path, out info);
        if (result != 0)
            return MissingOrThrow(path, directory, Marshal.GetLastPInvokeError());
        return FromMacOS(info, path, directory);
    }

    private static ExportFileIdentity FromMacOS(DarwinStat info, string path, bool directory)
    {
        CheckUnixType(path, directory, info.Mode);
        return Verified(path, info.Device, info.Inode);
    }

    private static void CheckUnixType(string path, bool directory, ushort mode)
    {
        if ((mode & 0xF000) != (directory ? 0x4000 : 0x8000))
            throw WrongType(path, directory);
    }

    private static ExportFileIdentity Verified(string path, ulong volume, ulong fileLow, ulong fileHigh = 0)
    {
        if ((fileLow | fileHigh) == 0)
            throw new IOException($"The filesystem did not report an identity for '{path}'.");
        return new(volume, fileLow, fileHigh);
    }

    private static ExportFileIdentity? MissingOrThrow(string path, bool directory, int error)
    {
        if (error == 2 && !directory) // ENOENT / ERROR_FILE_NOT_FOUND
            return null;
        throw NativeError(path, error);
    }

    private static IOException WrongType(string path, bool directory) =>
        new($"Choose a regular {(directory ? "directory" : "file")} destination for '{path}'.");

    private static IOException NativeError(string path, int code) =>
        new($"Cannot verify filesystem identity for '{path}'. {new Win32Exception(code).Message}");

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsAttributes
    {
        internal FileAttributes Flags;
        private uint reparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsId
    {
        internal ulong Volume;
        internal ulong FileLow;
        internal ulong FileHigh;
    }

    // Linux statx has a fixed 256-byte UAPI layout on all supported architectures.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(136)] internal uint DeviceMajor;
        [FieldOffset(140)] internal uint DeviceMinor;
    }

    // Darwin's 64-bit inode stat layout is shared by x64 and arm64.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat
    {
        [FieldOffset(0)] internal uint Device;
        [FieldOffset(4)] internal ushort Mode;
        [FieldOffset(8)] internal ulong Inode;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAttributes(SafeFileHandle handle, int informationClass, out WindowsAttributes info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetId(SafeFileHandle handle, int informationClass, out WindowsId info, uint size);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenLinux([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libSystem.B.dylib", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenMacOS([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out LinuxStat info);

    [DllImport("libSystem.B.dylib", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat info);

    [DllImport("libSystem.B.dylib", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int LStatInode64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat info);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatxHandle(SafeFileHandle descriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out LinuxStat info);

    [DllImport("libSystem.B.dylib", EntryPoint = "fstat", SetLastError = true)]
    private static extern int FStat(SafeFileHandle descriptor, out DarwinStat info);

    [DllImport("libSystem.B.dylib", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int FStatInode64(SafeFileHandle descriptor, out DarwinStat info);
}


internal sealed class ExportFilePin(SafeFileHandle handle, ExportFileIdentity identity) : IDisposable
{
    internal ExportFileIdentity Identity { get; } = identity;

    internal FileStream OpenRead() => new(handle, FileAccess.Read);

    public void Dispose() => handle.Dispose();
}
