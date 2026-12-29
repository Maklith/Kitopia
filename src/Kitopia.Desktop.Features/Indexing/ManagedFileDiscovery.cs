using Kitopia.Desktop.Features.Services.Config;

namespace Kitopia.Desktop.Features.Indexing;

internal static class ManagedFileDiscovery
{
    private static readonly EnumerationOptions Options = new()
    {
        // Any unreadable directory must abort the staging pass, not look like an empty directory.
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    internal static IEnumerable<string> Enumerate(KitopiaConfig config, CancellationToken cancellationToken)
    {
        var ignoredPaths = IndexService.GetIgnoredPathSnapshot(config);
        var transientNames = config.transientDirectoryNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var roots = config.managedIndexDirectories.Concat([
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        ]).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var pending = new Stack<string>();
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(root)) continue;
            pending.Push(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
            while (pending.TryPop(out var directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (transientNames.Contains(Path.GetFileName(directory))
                    || IndexService.IsIgnoredPath(directory, ignoredPaths)) continue;

                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", Options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entry is DirectoryInfo) pending.Push(entry.FullName);
                    else if (IndexService.ShouldAutomaticallyIndexFile(entry.FullName, true, ignoredPaths, config))
                        yield return entry.FullName;
                }
            }
        }

        foreach (var file in config.managedIndexFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(file)) continue;
            var path = Path.GetFullPath(file);
            if (IndexService.IsIgnoredPath(path, ignoredPaths)) continue;
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            if ((attributes & FileAttributes.Directory) == 0) yield return path;
        }
    }
}
