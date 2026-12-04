using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DeviceControl.Desktop;

internal sealed class ExportStage(string parent, string prefix) : IDisposable
{
    private string? privateDirectory;
    private ExportFilePin? pin;
    internal string? Path { get; private set; }

    internal ExportFileIdentity Identity => pin!.Identity;

    internal FileStream Open()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.Read | FileShare.Delete
        };
        var name = System.IO.Path.Combine(parent, $"{prefix}{Guid.NewGuid():N}");
        var path = name + ".tmp";
        if (!OperatingSystem.IsWindows())
        {
            // Create the directory exclusively with 0700 from the start, on the
            // destination filesystem. Same-user changes are still possible.
            const uint ownerOnly = 0x1C0;
            if (Mkdir(name, ownerOnly) != 0)
                throw new IOException($"Could not create staging directory '{name}'. " +
                    new Win32Exception(Marshal.GetLastPInvokeError()).Message);
            privateDirectory = name;
            path = System.IO.Path.Combine(name, "stage.tmp");
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        FileStream? stream = null;
        try
        {
            stream = new FileStream(path, options);
            Path = path;
            pin = ExportFileIdentity.Pin(path);
            if (pin?.Identity != ExportFileIdentity.Read(stream.SafeFileHandle, path))
                throw new IOException($"Staged export file changed during creation: '{path}'.");
            return stream;
        }
        catch
        {
            stream?.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        pin?.Dispose();
        RemoveEmptyDirectory();
    }

    private void RemoveEmptyDirectory()
    {
        if (privateDirectory is null)
            return;
        // Only remove an empty directory. Never unlink an occupant of a staging path.
        try { Directory.Delete(privateDirectory, recursive: false); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int Mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
}
