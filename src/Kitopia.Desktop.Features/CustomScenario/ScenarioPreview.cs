using OpenCvSharp;
using PluginCore;

namespace Kitopia.Desktop.Features.CustomScenario;

public sealed record ScenarioPreview(string Summary, byte[]? Thumbnail = null)
{
    internal static ScenarioPreview? Create(object? value)
    {
        if (value is null) return null;
        try
        {
            if (value is ScreenCaptureResult capture) value = capture.Source;
            if (value is null) return null;
            if (value is Mat image)
            {
                if (image.IsDisposed || image.Empty()) return null;
                var scale = Math.Min(1d, 256d / Math.Max(image.Width, image.Height));
                var size = new Size(Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale)));
                using var small = new Mat();
                if (scale < 1) Cv2.Resize(image, small, size, 0, 0, InterpolationFlags.Linear);
                var pixels = scale < 1 ? small : image;
                var format = image.Channels() switch { 1 => "Gray", 3 => "BGR", 4 => "BGRA", _ => "" };
                Cv2.ImEncode(".png", pixels, out var bytes);
                return new($"{image.Width} × {image.Height} · {format} {image.Type()}", bytes);
            }
            var summary = value switch
            {
                string text => FormatText(text),
                IReadOnlyList<string> items => $"[{items.Count}]\n" + string.Join("\n", items.Take(6).Select(FormatText)),
                _ when CustomScenarioGlobe.ToolTipConverters.TryGetValue(value.GetType(), out var converter) => converter(value),
                _ => value.ToString() ?? ""
            };
            return new(summary.Length <= 500 ? summary : summary[..500] + "…");
        }
        catch (Exception ex)
        {
            // A preview failure must never change the outcome of a scenario.
            Serilog.Log.Debug(ex, "Scenario preview unavailable");
            return null;
        }
    }

    private static string FormatText(string text)
    {
        if (text.Length > 500) return text[..500] + "…";
        if (Path.IsPathFullyQualified(text) && !text.StartsWith(@"\") && !text.StartsWith("//") && File.Exists(text))
            return $"{text} · {new FileInfo(text).Length:N0} B";
        return text;
    }
}
