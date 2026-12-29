using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using PluginCore;
using Serilog;
using Vanara.Windows.Shell;

namespace Kitopia.Desktop.Platform.Windows.AppTools;

internal sealed class StartMenu(string root)
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<StartMenu>();
    // Keep all source paths, including the losing aliases. Choose the same winner after a rescan.
    private SortedDictionary<string, SearchEntry> _shortcuts = new(StringComparer.OrdinalIgnoreCase);

    internal string Root => root;
    internal IEnumerable<SearchEntry> Entries => _shortcuts.Values;

    internal static bool IsShortcut(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".lnk" or ".url" or ".appref-ms";

    internal void Refresh(List<string>? changes, HashSet<string> invalid, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root)) return;
        try
        {
            if (changes is not null && !changes.Any(IsDirectoryChange))
            {
                // Keep the new spelling on a case-only rename, and resolve the final state rather than
                // replaying an installer's possibly reordered delete/create events.
                changes.Reverse();
                foreach (var path in changes.Where(IsShortcut).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Update(path, _shortcuts, invalid);
                }
                return;
            }

            var next = new SortedDictionary<string, SearchEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(root, "*", new EnumerationOptions
                     {
                         RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
                     }))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsShortcut(path)) Update(path, next, invalid);
            }
            if (Directory.Exists(root)) _shortcuts = next;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(exception, "开始菜单 {Root} 枚举不完整，保留现有索引", root);
        }
    }

    private bool IsDirectoryChange(string path)
    {
        if (Directory.Exists(path)) return true;
        if (_shortcuts.ContainsKey(path)) return false;
        var prefix = path + Path.DirectorySeparatorChar;
        return _shortcuts.Keys.Any(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private void Update(string path, SortedDictionary<string, SearchEntry> destination, HashSet<string> invalid)
    {
        try
        {
            try
            {
                File.GetAttributes(path);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                if (Directory.Exists(root)) destination.Remove(path);
                return;
            }

            var entry = ReadShortcut(path, out var missingTarget);
            if (entry.HasValue) destination[path] = entry.Value;
            else destination.Remove(path);
            if (missingTarget && !ConfigManger.Config.errorLnk.Contains(path)) invalid.Add(path);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A writer may still have the file locked. Do not turn a read failure into a deletion.
            if (_shortcuts.TryGetValue(path, out var cached)) destination[path] = cached;
            Logger.Debug(exception, "读取开始菜单快捷方式 {Shortcut} 失败", path);
        }
    }

    internal static SearchEntry? ReadShortcut(string path, out bool missingTarget)
    {
        missingTarget = false;
        var ignored = ConfigManger.Config.ignoreItems;
        if (ignored.Contains(path)) return null;
        var name = Path.GetFileNameWithoutExtension(path);
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".appref-ms":
                return new SearchEntry { DisplayName = name, OnlyKey = path, FileType = FileType.文件 };
            case ".url":
                string? url = null, icon = null;
                foreach (var line in File.ReadLines(path))
                {
                    if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)) url = line[4..];
                    if (line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase)) icon = line[9..];
                }
                if (string.IsNullOrWhiteSpace(url) || ignored.Contains(url)) return null;
                return new SearchEntry { DisplayName = name, OnlyKey = url, IconPath = icon, FileType = FileType.URL };
        }

        using var link = new ShellLink(path);
        name = link.Name;
        var target = link.ShortTargetPath;
        if (string.IsNullOrWhiteSpace(name) || (!string.IsNullOrWhiteSpace(target) && ignored.Contains(target)))
            return null;
        if (AppIndexer.IsWindowsInstallerShortcut(path, target))
            return new SearchEntry { DisplayName = name, OnlyKey = path, FileType = FileType.应用程序 };
        if (string.IsNullOrWhiteSpace(target)) return null;

        var fullName = Path.GetFullPath(target);
        if (ignored.Contains(fullName)) return null;
        try
        {
            if ((File.GetAttributes(fullName) & FileAttributes.Directory) != 0) return null;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            missingTarget = true;
            return null;
        }

        var fileName = Path.GetFileName(path);
        if (Path.GetExtension(fullName).ToLowerInvariant() is ".url" or ".txt" or ".chm" or ".pdf" or ".bat" ||
            Path.GetFileName(fullName).Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(fullName).Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("install", StringComparison.OrdinalIgnoreCase) || fileName.Contains("安装") ||
            fileName.Contains("卸载")) return null;

        var iconLocation = link.IconLocation?.ToString();
        return new SearchEntry
        {
            IconPath = string.IsNullOrWhiteSpace(iconLocation) ? null : iconLocation,
            DisplayName = name, OnlyKey = fullName, Arguments = link.Arguments,
            FileType = FileType.应用程序, StartDirectory = link.WorkingDirectory, LaunchPath = path
        };
    }
}
