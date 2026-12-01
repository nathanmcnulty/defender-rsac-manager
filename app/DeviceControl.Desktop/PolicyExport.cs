using System.Text;

namespace DeviceControl.Desktop;

internal sealed class PolicyExport(Action<string, string>? publish = null)
{
    internal sealed record Destination(string Path, string Text);

    internal void Publish(IReadOnlyList<Destination> destinations)
    {
        var files = new HashSet<ExportFileIdentity>();
        var names = new HashSet<(ExportFileIdentity, string)>();
        var entries = new List<ExportEntry>();
        foreach (var destination in destinations)
        {
            var path = ResolveDestination(destination.Path);
            var directory = ExportFileIdentity.Read(Path.GetDirectoryName(path)!, directory: true)!.Value;
            var file = ExportFileIdentity.Read(path);
            // Use conservative name equality and no-overwrite publication for new paths.
            var name = Path.GetFileName(path).Normalize().ToUpperInvariant();
            if (!names.Add((directory, name)) || file is { } existing && !files.Add(existing))
                throw new IOException("Choose distinct destinations for the policy files.");
            entries.Add(new(path, destination.Text, directory, file));
        }

        var cleanupFailures = new List<string>();
        Exception? failure = null;
        try
        {
            foreach (var entry in entries)
                entry.Stage();
            foreach (var entry in entries)
                entry.Publish(publish ?? ExportFileMove.ToVacantPath);
        }
        catch (Exception error)
        {
            failure = error;
            foreach (var entry in Enumerable.Reverse(entries))
                entry.Rollback(cleanupFailures);
        }
        finally
        {
            foreach (var entry in entries)
                entry.CleanUp(failure is null, cleanupFailures);
        }

        if (failure is not null || cleanupFailures.Count > 0)
        {
            var summary = failure is null ? "Policy files were exported with cleanup errors." :
                $"Policy export failed. {failure.Message}";
            throw new IOException(string.Join(Environment.NewLine, new[] { summary }.Concat(cleanupFailures)), failure);
        }
    }

    private static string ResolveDestination(string path)
    {
        path = Path.GetFullPath(path);
        var name = Path.GetFileName(path);
        if (name.Length == 0 || (OperatingSystem.IsWindows() &&
            (name.EndsWith('.') || name.EndsWith(' ') || name.Contains(':'))))
            throw new IOException($"Choose a regular file destination for '{path}'.");
        var directory = Path.GetDirectoryName(path) ?? throw new IOException($"Choose a file destination for '{path}'.");
        return Path.Combine(ResolveDirectory(new(directory)), name);
    }

    private static string ResolveDirectory(DirectoryInfo directory, int links = 0)
    {
        if (links >= 40)
            throw new IOException("Too many directory aliases in the export path.");
        if (directory.Parent is not { } parent)
            return directory.FullName;
        var candidate = new DirectoryInfo(Path.Combine(ResolveDirectory(parent, links), directory.Name));
        if (candidate.ResolveLinkTarget(returnFinalTarget: false) is DirectoryInfo target)
            return ResolveDirectory(target, links + 1);
        if (!candidate.Exists)
            throw new DirectoryNotFoundException($"The export directory '{candidate.FullName}' does not exist.");
        if ((candidate.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Unsupported directory alias '{candidate.FullName}'.");
        return candidate.FullName;
    }

    private sealed class ExportEntry(string path, string text, ExportFileIdentity directory, ExportFileIdentity? original)
    {
        internal string Path { get; } = path;
        private readonly string temporary = Sibling(path, "tmp");
        private readonly string backup = Sibling(path, "bak");
        private bool staged;
        private bool backedUp;
        private bool published;
        private ExportFileIdentity? stagedIdentity;

        internal void Stage()
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                staged = true;
                stream.Write(Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            stagedIdentity = ExportFileIdentity.Read(temporary)
                ?? throw new IOException($"Cannot verify staged export file '{temporary}'.");
        }

        internal void Publish(Action<string, string> move)
        {
            if (ExportFileIdentity.Read(temporary) != stagedIdentity)
                throw new IOException($"Staged export file changed before publication: '{temporary}'.");
            if (ExportFileIdentity.Read(System.IO.Path.GetDirectoryName(Path)!, directory: true) != directory ||
                ExportFileIdentity.Read(Path) != original)
                throw new IOException($"Export destination changed after selection: '{Path}'.");
            if (original is not null)
            {
                ExportFileMove.ToVacantPath(Path, backup);
                backedUp = true;
            }
            move(temporary, Path);
            staged = false;
            published = true;
        }

        internal void Rollback(List<string> errors)
        {
            if (backedUp)
            {
                try
                {
                    if (ExportFileIdentity.Read(System.IO.Path.GetDirectoryName(Path)!, directory: true) != directory)
                        throw new IOException("The destination directory changed.");
                    // A no-overwrite move can restore an empty destination. Never delete an occupant:
                    // even a matching identity would not make a subsequent path-based delete conditional.
                    ExportFileMove.ToVacantPath(backup, Path);
                    backedUp = false;
                    return;
                }
                catch (Exception error)
                {
                    errors.Add($"Rollback failed for '{Path}'. {error.Message} Original retained at '{backup}'.");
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
                    : current == stagedIdentity ? "The destination matched the staged file when inspected."
                    : "The destination had a different file identity when inspected.";
            }
            catch (Exception error)
            {
                observation = $"The destination identity could not be inspected. {error.Message}";
            }
            return $"Published destination '{Path}' was left untouched by rollback. {observation}";
        }

        internal void CleanUp(bool exportSucceeded, List<string> errors)
        {
            if (staged)
                Delete(temporary);
            if (backedUp && exportSucceeded)
                Delete(backup);

            void Delete(string artifact)
            {
                try { File.Delete(artifact); }
                catch (Exception error) { errors.Add($"Could not remove '{artifact}'. {error.Message}"); }
            }
        }

        private static string Sibling(string path, string extension) =>
            System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, $".device-control-export-{Guid.NewGuid():N}.{extension}");
    }
}
