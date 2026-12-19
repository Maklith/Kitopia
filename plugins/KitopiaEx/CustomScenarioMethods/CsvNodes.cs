using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.utility.files")]
public sealed class CsvNodes
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    [ScenarioMethod("lang.kitopiaex.files.read_csv", "path=lang.kitopiaex.utility.source",
        "return=lang.kitopiaex.files.csv_rows", Id = "file.read-csv")]
    public static async Task<IReadOnlyList<string>> ReadCsv([SelfInput, Required] string path = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var reader = new StreamReader(FileUtilityNodes.CheckedPath(path), Utf8);
        var rows = new List<string>();
        var row = new List<string>();
        var field = new StringBuilder();
        var buffer = new char[4096];
        var quoted = false;
        var afterQuote = false;
        var skipLf = false;
        while (await reader.ReadAsync(buffer, ct).ConfigureAwait(false) is var count && count > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < count; i++)
            {
                var c = buffer[i];
                if (skipLf)
                {
                    skipLf = false;
                    if (c == '\n') continue;
                }
                if (quoted)
                {
                    if (c == '"') { quoted = false; afterQuote = true; }
                    else field.Append(c);
                    continue;
                }
                if (c == '"')
                {
                    // Adjacent quotes in a quoted field escape a literal quote, even across buffer reads.
                    if (afterQuote) field.Append('"');
                    else if (field.Length != 0) throw new InvalidDataException(Lang.Get("lang.kitopiaex.files.bad_csv"));
                    quoted = true;
                    afterQuote = false;
                }
                else if (c is ',' or '\r' or '\n')
                {
                    FinishField(c != ',');
                    skipLf = c == '\r';
                }
                else if (afterQuote) throw new InvalidDataException(Lang.Get("lang.kitopiaex.files.bad_csv"));
                else field.Append(c);
            }
        }
        if (quoted) throw new InvalidDataException(Lang.Get("lang.kitopiaex.files.bad_csv"));
        if (row.Count > 0 || field.Length > 0 || afterQuote) FinishField(true);
        return rows;

        void FinishField(bool endOfRow)
        {
            row.Add(field.ToString());
            field.Clear();
            afterQuote = false;
            if (!endOfRow) return;
            rows.Add(JsonSerializer.Serialize(row));
            row.Clear();
        }
    }

    [ScenarioMethod("lang.kitopiaex.files.write_csv", "rows=lang.kitopiaex.files.csv_rows",
        "destination=lang.kitopiaex.utility.destination", "return=lang.kitopiaex.saved_path", Id = "file.write-csv")]
    public static async Task<string> WriteCsv(IReadOnlyList<string> rows, [SelfInput, Required] string destination = "",
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rows);
        var target = FileUtilityNodes.CheckedPath(destination);
        if (Path.Exists(target)) throw new IOException(Lang.Get("lang.kitopiaex.batch_rename.conflict"));
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, Path.GetRandomFileName());
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
        try
        {
            await using (output)
            await using (var writer = new StreamWriter(output, Utf8, 4096, leaveOpen: true))
            {
                foreach (var row in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    var fields = JsonSerializer.Deserialize<string[]>(row);
                    if (fields is not { Length: > 0 }) throw new InvalidDataException(Lang.Get("lang.kitopiaex.files.bad_row"));
                    for (var i = 0; i < fields.Length; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var text = fields[i] ?? throw new InvalidDataException(Lang.Get("lang.kitopiaex.files.bad_row"));
                        if (i > 0) await writer.WriteAsync(",".AsMemory(), ct).ConfigureAwait(false);
                        if (text.Length == 0 || text.AsSpan().ContainsAny(",\"\r\n"))
                            text = "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
                        await writer.WriteAsync(text.AsMemory(), ct).ConfigureAwait(false);
                    }
                    await writer.WriteAsync("\r\n".AsMemory(), ct).ConfigureAwait(false);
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
}
