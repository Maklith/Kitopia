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

    internal static IEnumerable<string> Roots(KitopiaConfig config) =>
        config.managedIndexDirectories.Concat([
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        ]).Where(root => !string.IsNullOrWhiteSpace(root))
          .Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))
          .Distinct(IndexService.EntryKeyComparer);

    internal static (List<string> Upserts, List<string> Deleted, List<string> Excluded) ClassifyChanges(
        KitopiaConfig config, IEnumerable<string> paths, CancellationToken token)
    {
        var roots = Roots(config).ToArray();
        var explicitFiles = config.managedIndexFiles.Where(file => !string.IsNullOrWhiteSpace(file))
            .Select(Path.GetFullPath).ToHashSet(IndexService.EntryKeyComparer);
        var ignored = IndexService.GetIgnoredPathSnapshot(config);
        var upserts = new List<string>();
        var deleted = new List<string>();
        var excluded = new List<string>();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var explicitFile = explicitFiles.Contains(path);
            if (IndexService.IsIgnoredPath(path, ignored)) continue;
            if (!explicitFile && (!roots.Any(root => IndexService.IsSameOrDescendantPath(path, root)) ||
                !IndexService.ShouldAutomaticallyIndexFile(path, true, ignored, config))) continue;
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) != 0 ||
                    (!explicitFile && (attributes & FileAttributes.ReparsePoint) != 0))
                {
                    excluded.Add(path);
                    continue;
                }
                if (!explicitFile)
                {
                    // Full discovery skips linked subtrees. Never admit a path through one via a watcher.
                    var parent = Directory.GetParent(path);
                    while (parent is not null && !roots.Contains(parent.FullName, IndexService.EntryKeyComparer))
                    {
                        if ((File.GetAttributes(parent.FullName) & FileAttributes.ReparsePoint) != 0) break;
                        parent = parent.Parent;
                    }
                    if (parent is null || !roots.Contains(parent.FullName, IndexService.EntryKeyComparer))
                    {
                        excluded.Add(path);
                        continue;
                    }
                }
                upserts.Add(path);
            }
            catch (FileNotFoundException) { deleted.Add(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A missing parent, offline drive or inaccessible share is not proof of deletion.
            }
        }
        return (upserts, deleted, excluded);
    }

    internal static IEnumerable<string> Enumerate(KitopiaConfig config, CancellationToken cancellationToken)
    {
        var ignoredPaths = IndexService.GetIgnoredPathSnapshot(config);
        var transientNames = config.transientDirectoryNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        foreach (var root in Roots(config))
        {
            cancellationToken.ThrowIfCancellationRequested();
            pending.Push(root);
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
