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

    private static ExportFileIdentity? ReadWindows(string path, bool directory)
    {
        const uint readAttributes = 0x80, shareAll = 7, openExisting = 3;
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        using var handle = CreateFile(path, readAttributes, shareAll, IntPtr.Zero, openExisting,
            backupSemantics | openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
            return MissingOrThrow(path, directory, Marshal.GetLastPInvokeError());

        if (!GetAttributes(handle, 9, out var attributes, 8))
            throw NativeError(path, Marshal.GetLastPInvokeError());
        if ((attributes.Flags & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            attributes.Flags.HasFlag(FileAttributes.Directory) != directory)
            throw WrongType(path, directory);
        if (!GetId(handle, 18, out var identity, 24))
            throw NativeError(path, Marshal.GetLastPInvokeError());
        return Verified(path, identity.Volume, identity.FileLow, identity.FileHigh);
    }

    private static ExportFileIdentity? ReadLinux(string path, bool directory)
    {
        const int currentDirectory = -100, noFollow = 0x100;
        const uint typeAndInode = 0x101;
        if (Statx(currentDirectory, path, noFollow, typeAndInode, out var info) != 0)
            return MissingOrThrow(path, directory, Marshal.GetLastPInvokeError());
        if ((info.Mask & typeAndInode) != typeAndInode)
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

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out LinuxStat info);

    [DllImport("libSystem.B.dylib", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat info);

    [DllImport("libSystem.B.dylib", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int LStatInode64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat info);
}
