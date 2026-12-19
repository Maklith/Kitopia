using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.utility.files")]
public sealed class FileUtilityNodes
{
    [AutoUnbox]
    public sealed record FileProperties([property: AutoUnboxProperty] string Name,
        [property: AutoUnboxProperty] string Extension, [property: AutoUnboxProperty] double Bytes,
        [property: AutoUnboxProperty] string CreatedUtc, [property: AutoUnboxProperty] string ModifiedUtc,
        [property: AutoUnboxProperty] bool ReadOnly, [property: AutoUnboxProperty] bool Hidden);

    [ScenarioMethod("lang.kitopiaex.files.properties", "path=lang.kitopiaex.utility.source",
        "Name=lang.kitopiaex.utility.filename", "Extension=lang.kitopiaex.utility.file_extension",
        "Bytes=lang.kitopiaex.utility.bytes", "CreatedUtc=lang.kitopiaex.files.created_utc",
        "ModifiedUtc=lang.kitopiaex.files.modified_utc", "ReadOnly=lang.kitopiaex.files.read_only",
        "Hidden=lang.kitopiaex.files.hidden", Id = "file.properties")]
    public static FileProperties GetFileProperties([SelfInput, Required] string path = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var file = new FileInfo(CheckedPath(path));
        if (!file.Exists) throw new FileNotFoundException(Lang.Get("lang.kitopiaex.utility.path_unavailable"), file.FullName);
        return new(file.Name, file.Extension, file.Length, file.CreationTimeUtc.ToString("O", CultureInfo.InvariantCulture),
            file.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture), file.IsReadOnly,
            (file.Attributes & FileAttributes.Hidden) != 0);
    }

    [ScenarioMethod("lang.kitopiaex.files.creation_time", "path=lang.kitopiaex.utility.source",
        "return=lang.kitopiaex.files.created_utc", Id = "file.creation-time")]
    public static string CreationTime([SelfInput, Required] string path = "", CancellationToken ct = default) =>
        GetFileProperties(path, ct).CreatedUtc;

    [ScenarioMethod("lang.kitopiaex.files.directory_size", "directory=lang.kitopiaex.utility.directory",
        "return=lang.kitopiaex.utility.bytes", Id = "path.directory-size")]
    public static double DirectorySize([SelfInput, Required] string directory = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        long bytes = 0;
        foreach (var entry in Tree(CheckedPath(directory), ct))
            if (entry is FileInfo file) bytes = checked(bytes + file.Length);
        return bytes;
    }

    [ScenarioMethod("lang.kitopiaex.files.available_name", "path=lang.kitopiaex.utility.path",
        "return=lang.kitopiaex.utility.path", Id = "path.available-name")]
    public static string AvailableName([SelfInput, Required] string path = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var full = CheckedPath(path, parentsOnly: true);
        var directory = Path.GetDirectoryName(full) ?? throw new ArgumentException(nameof(path));
        var attributes = Attributes(full);
        if (attributes is null) return full;
        var name = Path.GetFileName(full);
        var extension = (attributes.Value & FileAttributes.Directory) != 0 ? "" : Path.GetExtension(name);
        if (extension == name) extension = "";
        var stem = name[..^extension.Length];
        for (var suffix = 2; ; suffix = checked(suffix + 1))
        {
            ct.ThrowIfCancellationRequested();
            var candidate = Path.Combine(directory, $"{stem}_{suffix}{extension}");
            if (Attributes(candidate) is null) return candidate;
        }
    }

    [ScenarioMethod("lang.kitopiaex.files.common_directory", "name=lang.kitopiaex.files.directory_name",
        "return=lang.kitopiaex.utility.directory", Id = "path.common-directory")]
    public static string CommonDirectory([SelfInput] string name = "desktop", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var key = name.Trim().ToLowerInvariant();
        if (key == "temp") return Path.GetTempPath();
        var folder = key switch
        {
            "home" or "downloads" => Environment.SpecialFolder.UserProfile,
            "desktop" => Environment.SpecialFolder.DesktopDirectory,
            "documents" => Environment.SpecialFolder.MyDocuments,
            "pictures" => Environment.SpecialFolder.MyPictures,
            "music" => Environment.SpecialFolder.MyMusic,
            "videos" => Environment.SpecialFolder.MyVideos,
            "appdata" => Environment.SpecialFolder.ApplicationData,
            "localappdata" => Environment.SpecialFolder.LocalApplicationData,
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
        var path = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(path)) throw new DirectoryNotFoundException(Lang.Get("lang.kitopiaex.utility.path_unavailable"));
        return key == "downloads" ? Path.Combine(path, "Downloads") : path;
    }

    [ScenarioMethod("lang.kitopiaex.files.temp_file", "return=lang.kitopiaex.saved_path", Id = "file.create-temp")]
    public static string CreateTempFile(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Path.GetTempFileName();
    }

    [ScenarioMethod("lang.kitopiaex.files.temp_directory", "return=lang.kitopiaex.utility.directory", Id = "path.create-temp-directory")]
    public static string CreateTempDirectory(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Directory.CreateTempSubdirectory("Kitopia-").FullName;
    }

    [ScenarioMethod("lang.kitopiaex.files.path_type", "path=lang.kitopiaex.utility.path",
        "return=lang.kitopiaex.files.kind", Id = "path.type")]
    public static string PathType([SelfInput, Required] string path = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var attributes = Attributes(CheckedPath(path, parentsOnly: true));
        if (attributes is null) return "missing";
        if ((attributes.Value & FileAttributes.ReparsePoint) != 0) return "link";
        return (attributes.Value & FileAttributes.Directory) != 0 ? "directory" : "file";
    }

    [ScenarioMethod("lang.kitopiaex.files.relative", "path=lang.kitopiaex.utility.path",
        "directory=lang.kitopiaex.files.base_directory", "return=lang.kitopiaex.utility.path", Id = "path.relative")]
    public static string RelativePath([SelfInput, Required] string path = "", [SelfInput, Required] string directory = "",
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Path.GetRelativePath(directory, path);
    }

    [ScenarioMethod("lang.kitopiaex.files.absolute", "path=lang.kitopiaex.utility.path",
        "directory=lang.kitopiaex.files.base_directory", "return=lang.kitopiaex.utility.path", Id = "path.absolute")]
    public static string AbsolutePath([SelfInput, Required] string path = "", [SelfInput] string directory = "",
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return string.IsNullOrWhiteSpace(directory) ? Path.GetFullPath(path) : Path.GetFullPath(path, Path.GetFullPath(directory));
    }

    [ScenarioMethod("lang.kitopiaex.files.copy_many", "paths=lang.kitopiaex.utility.paths",
        "directory=lang.kitopiaex.utility.directory", "return=lang.kitopiaex.utility.paths", Id = "path.copy-many")]
    public static async Task<IReadOnlyList<string>> CopyMany(IReadOnlyList<string> paths,
        [SelfInput, Required] string directory = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.utility.files_required"), nameof(paths));
        var folder = CheckedPath(directory);
        var names = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var sources = new string[paths.Count];
        var targets = new string[paths.Count];
        for (var i = 0; i < paths.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var source = sources[i] = CheckedPath(paths[i]);
            if (!File.Exists(source)) throw new FileNotFoundException(Lang.Get("lang.kitopiaex.utility.path_unavailable"), source);
            var target = targets[i] = Path.Combine(folder, Path.GetFileName(source));
            if (!names.Add(target) || Attributes(target) is not null)
                throw new IOException($"{Lang.Get("lang.kitopiaex.batch_rename.conflict")} {target}");
        }

        ct.ThrowIfCancellationRequested();
        var stage = CreateStage(folder);
        try
        {
            var files = new FileNodes();
            foreach (var source in sources)
                await files.Copy(CheckedPath(source), Path.Combine(stage.FullName, Path.GetFileName(source)), ct).ConfigureAwait(false);
            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                File.Move(Path.Combine(stage.FullName, Path.GetFileName(target)), target, overwrite: false);
            }
            return targets;
        }
        finally { stage.Delete(recursive: true); }
    }

    [ScenarioMethod("lang.kitopiaex.files.copy_directory", "source=lang.kitopiaex.utility.directory",
        "destination=lang.kitopiaex.utility.new_directory", "return=lang.kitopiaex.utility.directory", Id = "path.copy-directory")]
    public static async Task<string> CopyDirectory([SelfInput, Required] string source = "",
        [SelfInput, Required] string destination = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var root = CheckedPath(source);
        var target = CheckedPath(destination);
        var relative = Path.GetRelativePath(root, target);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException(Lang.Get("lang.kitopiaex.files.nested"));
        if (Attributes(target) is not null) throw new IOException(Lang.Get("lang.kitopiaex.batch_rename.conflict"));

        // Finish enumeration before staging so even aliases of the source cannot include the copy itself.
        var entries = Tree(root, ct).ToList();
        ct.ThrowIfCancellationRequested();
        var stage = CreateStage(Path.GetDirectoryName(target)!);
        try
        {
            var files = new FileNodes();
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                var output = Path.Combine(stage.FullName, Path.GetRelativePath(root, entry.FullName));
                if (entry is DirectoryInfo) Directory.CreateDirectory(output);
                else await files.Copy(CheckedPath(entry.FullName), output, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            Directory.Move(stage.FullName, target);
            return target;
        }
        catch
        {
            stage.Delete(recursive: true);
            throw;
        }
    }

    [ScenarioMethod("lang.kitopiaex.files.wait_written", "path=lang.kitopiaex.utility.source",
        "stable=lang.kitopiaex.files.stable", "timeout=lang.kitopiaex.utility.timeout",
        "return=lang.kitopiaex.utility.result", Id = "wait.file-written")]
    public static async Task<bool> WaitForFileWritten([SelfInput, Required] string path = "", [SelfInput] int stable = 500,
        [SelfInput] int timeout = 30000, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stable);
        ArgumentOutOfRangeException.ThrowIfNegative(timeout);
        var timer = Stopwatch.StartNew();
        var full = CheckedPath(path);
        (long Length, DateTime Modified)? previous = null;
        long since = 0;
        while (timer.ElapsedMilliseconds < timeout)
        {
            ct.ThrowIfCancellationRequested();
            CheckedPath(full);
            try
            {
                using var input = File.OpenRead(full);
                var current = (input.Length, File.GetLastWriteTimeUtc(input.SafeFileHandle));
                ct.ThrowIfCancellationRequested();
                var now = timer.ElapsedMilliseconds;
                if (previous != current) since = now;
                else if (now - since >= stable && now < timeout) return true;
                previous = current;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                previous = null;
            }
            var remaining = timeout - timer.ElapsedMilliseconds;
            if (remaining > 0) await Task.Delay((int)Math.Min(remaining, Math.Min(stable, 100)), ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        return false;
    }

    [ScenarioMethod("lang.kitopiaex.files.read_line", "path=lang.kitopiaex.utility.source",
        "line=lang.kitopiaex.files.line_number", "fallback=lang.kitopiaex.utility.fallback",
        "return=lang.kitopiaex.text", Id = "file.read-line")]
    public static async Task<string> ReadLine([SelfInput, Required] string path = "", [SelfInput] int line = 1,
        [SelfInput] string fallback = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(line);
        await foreach (var text in File.ReadLinesAsync(CheckedPath(path), ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (--line == 0) return text;
        }
        return fallback;
    }

    private static DirectoryInfo CreateStage(string directory)
    {
        var stage = Path.Combine(directory, Path.GetRandomFileName());
        if (Attributes(stage) is not null) throw new IOException(Lang.Get("lang.kitopiaex.batch_rename.conflict"));
        return OperatingSystem.IsWindows() ? Directory.CreateDirectory(stage) :
            Directory.CreateDirectory(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static IEnumerable<FileSystemInfo> Tree(string root, CancellationToken ct)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(CheckedPath(directory)).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException(Lang.Get("lang.kitopiaex.utility.link_unsupported"));
                if (entry is DirectoryInfo) pending.Push(entry.FullName);
                yield return entry;
            }
        }
    }

    internal static string CheckedPath(string path, bool parentsOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var current = Path.GetPathRoot(full)!;
        var end = parentsOnly ? Path.GetDirectoryName(full) ?? current : full;
        foreach (var segment in end[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (Attributes(current) is not { } attributes) break;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException(Lang.Get("lang.kitopiaex.utility.link_unsupported"));
        }
        return full;
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
