using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.utility.files")]
public sealed class FileLifecycleNodes
{
    private const int MaxEntries = 4096;
    private const long MaxBytes = 512L * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    [ScenarioMethod("lang.kitopiaex.utility.delete_permanently", "path=lang.kitopiaex.utility.source",
        "confirm=lang.kitopiaex.utility.confirm_permanent", "ct=lang.kitopiaex.utility.cancellation", Id = "file.delete-permanently")]
    public void DeletePermanently([SelfInput, Required] string path = "", [SelfInput] bool confirm = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!confirm) throw new InvalidOperationException(Lang.Get("lang.kitopiaex.utility.confirm_required"));
        var file = ExistingFile(path, ct);
        ct.ThrowIfCancellationRequested();
        file.Delete();
    }

    [ScenarioMethod("lang.kitopiaex.utility.overwrite_text", "path=lang.kitopiaex.utility.path", "text=lang.kitopiaex.text",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.saved_path", Id = "file.overwrite-text")]
    public async Task<string> OverwriteText([SelfInput, Required] string path = "", [SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var target = CheckedPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, Path.GetRandomFileName());
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
        try
        {
            await using (output)
            await using (var writer = new StreamWriter(output, Utf8, 4096, leaveOpen: true))
                await writer.WriteAsync(text.AsMemory(), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
            return target;
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    [ScenarioMethod("lang.kitopiaex.utility.append_text", "path=lang.kitopiaex.utility.path", "text=lang.kitopiaex.text",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.saved_path", Id = "file.append-text")]
    public async Task<string> AppendText([SelfInput, Required] string path = "", [SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var target = CheckedPath(path);
        var exists = File.Exists(target);
        var output = new FileStream(target, exists ? FileMode.Open : FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
        try
        {
            await using (output)
            {
                var length = output.Seek(0, SeekOrigin.End);
                try
                {
                    await using (var writer = new StreamWriter(output, Utf8, 4096, leaveOpen: true))
                        await writer.WriteAsync(text.AsMemory(), ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }
                catch
                {
                    if (exists) output.SetLength(length);
                    throw;
                }
            }
            return target;
        }
        catch
        {
            if (!exists) File.Delete(target);
            throw;
        }
    }

    [ScenarioMethod("lang.kitopiaex.utility.file_size", "path=lang.kitopiaex.utility.source",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.bytes", Id = "file.size")]
    public double FileSize([SelfInput, Required] string path = "", CancellationToken ct = default) => ExistingFile(path, ct).Length;

    [ScenarioMethod("lang.kitopiaex.utility.modified_time", "path=lang.kitopiaex.utility.source",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.date", Id = "file.modified-time")]
    public string ModifiedTime([SelfInput, Required] string path = "", CancellationToken ct = default) =>
        ExistingFile(path, ct).LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture);

    [ScenarioMethod("lang.kitopiaex.utility.sha256", "path=lang.kitopiaex.utility.source",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.sha256_hex", Id = "file.sha256")]
    public async Task<string> Sha256([SelfInput, Required] string path = "", CancellationToken ct = default)
    {
        await using var stream = ExistingFile(path, ct).OpenRead();
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    [ScenarioMethod("lang.kitopiaex.utility.zip_create", "paths=lang.kitopiaex.utility.paths",
        "destination=lang.kitopiaex.utility.destination", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.saved_path", Id = "zip.create")]
    public async Task<string> CreateZip(IReadOnlyList<string> paths, [SelfInput, Required] string destination = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.utility.files_required"), nameof(paths));
        if (paths.Count > MaxEntries) throw new InvalidDataException(Lang.Get("lang.kitopiaex.utility.zip_limit"));
        var target = CheckedPath(destination, requireNew: true);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, Path.GetRandomFileName());
        var archive = ZipFile.Open(temporary, ZipArchiveMode.Create);
        try
        {
            await using (archive)
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var remaining = MaxBytes;
                var buffer = new byte[64 * 1024];
                foreach (var path in paths)
                {
                    var file = ExistingFile(path, ct);
                    if (!SafeName(file.Name) || !names.Add(file.Name))
                        throw new InvalidDataException(Lang.Get("lang.kitopiaex.utility.zip_unsafe"));
                    await using var input = file.OpenRead();
                    var length = input.Length;
                    if (length > remaining) throw new InvalidDataException(Lang.Get("lang.kitopiaex.utility.zip_limit"));
                    remaining -= length;
                    await using var output = await archive.CreateEntry(file.Name).OpenAsync(ct).ConfigureAwait(false);
                    await CopyExactAsync(input, output, length, buffer, ct).ConfigureAwait(false);
                }
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: false);
            return target;
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    [ScenarioMethod("lang.kitopiaex.utility.zip_extract", "path=lang.kitopiaex.utility.source",
        "directory=lang.kitopiaex.utility.new_directory", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.paths", Id = "zip.extract")]
    public async Task<IReadOnlyList<string>> ExtractZip([SelfInput, Required] string path = "", [SelfInput, Required] string directory = "",
        CancellationToken ct = default)
    {
        var source = ExistingFile(path, ct);
        var target = CheckedPath(Path.TrimEndingDirectorySeparator(directory), requireNew: true);
        await using var archive = await ZipFile.OpenReadAsync(source.FullName, ct).ConfigureAwait(false);
        if (archive.Entries.Count > MaxEntries) throw new InvalidDataException(Lang.Get("lang.kitopiaex.utility.zip_limit"));

        // Stage beside the destination: never merge into an existing tree or remove it on rollback.
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, Path.GetRandomFileName());
        if (Path.Exists(temporary)) throw new IOException(Lang.Get("lang.kitopiaex.batch_rename.conflict"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(temporary);
        else Directory.CreateDirectory(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var files = new List<string>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var remaining = MaxBytes;
            var buffer = new byte[64 * 1024];
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var name = entry.FullName.Replace('\\', '/');
                var folder = name.EndsWith('/');
                var relative = folder ? name[..^1] : name;
                var kind = (entry.ExternalAttributes >> 16) & 0xF000;
                if (relative.Length > 1024 || relative.Count(c => c == '/') >= 32 ||
                    !relative.Split('/').All(SafeName) || !names.Add(relative) ||
                    (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                    kind is not (0 or 0x4000 or 0x8000) || (folder && entry.Length != 0))
                    throw new InvalidDataException(Lang.Get("lang.kitopiaex.utility.zip_unsafe"));
                if (entry.Length < 0 || entry.Length > remaining)
                    throw new InvalidDataException(Lang.Get("lang.kitopiaex.utility.zip_limit"));
                remaining -= entry.Length;
                var output = Path.GetFullPath(relative, temporary);
                if (!output.StartsWith(temporary + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    throw new InvalidDataException(Lang.Get("lang.kitopiaex.utility.zip_unsafe"));
                Directory.CreateDirectory(folder ? output : Path.GetDirectoryName(output)!);
                if (folder) continue;
                await using var input = await entry.OpenAsync(ct).ConfigureAwait(false);
                await using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
                await CopyExactAsync(input, stream, entry.Length, buffer, ct).ConfigureAwait(false);
                files.Add(Path.GetFullPath(relative, target));
            }
            ct.ThrowIfCancellationRequested();
            Directory.Move(temporary, target);
            return files;
        }
        catch
        {
            Directory.Delete(temporary, recursive: true);
            throw;
        }
    }

    // Neither a changing input file nor a ZIP size declaration can increase the output budget.
    private static async Task CopyExactAsync(Stream input, Stream output, long remaining, byte[] buffer, CancellationToken ct)
    {
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            if (read > remaining) throw new InvalidDataException(Lang.Get("lang.kitopiaex.utility.zip_length"));
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            remaining -= read;
        }
        if (remaining != 0) throw new InvalidDataException(Lang.Get("lang.kitopiaex.utility.zip_length"));
    }

    private static FileInfo ExistingFile(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var file = new FileInfo(CheckedPath(path));
        if (!file.Exists) throw new FileNotFoundException(Lang.Get("lang.kitopiaex.utility.path_unavailable"), file.FullName);
        return file;
    }

    private static string CheckedPath(string path, bool requireNew = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (requireNew && Path.Exists(full)) throw new IOException(Lang.Get("lang.kitopiaex.batch_rename.conflict"));
        for (var parent = Path.GetDirectoryName(full); parent != null; parent = Path.GetDirectoryName(parent))
            if (Path.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new IOException(Lang.Get("lang.kitopiaex.utility.link_unsupported"));
        if (Path.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            throw new IOException(Lang.Get("lang.kitopiaex.utility.link_unsupported"));
        return full;
    }

    private static bool SafeName(string name) =>
        name.Length is > 0 and <= 255 && !name.EndsWith('.') && !name.EndsWith(' ') &&
        !name.Any(char.IsControl) && !name.AsSpan().ContainsAny("<>:\"/\\|?*") &&
        !Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9\u00B9\u00B2\u00B3]) *(?:\.|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
