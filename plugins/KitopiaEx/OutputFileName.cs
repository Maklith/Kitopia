using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using PluginCore.Localization;

namespace KitopiaEx;

internal static class OutputFileName
{
    private const string Placeholder = @"\{(?:name|width|height|index(?::0{1,10})?|date(?::[yMdHhms_. -]{2,40})?)\}";

    public static void ValidateImageTemplate(string format)
    {
        if (string.IsNullOrWhiteSpace(format) || format.Length > 512)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.compression.invalid_format"));
        // A source like .png can expand {name} to an empty string. Check dynamic names after expansion.
        var literal = Regex.Replace(format, Placeholder, "");
        if (literal.Contains("{") || literal.Contains("}"))
            throw new ArgumentException(Lang.Get("lang.kitopiaex.compression.invalid_format"));
        if (literal == format)
            Validate(literal, ".png"); // Shortest supported extension length, including the dot.
        else if (literal.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.batch_rename.invalid_name"));
    }

    public static string FormatImage(string format, string source, int index, int width, int height, string extension)
    {
        if (string.IsNullOrWhiteSpace(format) || format.Length > 512)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.compression.invalid_format"));
        var now = DateTime.Now;
        // Expand once: braces in the original filename are literal, not another template.
        var name = Regex.Replace(format, Placeholder + "|[{}]",
            match => match.Value switch
            {
                "{name}" => Path.GetFileNameWithoutExtension(source),
                "{width}" => width.ToString(CultureInfo.InvariantCulture),
                "{height}" => height.ToString(CultureInfo.InvariantCulture),
                "{index}" => index.ToString(CultureInfo.InvariantCulture),
                "{date}" => now.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                var token when token.StartsWith("{index:", StringComparison.Ordinal) =>
                    index.ToString(token[7..^1], CultureInfo.InvariantCulture),
                var token when token.StartsWith("{date:", StringComparison.Ordinal) =>
                    now.ToString(token[6..^1], CultureInfo.InvariantCulture),
                _ => throw new ArgumentException(Lang.Get("lang.kitopiaex.compression.invalid_format"))
            });
        Validate(name, extension);
        return name;
    }

    public static void Validate(string name, string extension)
    {
        var fileName = name + extension;
        var stem = fileName.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(name) || fileName.Length > 255 ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || fileName is "." or ".." ||
            fileName.EndsWith(' ') || fileName.EndsWith('.') ||
            OperatingSystem.IsWindows() && (stem is "CON" or "PRN" or "AUX" or "NUL" ||
                stem.Length == 4 && stem[3] is (>= '1' and <= '9' or '¹' or '²' or '³') &&
                (stem.StartsWith("COM") || stem.StartsWith("LPT"))))
            throw new ArgumentException(Lang.Get("lang.kitopiaex.batch_rename.invalid_name"));
    }
}
