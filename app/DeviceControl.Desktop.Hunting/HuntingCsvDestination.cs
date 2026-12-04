using System.Text;

namespace DeviceControl.Desktop.Hunting;

internal sealed class HuntingCsvDestination : IDisposable
{
    private readonly string selectedPath;
    private readonly string path;
    private readonly string directory;
    private readonly ExportFileIdentity directoryIdentity;
    private readonly FileSnapshot? original;
    private readonly ExportFilePin? originalPin;

    internal HuntingCsvDestination(string selectedPath)
    {
        this.selectedPath = Path.GetFullPath(selectedPath);
        path = ExportDestinationPath.Resolve(this.selectedPath);
        directory = Path.GetDirectoryName(path)!;
        directoryIdentity = ExportFileIdentity.Read(directory, directory: true)!.Value;
        originalPin = ExportFileIdentity.Pin(path);
        try
        {
            original = Snapshot(path);
            if (original?.Identity != originalPin?.Identity)
                throw Changed();
        }
        catch
        {
            originalPin?.Dispose();
            throw;
        }
    }

    public void Dispose() => originalPin?.Dispose();

    internal bool Exists => original is not null;

    internal string? Publish(Action<TextWriter> serialize, CancellationToken token,
        Action<FileStream>? flush = null, Func<string, string, ExportFilePin>? displace = null,
        Action<string, string>? publish = null, Action<string, string>? restore = null)
    {
        token.ThrowIfCancellationRequested();
        CheckDestination();
        using var stage = new ExportStage(directory, ".device-control-csv-");
        var moved = false;
        try
        {
            using (var stream = stage.Open())
            {
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
                    serialize(writer);
                if (flush is null)
                    stream.Flush(flushToDisk: true);
                else
                    flush(stream);
            }
            token.ThrowIfCancellationRequested();
            CheckDestination();
            return PublishStaged(stage.Path!, stage.Identity, displace ?? ExportFileMove.ToBackup,
                publish ?? ExportFileMove.ToVacantPath, restore ?? ExportFileMove.ToVacantPath, ref moved);
        }
        catch (Exception error) when (!moved && stage.Path is not null)
        {
            throw new IOException($"{error.Message} Staging path left untouched: '{stage.Path}'.", error);
        }
    }

    private string? PublishStaged(string staged, ExportFileIdentity stagedIdentity, Func<string, string, ExportFilePin> displace,
        Action<string, string> publish, Action<string, string> restore, ref bool moved)
    {
        if (original is null)
        {
            MoveStaged(staged, stagedIdentity, publish, ref moved);
            CheckDirectory();
            return null;
        }

        var backup = Sibling("bak");
        using var displacedPin = displace(path, backup);
        var displaced = displacedPin.Identity;
        var originalVerified = false;
        try
        {
            CheckDirectory();
            ExportFileMove.VerifyArrival(path, backup, displaced);
            originalVerified = displaced == original.Value.Identity && Snapshot(backup) == original;
            if (!originalVerified)
                throw Changed();
            MoveStaged(staged, stagedIdentity, publish, ref moved);
            CheckDirectory();
            ExportFileMove.VerifyArrival(path, backup, original.Value.Identity);
            ExportFileMove.VerifyArrival(staged, path, stagedIdentity);
        }
        catch (Exception publicationError)
        {
            try
            {
                if (ExportFileIdentity.Read(directory, directory: true) != directoryIdentity)
                    throw Changed();
                ExportFileMove.Restore(backup, path, displaced, restore);
                if (ExportFileIdentity.Read(directory, directory: true) != directoryIdentity)
                    throw new IOException($"The destination directory for '{path}' changed during restoration.");
            }
            catch (Exception recoveryError)
            {
                var recovery = ExportFileMove.DescribeBackup(backup, displaced, originalVerified);
                throw new IOException($"CSV publication could not restore '{path}'. " +
                    $"{publicationError.Message} {recoveryError.Message} {recovery}",
                    new AggregateException(publicationError, recoveryError));
            }
            if (!originalVerified)
                throw new IOException($"{publicationError.Message} The file moved during backup was restored to '{path}'.",
                    publicationError);
            throw;
        }
        return backup;
    }

    private void MoveStaged(string staged, ExportFileIdentity stagedIdentity, Action<string, string> publish, ref bool moved)
    {
        if (ExportFileIdentity.Read(staged) != stagedIdentity)
            throw new IOException("The staged CSV changed before publication.");
        publish(staged, path);
        moved = true;
        ExportFileMove.VerifyArrival(staged, path, stagedIdentity);
    }

    private void CheckDestination()
    {
        CheckDirectory();
        if (Snapshot(path) != original)
            throw Changed();
    }

    private void CheckDirectory()
    {
        if (ExportDestinationPath.Resolve(selectedPath) != path ||
            ExportFileIdentity.Read(directory, directory: true) != directoryIdentity)
            throw Changed();
    }

    private string Sibling(string extension) => Path.Combine(directory, $".device-control-csv-{Guid.NewGuid():N}.{extension}");
    private IOException Changed() => new($"CSV destination changed after selection: '{selectedPath}'.");

    private static FileSnapshot? Snapshot(string file)
    {
        if (ExportFileIdentity.Read(file) is not { } identity)
            return null;
        var info = new FileInfo(file);
        return new(identity, info.Length, info.LastWriteTimeUtc);
    }

    private readonly record struct FileSnapshot(ExportFileIdentity Identity, long Length, DateTime LastWriteTime);
}
