using System.Text;

namespace DeviceControl.Desktop;

internal sealed class PolicyExport(Action<string, string>? publish = null, Func<string, string, ExportFilePin>? backupMove = null,
    Action<string, string>? restoreMove = null)
{
    internal sealed record Destination(string SelectedPath, string Path, string Text,
        ExportFileIdentity Directory, ExportFilePin? Original) : IDisposable
    {
        internal ExportFileIdentity? File => Original?.Identity;

        public void Dispose() => Original?.Dispose();

        internal static Destination Capture(string selectedPath, string text)
        {
            selectedPath = System.IO.Path.GetFullPath(selectedPath);
            var path = ExportDestinationPath.Resolve(selectedPath);
            var directory = ExportFileIdentity.Read(System.IO.Path.GetDirectoryName(path)!, directory: true)!.Value;
            return new(selectedPath, path, text, directory, ExportFileIdentity.Pin(path));
        }

        internal void Revalidate() => Revalidate(File);

        internal void Revalidate(ExportFileIdentity? expectedFile)
        {
            if (ExportDestinationPath.Resolve(SelectedPath) != Path ||
                ExportFileIdentity.Read(System.IO.Path.GetDirectoryName(Path)!, directory: true) != Directory ||
                ExportFileIdentity.Read(Path) != expectedFile)
                throw new IOException($"Export destination changed after selection: '{SelectedPath}'.");
        }
    }

    internal static void ValidateDestinations(IReadOnlyList<Destination> destinations)
    {
        var files = new HashSet<ExportFileIdentity>();
        var names = new HashSet<(ExportFileIdentity, string)>();
        foreach (var destination in destinations)
        {
            // Use conservative name equality and no-overwrite publication for new paths.
            var name = Path.GetFileName(destination.Path).Normalize().ToUpperInvariant();
            if (!names.Add((destination.Directory, name)) ||
                destination.File is { } existing && !files.Add(existing))
                throw new IOException("Choose distinct destinations for the policy files.");
            destination.Revalidate();
        }
    }

    internal IReadOnlyList<string> Publish(IReadOnlyList<Destination> destinations)
    {
        ValidateDestinations(destinations);
        var entries = destinations.Select(destination => new ExportEntry(destination)).ToArray();
        try
        {
            foreach (var entry in entries)
                entry.Stage();
            foreach (var destination in destinations)
                destination.Revalidate();
            // Verify every moved original before publishing any part of the export.
            foreach (var entry in entries)
                entry.BackUpOriginal(backupMove ?? ExportFileMove.ToBackup);
            foreach (var entry in entries)
                entry.Publish(publish ?? ExportFileMove.ToVacantPath);
            foreach (var entry in entries)
                entry.VerifyPublication();
        }
        catch (Exception error)
        {
            var recovery = new List<string> { $"Policy export failed. {error.Message}" };
            foreach (var entry in Enumerable.Reverse(entries))
                entry.Rollback(recovery, restoreMove ?? ExportFileMove.ToVacantPath);
            foreach (var entry in entries)
                if (entry.RetainedStage is { } stage)
                    recovery.Add($"Staging path left untouched: '{stage}'.");
            throw new IOException(string.Join(Environment.NewLine, recovery), error);
        }
        finally
        {
            foreach (var entry in entries)
                entry.Dispose();
        }

        return entries.Select(entry => entry.RetainedBackup).OfType<string>().ToArray();
    }

    private sealed class ExportEntry(Destination destination) : IDisposable
    {
        private string Path => destination.Path;
        private readonly ExportStage stage = new(System.IO.Path.GetDirectoryName(destination.Path)!, ".device-control-export-");
        private readonly string backup = Sibling(destination.Path, "bak");
        private bool backedUp;
        private ExportFilePin? displaced;
        private ExportFileIdentity? DisplacedIdentity => displaced?.Identity;
        private bool published;
        private ExportFileIdentity StagedIdentity => stage.Identity;

        internal string? RetainedStage => published ? null : stage.Path;
        internal string? RetainedBackup => backedUp ? backup : null;

        internal void Stage()
        {
            using var stream = stage.Open();
            stream.Write(Encoding.UTF8.GetBytes(destination.Text));
            stream.Flush(flushToDisk: true);
        }

        internal void BackUpOriginal(Func<string, string, ExportFilePin> move)
        {
            if (destination.File is not { } original)
                return;
            destination.Revalidate();
            displaced = move(Path, backup);
            backedUp = true;
            ExportFileMove.VerifyArrival(Path, backup, displaced.Identity);
            if (displaced.Identity != original)
                throw new IOException($"Export destination changed during backup: '{Path}'.");
        }

        internal void Publish(Action<string, string> move)
        {
            var temporary = stage.Path!;
            if (ExportFileIdentity.Read(temporary) != StagedIdentity)
                throw new IOException($"Staged export file changed before publication: '{temporary}'.");
            destination.Revalidate(expectedFile: null);
            move(temporary, Path);
            published = true;
            ExportFileMove.VerifyArrival(temporary, Path, StagedIdentity);
        }

        public void Dispose()
        {
            displaced?.Dispose();
            stage.Dispose();
        }

        internal void VerifyPublication()
        {
            destination.Revalidate(StagedIdentity);
            if (destination.File is { } original)
                ExportFileMove.VerifyArrival(Path, backup, original);
        }

        internal void Rollback(List<string> errors, Action<string, string> restore)
        {
            if (backedUp)
            {
                try
                {
                    if (ExportFileIdentity.Read(System.IO.Path.GetDirectoryName(Path)!, directory: true) != destination.Directory)
                        throw new IOException("The destination directory changed.");
                    ExportFileMove.Restore(backup, Path, DisplacedIdentity, restore);
                    if (ExportFileIdentity.Read(System.IO.Path.GetDirectoryName(Path)!, directory: true) != destination.Directory)
                        throw new IOException($"The destination directory for '{Path}' changed during restoration.");
                    backedUp = false;
                    if (DisplacedIdentity != destination.File)
                        errors.Add($"The file moved during backup was restored to '{Path}'.");
                    return;
                }
                catch (Exception error)
                {
                    var recovery = ExportFileMove.DescribeBackup(backup, DisplacedIdentity, DisplacedIdentity == destination.File);
                    errors.Add($"Rollback failed for '{Path}'. {error.Message} {recovery}");
                }
            }

            if (published)
                errors.Add(PublicationRecovery());
        }

        private string PublicationRecovery()
        {
            string observation;
            try
            {
                var current = ExportFileIdentity.Read(Path);
                observation = current is null ? "The destination was empty when inspected."
                    : current == StagedIdentity ? "The destination matched the staged file when inspected."
                    : "The destination had a different file identity when inspected.";
            }
            catch (Exception error)
            {
                observation = $"The destination identity could not be inspected. {error.Message}";
            }
            return $"Published destination '{Path}' was left untouched by rollback. {observation}";
        }

        private static string Sibling(string path, string extension) =>
            System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, $".device-control-export-{Guid.NewGuid():N}.{extension}");
    }
}
