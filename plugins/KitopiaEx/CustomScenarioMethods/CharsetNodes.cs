using System;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.utility.text")]
public sealed class CharsetNodes
{
    private static Encoding Resolve(string encoding) => encoding.Trim().ToUpperInvariant() switch
    {
        "UTF-8" or "UTF8" => new UTF8Encoding(true, true),
        "UTF-16" or "UTF-16LE" or "UTF16" or "UTF16LE" => new UnicodeEncoding(false, true, true),
        "UTF-16BE" or "UTF16BE" => new UnicodeEncoding(true, true, true),
        "ASCII" => Encoding.GetEncoding(20127, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
        // Request the code page directly. Registering a provider would change encoding lookup for the entire host.
        "GBK" or "CP936" or "936" => CodePagesEncodingProvider.Instance.GetEncoding(936,
            EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback) ?? throw new NotSupportedException(encoding),
        _ => throw new ArgumentException(Lang.Get("lang.kitopiaex.utility.charset_invalid"), nameof(encoding))
    };

    [ScenarioMethod("lang.kitopiaex.utility.encode_hex", "text=lang.kitopiaex.text",
        "encoding=lang.kitopiaex.utility.charset", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.hex_text", Id = "text.hex-encode")]
    public static string EncodeHex([SelfInput] string text = "", [SelfInput] string encoding = "UTF-8",
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Convert.ToHexString(Resolve(encoding).GetBytes(text));
    }

    [ScenarioMethod("lang.kitopiaex.utility.decode_hex", "hex=lang.kitopiaex.utility.hex_text",
        "encoding=lang.kitopiaex.utility.charset", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.text", Id = "text.hex-decode")]
    public static string DecodeHex([SelfInput] string hex = "", [SelfInput] string encoding = "UTF-8",
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Resolve(encoding).GetString(Convert.FromHexString(hex));
    }

    [ScenarioMethod("lang.kitopiaex.utility.read_encoded", "path=lang.kitopiaex.utility.source",
        "encoding=lang.kitopiaex.utility.charset", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.text", Id = "file.read-encoded-text")]
    public static async Task<string> ReadEncodedText([SelfInput, Required] string path = "",
        [SelfInput] string encoding = "GBK", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // Strip only the selected encoding's preamble; automatic detection would override the strict decoder.
        using var reader = new StreamReader(path, Resolve(encoding), detectEncodingFromByteOrderMarks: false);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    [ScenarioMethod("lang.kitopiaex.utility.create_encoded", "path=lang.kitopiaex.utility.destination",
        "text=lang.kitopiaex.text", "encoding=lang.kitopiaex.utility.charset", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.saved_path", Id = "file.create-encoded-text")]
    public static async Task<string> CreateEncodedText([SelfInput, Required] string path = "", [SelfInput] string text = "",
        [SelfInput] string encoding = "GBK", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var destination = Path.GetFullPath(path);
        var bytes = Resolve(encoding).GetBytes(text);
        ct.ThrowIfCancellationRequested();
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
        try
        {
            await using (output)
                await output.WriteAsync(bytes, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: false);
            return destination;
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
