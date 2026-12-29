using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using KitopiaEx.BatchRename;
using KitopiaEx.ImageCompression;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;
using SharpHook;
using SharpHook.Data;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.utility.interaction")]
public sealed class DesktopInteractionNodes
{
    internal static Window? ActiveWindow()
    {
        var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        return desktop?.Windows.FirstOrDefault(window => window.IsActive) ?? desktop?.MainWindow;
    }

    [ScenarioMethod("lang.kitopiaex.utility.clipboard_image", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.image_data", Id = "clipboard.read-image")]
    public ScreenCaptureResult ClipboardImage(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var clipboard = Kitopia.ServiceProvider?.GetService<IClipboardService>() ??
            throw new NotSupportedException(Lang.Get("lang.kitopiaex.utility.clipboard_unavailable"));
        var image = clipboard.GetImage() ?? throw new InvalidOperationException(Lang.Get("lang.kitopiaex.utility.no_clipboard_image"));
        if (image.Empty())
        {
            image.Dispose();
            throw new InvalidOperationException(Lang.Get("lang.kitopiaex.utility.no_clipboard_image"));
        }
        return new ScreenCaptureResult { Source = image };
    }

    [ScenarioMethod("lang.kitopiaex.utility.copy_files", "paths=lang.kitopiaex.utility.paths",
        "ct=lang.kitopiaex.utility.cancellation", Id = "clipboard.write-files")]
    public Task CopyFiles(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (paths.Count == 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.utility.paths_required"), nameof(paths));
        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var owner = ActiveWindow();
            if (owner?.Clipboard is not { } clipboard)
                throw new NotSupportedException(Lang.Get("lang.kitopiaex.utility.clipboard_unavailable"));
            var items = new List<IStorageItem>(paths.Count);
            try
            {
                foreach (var path in paths)
                {
                    ct.ThrowIfCancellationRequested();
                    var fullPath = Path.GetFullPath(path);
                    IStorageItem? item = Directory.Exists(fullPath)
                        ? await owner.StorageProvider.TryGetFolderFromPathAsync(fullPath)
                        : await owner.StorageProvider.TryGetFileFromPathAsync(fullPath);
                    items.Add(item ?? throw new FileNotFoundException(Lang.Get("lang.kitopiaex.utility.path_unavailable"), fullPath));
                }
                ct.ThrowIfCancellationRequested();
                await clipboard.SetFilesAsync(items);
                await clipboard.FlushAsync();
            }
            finally
            {
                foreach (var item in items) item.Dispose();
            }
        });
    }

    [ScenarioMethod("lang.kitopiaex.utility.pick_folder", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.directory", "Path=lang.kitopiaex.utility.directory",
        "Confirmed=lang.kitopiaex.dialog.confirmed", Id = "interaction.pick-folder")]
    public Task<InteractionNodes.PathResult> PickFolder(CancellationToken ct = default) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        ct.ThrowIfCancellationRequested();
        if (ActiveWindow()?.StorageProvider is not { CanPickFolder: true } storage)
            throw new NotSupportedException(Lang.Get("lang.kitopiaex.utility.folder_picker_unavailable"));
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Lang.Get("lang.kitopiaex.utility.pick_folder"), AllowMultiple = false
        });
        using var folder = folders.FirstOrDefault();
        ct.ThrowIfCancellationRequested();
        return new InteractionNodes.PathResult(folder?.TryGetLocalPath() ?? "");
    });
}

[ScenarioMethodCategory("lang.kitopiaex.utility.files")]
public sealed class FileManagementNodes
{
    [ScenarioMethod("lang.kitopiaex.utility.batch_rename", "paths=lang.kitopiaex.utility.paths",
        "prefix=lang.kitopiaex.batch_rename.prefix", "suffix=lang.kitopiaex.batch_rename.suffix",
        "findText=lang.kitopiaex.batch_rename.find", "replaceText=lang.kitopiaex.batch_rename.replace",
        "baseName=lang.kitopiaex.batch_rename.base_name", "addNumber=lang.kitopiaex.batch_rename.numbering",
        "startNumber=lang.kitopiaex.batch_rename.start_number", "numberDigits=lang.kitopiaex.batch_rename.digits",
        "return=lang.kitopiaex.utility.renamed_paths", Id = "path.batch-rename")]
    public async Task<IReadOnlyList<string>> BatchRenameFiles(IReadOnlyList<string> paths,
        [SelfInput] string prefix = "", [SelfInput] string suffix = "", [SelfInput] string findText = "",
        [SelfInput] string replaceText = "", [SelfInput] string baseName = "", [SelfInput] bool addNumber = false,
        [SelfInput] int startNumber = 1, [SelfInput] int numberDigits = 3, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (paths.Count == 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.utility.files_required"), nameof(paths));
        using var batch = new BatchRenameViewModel(null)
        {
            Prefix = prefix, Suffix = suffix, FindText = findText, ReplaceText = replaceText, BaseName = baseName,
            AddNumber = addNumber, StartNumber = startNumber, NumberDigits = numberDigits
        };
        // Accept only the explicit file list. The window importer also expands directories and skips missing files.
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            batch.Items.Add(new BatchRenameItem(Path.GetFullPath(path)));
        }
        await batch.StartAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (batch.Items.FirstOrDefault(item => item.HasError) is { } failed)
            throw new IOException($"{failed.SourcePath}: {failed.Error}");
        return batch.Items.Select(item => item.OutputPath!).ToArray();
    }

    [ScenarioMethod("lang.kitopiaex.utility.traverse", "directory=lang.kitopiaex.utility.directory",
        "pattern=lang.kitopiaex.utility.glob", "folders=lang.kitopiaex.utility.folders_only",
        "recursive=lang.kitopiaex.utility.recursive", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.paths", Id = "path.traverse")]
    public IReadOnlyList<string> Traverse([SelfInput, Required] string directory = "", [SelfInput] string pattern = "*",
        [SelfInput] bool folders = false, [SelfInput] bool recursive = true, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true, RecurseSubdirectories = recursive
        };
        var result = new List<string>();
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options))
        {
            ct.ThrowIfCancellationRequested();
            if ((entry is DirectoryInfo) == folders && FileSystemName.MatchesSimpleExpression(pattern, entry.Name, true))
                result.Add(entry.FullName);
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    [ScenarioMethod("lang.kitopiaex.utility.filter_paths", "paths=lang.kitopiaex.utility.paths",
        "pattern=lang.kitopiaex.utility.glob", "ignoreCase=lang.kitopiaex.utility.ignore_case",
        "return=lang.kitopiaex.utility.paths", Id = "path.filter")]
    public IReadOnlyList<string> FilterPaths(IReadOnlyList<string> paths, [SelfInput] string pattern = "*.txt",
        [SelfInput] bool ignoreCase = true, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var result = new List<string>();
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            if (FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase)) result.Add(path);
        }
        return result;
    }

    [ScenarioMethod("lang.kitopiaex.utility.filter_images", "paths=lang.kitopiaex.utility.paths",
        "return=lang.kitopiaex.utility.paths", Id = "path.filter-images")]
    public IReadOnlyList<string> FilterImages(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(paths);
        var result = new List<string>();
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(path) && ImageCompressor.IsSupported(path)) result.Add(path);
        }
        return result;
    }

    [ScenarioMethod("lang.kitopiaex.utility.move_many", "paths=lang.kitopiaex.utility.paths",
        "directory=lang.kitopiaex.utility.directory", "return=lang.kitopiaex.utility.moved_paths", Id = "path.move-many")]
    public IReadOnlyList<string> MoveMany(IReadOnlyList<string> paths, [SelfInput, Required] string directory = "",
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (paths.Count == 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.utility.files_required"), nameof(paths));

        var folder = Path.GetFullPath(directory);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seenSources = new HashSet<string>(comparer);
        var seenTargets = new HashSet<string>(comparer);
        var sources = new FileInfo[paths.Count];
        var targets = new string[sources.Length];
        for (var i = 0; i < sources.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var source = sources[i] = new FileInfo(paths[i]);
            if (!source.Exists)
                throw new FileNotFoundException(Lang.Format("lang.kitopiaex.batch_rename.missing", source.FullName), source.FullName);
            if (!seenSources.Add(source.FullName))
                throw new IOException($"{Lang.Get("lang.kitopiaex.utility.duplicate_source")} {source.FullName}");
            var target = targets[i] = Path.Combine(folder, source.Name);
            if (!seenTargets.Add(target) || Path.Exists(target))
                throw new IOException($"{Lang.Get("lang.kitopiaex.batch_rename.conflict")} {target}");
        }

        // FileInfo caches the metadata read during preflight. Avoid moving an obviously replaced file in either direction.
        static void MoveUnchanged(FileInfo original, string from, string to)
        {
            var current = new FileInfo(from);
            if (!current.Exists || current.Length != original.Length || current.LastWriteTimeUtc != original.LastWriteTimeUtc)
                throw new IOException(Lang.Get("lang.kitopiaex.utility.move_file_changed"));
            File.Move(from, to, overwrite: false);
        }

        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(folder);
        var moved = 0;
        try
        {
            while (moved < sources.Length)
            {
                ct.ThrowIfCancellationRequested();
                MoveUnchanged(sources[moved], sources[moved].FullName, targets[moved]);
                moved++;
            }
            ct.ThrowIfCancellationRequested();
            return targets;
        }
        catch (Exception failure)
        {
            var message = failure.Message;
            if (failure is not OperationCanceledException)
                message = $"{sources[moved].FullName} → {targets[moved]}: {message}";
            var unrestored = new List<string>();
            for (var i = moved - 1; i >= 0; i--)
            {
                var source = sources[i];
                var target = targets[i];
                try
                {
                    MoveUnchanged(source, target, source.FullName);
                }
                catch (Exception rollback)
                {
                    unrestored.Add(target);
                    message += $"{Environment.NewLine}{Lang.Get("lang.kitopiaex.utility.rollback_failed")} " +
                               $"{target} → {source.FullName}: {rollback.Message}";
                }
            }
            if (failure is OperationCanceledException && unrestored.Count == 0) throw;
            Exception error = failure is OperationCanceledException
                ? new OperationCanceledException(message, failure, ct)
                : new IOException(message, failure);
            error.Data["UnrestoredPaths"] = unrestored.ToArray();
            throw error;
        }
    }

    [ScenarioMethod("lang.kitopiaex.utility.move", "source=lang.kitopiaex.utility.source_path",
        "destination=lang.kitopiaex.utility.new_path", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.path", Id = "path.move-new")]
    public string Move([SelfInput, Required] string source = "", [SelfInput, Required] string destination = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var target = Path.GetFullPath(destination);
        if (Directory.Exists(source)) Directory.Move(source, target);
        else File.Move(source, target, overwrite: false);
        return target;
    }

    [ScenarioMethod("lang.kitopiaex.utility.rename", "source=lang.kitopiaex.utility.source_path",
        "name=lang.kitopiaex.utility.new_name", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.path", Id = "path.rename-new")]
    public string Rename([SelfInput, Required] string source = "", [SelfInput, Required] string name = "", CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.utility.name_only"), nameof(name));
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var parent = Path.GetDirectoryName(path) ?? throw new ArgumentException(nameof(source));
        return Move(path, Path.Combine(parent, name), ct);
    }
}

[ScenarioMethodCategory("lang.kitopiaex.utility.mouse")]
public sealed class MouseNodes(IEventSimulator? simulator = null)
{
    private readonly IEventSimulator _simulator = simulator ?? new EventSimulator();

    private static void Check(UioHookResult result)
    {
        if (result != UioHookResult.Success)
            throw new InvalidOperationException(Lang.Format("lang.kitopiaex.utility.mouse_failed", result));
    }

    [ScenarioMethod("lang.kitopiaex.utility.mouse_move", "x=lang.kitopiaex.opencv.x", "y=lang.kitopiaex.opencv.y",
        "relative=lang.kitopiaex.utility.relative", "ct=lang.kitopiaex.utility.cancellation", Id = "mouse.move")]
    public void Move([SelfInput] int x = 0, [SelfInput] int y = 0, [SelfInput] bool relative = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Check(relative ? _simulator.SimulateMouseMovementRelative(checked((short)x), checked((short)y))
            : _simulator.SimulateMouseMovement(checked((short)x), checked((short)y)));
    }

    [ScenarioMethod("lang.kitopiaex.utility.mouse_click", "button=lang.kitopiaex.utility.mouse_button",
        "ct=lang.kitopiaex.utility.cancellation", Id = "mouse.click")]
    public void Click([SelfInput] int button = 1, CancellationToken ct = default)
    {
        Press(button, ct);
        Release(button);
    }

    [ScenarioMethod("lang.kitopiaex.utility.mouse_press", "button=lang.kitopiaex.utility.mouse_button",
        "ct=lang.kitopiaex.utility.cancellation", Id = "mouse.press")]
    public void Press([SelfInput] int button = 1, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (button is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(button));
        Check(_simulator.SimulateMousePress((MouseButton)button));
    }

    [ScenarioMethod("lang.kitopiaex.utility.mouse_release", "button=lang.kitopiaex.utility.mouse_button",
        "ct=lang.kitopiaex.utility.cancellation", Id = "mouse.release")]
    public void Release([SelfInput] int button = 1, CancellationToken ct = default)
    {
        if (button is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(button));
        Check(_simulator.SimulateMouseRelease((MouseButton)button));
    }

    [ScenarioMethod("lang.kitopiaex.utility.mouse_drag", "x=lang.kitopiaex.opencv.x", "y=lang.kitopiaex.opencv.y",
        "endX=lang.kitopiaex.utility.end_x", "endY=lang.kitopiaex.utility.end_y", "duration=lang.kitopiaex.utility.drag_duration",
        "button=lang.kitopiaex.utility.mouse_button", "ct=lang.kitopiaex.utility.cancellation", Id = "mouse.drag")]
    public async Task Drag([SelfInput] int x = 0, [SelfInput] int y = 0, [SelfInput] int endX = 0, [SelfInput] int endY = 0,
        [SelfInput] int duration = 300, [SelfInput] int button = 1, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(duration);
        if (button is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(button));
        _ = checked((short)endX);
        _ = checked((short)endY);
        Move(x, y, ct: ct);
        Press(button, ct);
        try
        {
            var start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < duration)
            {
                await Task.Delay(Math.Min(16, duration), ct).ConfigureAwait(false);
                var fraction = Stopwatch.GetElapsedTime(start).TotalMilliseconds / duration;
                if (fraction >= 1) break;
                Move(x + (int)((endX - x) * fraction), y + (int)((endY - y) * fraction), ct: ct);
            }
            Move(endX, endY, ct: ct);
        }
        finally { Release(button); }
    }

    [ScenarioMethod("lang.kitopiaex.utility.mouse_scroll", "rotation=lang.kitopiaex.utility.rotation",
        "horizontal=lang.kitopiaex.utility.horizontal", "ct=lang.kitopiaex.utility.cancellation", Id = "mouse.scroll")]
    public void Scroll([SelfInput] int rotation = -120, [SelfInput] bool horizontal = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Check(_simulator.SimulateMouseWheel(checked((short)rotation),
            horizontal ? MouseWheelScrollDirection.Horizontal : MouseWheelScrollDirection.Vertical));
    }
}

[ScenarioMethodCategory("lang.kitopiaex.utility.text")]
public sealed class TextEncodingNodes
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    [ScenarioMethod("lang.kitopiaex.utility.encode_base64", "text=lang.kitopiaex.text",
        "return=lang.kitopiaex.text", Id = "text.base64-encode")]
    public string EncodeBase64([SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Convert.ToBase64String(Utf8.GetBytes(text));
    }

    [ScenarioMethod("lang.kitopiaex.utility.decode_base64", "text=lang.kitopiaex.text",
        "return=lang.kitopiaex.text", Id = "text.base64-decode")]
    public string DecodeBase64([SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Utf8.GetString(Convert.FromBase64String(text));
    }

    [ScenarioMethod("lang.kitopiaex.utility.encode_uri", "text=lang.kitopiaex.text",
        "return=lang.kitopiaex.text", Id = "text.uri-encode")]
    public string EncodeUriComponent([SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Uri.EscapeDataString(text);
    }

    [ScenarioMethod("lang.kitopiaex.utility.decode_uri", "text=lang.kitopiaex.text",
        "return=lang.kitopiaex.text", Id = "text.uri-decode")]
    public string DecodeUriComponent([SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Uri.UnescapeDataString(text);
    }

    [ScenarioMethod("lang.kitopiaex.utility.format_text", "format=lang.kitopiaex.utility.format",
        "first=lang.kitopiaex.utility.first", "second=lang.kitopiaex.utility.second",
        "return=lang.kitopiaex.text", Id = "text.format")]
    public string Format([SelfInput] string format = "{0} {1}", [SelfInput] string first = "",
        [SelfInput] string second = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return string.Format(CultureInfo.InvariantCulture, format, first, second);
    }
}

[ScenarioMethodCategory("lang.kitopiaex.utility.logic")]
public sealed class MathNodes
{
    [ScenarioMethod("lang.kitopiaex.utility.to_integer", "value=lang.kitopiaex.utility.value",
        "return=lang.kitopiaex.utility.result", Id = "math.to-integer")]
    public int ToInteger([SelfInput] double value = 0, CancellationToken ct = default) => checked((int)Round(value, 0, ct));

    [ScenarioMethod("lang.kitopiaex.utility.parse_integer", "text=lang.kitopiaex.text",
        "return=lang.kitopiaex.utility.result", Id = "math.parse-integer")]
    public int ParseInteger([SelfInput] string text = "0", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return int.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    [ScenarioMethod("lang.kitopiaex.utility.format_integer", "value=lang.kitopiaex.utility.value",
        "format=lang.kitopiaex.utility.format", "return=lang.kitopiaex.text", Id = "math.format-integer")]
    public string FormatInteger([SelfInput] int value = 0, [SelfInput] string format = "D", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return value.ToString(format, CultureInfo.InvariantCulture);
    }

    [ScenarioMethod("lang.kitopiaex.utility.random", "minimum=lang.kitopiaex.utility.minimum",
        "maximum=lang.kitopiaex.utility.exclusive_maximum", "return=lang.kitopiaex.utility.result", Id = "math.random-int")]
    public int RandomInteger([SelfInput] int minimum = 0, [SelfInput] int maximum = 100, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximum, minimum);
        return Random.Shared.Next(minimum, maximum);
    }

    [ScenarioMethod("lang.kitopiaex.utility.clamp", "value=lang.kitopiaex.utility.value",
        "minimum=lang.kitopiaex.utility.minimum", "maximum=lang.kitopiaex.utility.maximum",
        "return=lang.kitopiaex.utility.result", Id = "math.clamp")]
    public double Clamp([SelfInput] double value = 0, [SelfInput] double minimum = 0,
        [SelfInput] double maximum = 100, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Math.Clamp(value, minimum, maximum);
    }

    [ScenarioMethod("lang.kitopiaex.utility.round", "value=lang.kitopiaex.utility.value",
        "digits=lang.kitopiaex.utility.digits", "return=lang.kitopiaex.utility.result", Id = "math.round")]
    public double Round([SelfInput] double value = 0, [SelfInput] int digits = 0, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Math.Round(value, digits, MidpointRounding.AwayFromZero);
    }
}

[ScenarioMethodCategory("lang.kitopiaex.utility.wait_debug")]
public sealed class WaitDebugNodes
{
    [ScenarioMethod("lang.kitopiaex.utility.wait_path", "path=lang.kitopiaex.utility.path",
        "timeout=lang.kitopiaex.utility.timeout", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.result", Id = "wait.path")]
    public async Task<bool> WaitForPath([SelfInput, Required] string path = "", [SelfInput] int timeout = 5000, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegative(timeout);
        var timer = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (Path.Exists(path)) return true;
            var remaining = timeout - timer.ElapsedMilliseconds;
            if (remaining <= 0) return false;
            await Task.Delay((int)Math.Min(remaining, 100), ct).ConfigureAwait(false);
        }
    }

    [ScenarioMethod("lang.kitopiaex.utility.debug_text", "text=lang.kitopiaex.text",
        "return=lang.kitopiaex.text", Id = "debug.log-text")]
    public string LogText([SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Host.Require(Kitopia.Logger).Information("[Scenario] {Text}", text);
        return text;
    }
}
