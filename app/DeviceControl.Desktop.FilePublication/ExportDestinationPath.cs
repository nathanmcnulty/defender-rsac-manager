namespace DeviceControl.Desktop;

internal static class ExportDestinationPath
{
    internal static string Resolve(string path)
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
}
