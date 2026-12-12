using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeviceControl.Projects;

internal static class UnixProjectFile
{
    private const string Darwin = "libSystem.B.dylib";
    private const string Linux = "libc";
    private const int AtCurrentDirectory = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxFields = 0x11B; // TYPE, MODE, UID, GID, INO

    internal readonly record struct Identity(ulong Device, ulong Inode);
    internal readonly record struct Ownership(uint User, uint Group);
    internal readonly record struct Status(Identity FileIdentity, Ownership Owner, UnixFileMode Mode);

    internal static FileStream Open(string path)
    {
        // O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC.
        // Nonblocking open also lets us reject a FIFO without waiting for a writer.
        int fd;
        if (OperatingSystem.IsMacOS())
            fd = OpenDarwin(path, 0x100 | 0x4 | 0x1000000);
        else if (OperatingSystem.IsLinux())
        {
            var noFollow = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64
                ? 0x8000 : 0x20000;
            fd = OpenLinux(path, noFollow | 0x800 | 0x80000);
        }
        else
            throw new PlatformNotSupportedException("Unix project persistence requires Linux or macOS.");
        if (fd < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2) // ENOENT
                throw new FileNotFoundException("The project file was not found.", path);
            throw NativeError("Could not open the project as a regular file.", error);
        }

        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try
        {
            Stat(handle);
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static void PublishNew(string source, string destination)
    {
        const uint linuxNoReplace = 1; // RENAME_NOREPLACE
        const uint darwinExclusive = 4; // RENAME_EXCL
        int result;
        try
        {
            // A separate vacancy check cannot protect against other writers.
            if (OperatingSystem.IsLinux())
                result = RenameLinux(AtCurrentDirectory, source, AtCurrentDirectory, destination, linuxNoReplace);
            else if (OperatingSystem.IsMacOS())
                result = RenameDarwin(source, destination, darwinExclusive);
            else
                throw new PlatformNotSupportedException("Unix project persistence requires Linux or macOS.");
        }
        catch (EntryPointNotFoundException error)
        {
            throw new IOException("Exclusive project creation is unavailable on this system.", error);
        }
        if (result != 0)
            throw NativeError("Could not publish the new project without replacing a file.", Marshal.GetLastPInvokeError());
    }

    internal static Status Stat(SafeFileHandle file)
    {
        if (OperatingSystem.IsMacOS())
        {
            var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? FStatDarwinX64(file, out var status)
                : FStatDarwin(file, out status);
            return GetDarwinStatus(result, status);
        }

        return GetLinuxStatus(StatxHandle(file, "", AtEmptyPath, StatxFields, out var linux), linux);
    }

    internal static Status StatLeaf(string path)
    {
        if (OperatingSystem.IsMacOS())
        {
            var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? LStatDarwinX64(path, out var status)
                : LStatDarwin(path, out status);
            return GetDarwinStatus(result, status);
        }

        return GetLinuxStatus(StatxPath(AtCurrentDirectory, path, AtSymlinkNoFollow, StatxFields, out var linux), linux);
    }

    internal static void PreserveOwnership(SafeFileHandle staging, Ownership original)
    {
        var owner = Stat(staging).Owner;
        // The staging file must stay owned by its writer throughout the write.
        if (owner.User != original.User)
            throw new IOException("Saving this project would change the file owner.");
        if (owner.Group == original.Group)
            return;

        // An inode can inherit a different group from a setgid directory.
        var result = OperatingSystem.IsMacOS()
            ? ChownDarwin(staging, uint.MaxValue, original.Group)
            : ChownLinux(staging, uint.MaxValue, original.Group);
        if (result != 0)
            throw NativeError("Could not preserve the project group.");
        if (Stat(staging).Owner != original)
            throw new IOException("The filesystem did not preserve project ownership.");
    }

    private static Status GetLinuxStatus(int result, LinuxStat status)
    {
        if (result != 0)
            throw NativeError("Could not read project file metadata.");
        if ((status.Mask & StatxFields) != StatxFields)
            throw new IOException("The filesystem did not report project file metadata.");

        return RegularStatus(((ulong)status.DeviceMajor << 32) | status.DeviceMinor,
            status.Inode, status.Uid, status.Gid, status.Mode);
    }

    private static Status GetDarwinStatus(int result, DarwinStat status)
    {
        if (result != 0)
            throw NativeError("Could not read project file metadata.");
        return RegularStatus(status.Device, status.Inode, status.Uid, status.Gid, status.Mode);
    }

    private static Status RegularStatus(ulong device, ulong inode, uint uid, uint gid, ushort mode)
    {
        const int typeMask = 0xF000;
        const int regularFile = 0x8000;
        if ((mode & typeMask) != regularFile)
            throw new IOException("The project path must refer to a regular file without a leaf symlink.");

        return new(new(device, inode), new(uid, gid), (UnixFileMode)(mode & ~typeMask));
    }

    private static IOException NativeError(string message, int? error = null) =>
        new(message, new Win32Exception(error ?? Marshal.GetLastPInvokeError()));

    // Linux statx has a fixed kernel ABI across supported architectures.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(24)] public uint Gid;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }

    // Darwin's 64-bit-inode stat layout on arm64 and x64.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat
    {
        [FieldOffset(0)] public uint Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(16)] public uint Uid;
        [FieldOffset(20)] public uint Gid;
    }

    [DllImport(Linux, EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameLinux(int sourceDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        int destinationDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);

    [DllImport(Darwin, EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int RenameDarwin([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);

    [DllImport(Linux, EntryPoint = "open", SetLastError = true)]
    private static extern int OpenLinux([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport(Darwin, EntryPoint = "open", SetLastError = true)]
    private static extern int OpenDarwin([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport(Linux, EntryPoint = "statx", SetLastError = true)]
    private static extern int StatxHandle(SafeFileHandle file, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out LinuxStat status);

    [DllImport(Linux, EntryPoint = "statx", SetLastError = true)]
    private static extern int StatxPath(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out LinuxStat status);

    [DllImport(Darwin, EntryPoint = "fstat", SetLastError = true)]
    private static extern int FStatDarwin(SafeFileHandle file, out DarwinStat status);

    [DllImport(Darwin, EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int FStatDarwinX64(SafeFileHandle file, out DarwinStat status);

    [DllImport(Darwin, EntryPoint = "lstat", SetLastError = true)]
    private static extern int LStatDarwin([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat status);

    [DllImport(Darwin, EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int LStatDarwinX64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat status);

    [DllImport(Linux, EntryPoint = "fchown", SetLastError = true)]
    private static extern int ChownLinux(SafeFileHandle file, uint uid, uint gid);

    [DllImport(Darwin, EntryPoint = "fchown", SetLastError = true)]
    private static extern int ChownDarwin(SafeFileHandle file, uint uid, uint gid);
}
