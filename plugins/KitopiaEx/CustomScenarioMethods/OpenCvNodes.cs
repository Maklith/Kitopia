using System;
using System.ComponentModel.DataAnnotations;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;
using Rect = OpenCvSharp.Rect;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.opencv")]
public sealed class OpenCvNodes
{
    private const string Input = "image=lang.kitopiaex.image_data";
    private const string Output = "return=lang.kitopiaex.opencv.output";
    private const string Kernel = "kernelSize=lang.kitopiaex.opencv.kernel";
    private const string ThresholdLabel = "threshold=lang.kitopiaex.opencv.level";
    private const string X = "x=lang.kitopiaex.opencv.x";
    private const string Y = "y=lang.kitopiaex.opencv.y";
    private const string Width = "width=lang.kitopiaex.opencv.width";
    private const string Height = "height=lang.kitopiaex.opencv.height";
    private const int MaxSide = 16384;
    private const int MaxPixels = 16 * 1024 * 1024;

    internal static void CheckSize(int width, int height)
    {
        if (width is <= 0 or > MaxSide || height is <= 0 or > MaxSide || (long)width * height > MaxPixels)
            throw new ArgumentOutOfRangeException(width is <= 0 or > MaxSide ? nameof(width) : nameof(height),
                Lang.Get("lang.kitopiaex.opencv.size_limit"));
    }

    internal static void CheckRange(double value, double min, double max,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? name = null)
    {
        if (!double.IsFinite(value) || value < min || value > max)
            throw new ArgumentOutOfRangeException(name, value, Lang.Format("lang.kitopiaex.opencv.range", min, max));
    }

    private static Size KernelSize(int kernelSize)
    {
        if (kernelSize is < 3 or > 31 || kernelSize % 2 == 0)
            throw new ArgumentOutOfRangeException(nameof(kernelSize), Lang.Get("lang.kitopiaex.opencv.odd_kernel"));
        return new Size(kernelSize, kernelSize);
    }

    private static Rect Region(Mat source, int x, int y, int width, int height)
    {
        CheckRange(x, 0, source.Width - 1);
        CheckRange(y, 0, source.Height - 1);
        CheckRange(width, 1, source.Width - x);
        CheckRange(height, 1, source.Height - y);
        return new Rect(x, y, width, height);
    }

    // Borrowed from the upstream node; never mutate or dispose it.
    internal static Mat GetImageSource(ScreenCaptureResult image, CancellationToken ct, Size? required)
    {
        ct.ThrowIfCancellationRequested();
        var source = image.Source;
        if (source is null || source.IsDisposed || source.Empty())
            throw new ArgumentException(Lang.Get("lang.kitopiaex.no_image_data"), nameof(image));
        CheckSize(source.Width, source.Height);
        if (required.HasValue && source.Size() != required.Value)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.opencv.size_mismatch"), nameof(image));
        if (source.Type() != MatType.CV_8UC4 && source.Type() != MatType.CV_8UC1 && source.Type() != MatType.CV_8UC3)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.opencv.pixel_format"), nameof(image));
        return source;
    }

    internal static Mat Bgra(ScreenCaptureResult image, CancellationToken ct, Size? required = null) =>
        ToBgr(GetImageSource(image, ct, required), withAlpha: true);

    private static Mat ToBgr(Mat source, bool withAlpha = false)
    {
        var channels = source.Channels();
        if (channels == (withAlpha ? 4 : 3))
            return source.SubMat(new Rect(0, 0, source.Width, source.Height));
        var result = new Mat();
        try
        {
            var conversion = withAlpha
                ? channels == 1 ? ColorConversionCodes.GRAY2BGRA : ColorConversionCodes.BGR2BGRA
                : channels == 1 ? ColorConversionCodes.GRAY2BGR : ColorConversionCodes.BGRA2BGR;
            Cv2.CvtColor(source, result, conversion);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    internal static ScreenCaptureResult Transform(ScreenCaptureResult image, CancellationToken ct,
        Action<Mat, Mat> operation, bool preserveAlpha = false)
    {
        using var source = Bgra(image, ct);
        var result = new Mat();
        try
        {
            operation(source, result);
            if (preserveAlpha) Cv2.MixChannels([source], [result], [3, 3]);
            ct.ThrowIfCancellationRequested();
            return new ScreenCaptureResult { Source = result, Info = image.Info };
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    [ScenarioMethod("lang.kitopiaex.opencv.read", "path=lang.kitopiaex.opencv.path", Output, Id = "opencv.read")]
    public ScreenCaptureResult ReadFile([SelfInput, Required] string path = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var file = File.OpenRead(Path.GetFullPath(path));
        var length = file.Length;
        if (length is <= 0 or > 64 * 1024 * 1024)
            throw new InvalidDataException(Lang.Get("lang.kitopiaex.opencv.file_limit"));
        var bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        ct.ThrowIfCancellationRequested();
        CheckHeader(bytes);
        using var decoded = Cv2.ImDecode(bytes, ImreadModes.Unchanged);
        if (decoded.Empty()) throw new InvalidDataException(Lang.Get("lang.kitopiaex.opencv.invalid_file"));
        CheckSize(decoded.Width, decoded.Height);
        if (decoded.Type() == MatType.CV_16UC1 || decoded.Type() == MatType.CV_16UC3 || decoded.Type() == MatType.CV_16UC4)
            decoded.ConvertTo(decoded, MatType.CV_8U, 1.0 / 257);
        return new ScreenCaptureResult { Source = Bgra(new ScreenCaptureResult { Source = decoded }, ct), Info = new ScreenCaptureInfo() };
    }

    // Bound decoded pixels before ImDecode allocates them; compressed byte count alone is insufficient.
    private static void CheckHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
            data.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            CheckSize(BinaryPrimitives.ReadInt32BigEndian(data[16..]), BinaryPrimitives.ReadInt32BigEndian(data[20..]));
            return;
        }
        if (data.Length >= 26 && data.StartsWith("BM"u8) && BinaryPrimitives.ReadInt32LittleEndian(data[14..]) >= 40)
        {
            var height = BinaryPrimitives.ReadInt32LittleEndian(data[22..]);
            CheckSize(BinaryPrimitives.ReadInt32LittleEndian(data[18..]), height < 0 ? -height : height);
            return;
        }
        if (data.Length >= 2 && data[0] == 0xff && data[1] == 0xd8)
        {
            data = data[2..];
            while (data.Length >= 4 && data[0] == 0xff)
            {
                if (data[1] == 0xff) { data = data[1..]; continue; }
                var length = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
                if (length < 2 || data.Length < length + 2 || data[1] is 0xda or 0xd9) break;
                if (data[1] is >= 0xc0 and <= 0xc3 && length >= 8)
                {
                    CheckSize(BinaryPrimitives.ReadUInt16BigEndian(data[7..]), BinaryPrimitives.ReadUInt16BigEndian(data[5..]));
                    return;
                }
                data = data[(length + 2)..];
            }
        }
        throw new InvalidDataException(Lang.Get("lang.kitopiaex.opencv.invalid_file"));
    }

    [ScenarioMethod("lang.kitopiaex.opencv.resize", Input, Width, Height, Output, Id = "opencv.resize")]
    public ScreenCaptureResult Resize(ScreenCaptureResult image, [SelfInput] int width = 1280,
        [SelfInput] int height = 0, CancellationToken ct = default) => Transform(image, ct, (source, result) =>
    {
        CheckRange(width, 0, MaxSide);
        CheckRange(height, 0, MaxSide);
        if (width == 0 && height == 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (width == 0) width = Math.Max(1, (int)Math.Round((double)height * source.Width / source.Height));
        if (height == 0) height = Math.Max(1, (int)Math.Round((double)width * source.Height / source.Width));
        CheckSize(width, height);
        Cv2.Resize(source, result, new Size(width, height), 0, 0,
            width < source.Width && height < source.Height ? InterpolationFlags.Area : InterpolationFlags.Linear);
    });

    [ScenarioMethod("lang.kitopiaex.opencv.crop", Input, X, Y, Width, Height, Output, Id = "opencv.crop")]
    public ScreenCaptureResult Crop(ScreenCaptureResult image, [SelfInput] int x = 0, [SelfInput] int y = 0,
        [SelfInput] int width = 100, [SelfInput] int height = 100, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) =>
        {
            using var selection = source.SubMat(Region(source, x, y, width, height));
            selection.CopyTo(result);
        });

    [ScenarioMethod("lang.kitopiaex.opencv.rotate", Input, "degrees=lang.kitopiaex.opencv.degrees", Output, Id = "opencv.rotate")]
    public ScreenCaptureResult Rotate(ScreenCaptureResult image, [SelfInput] double degrees = 90,
        CancellationToken ct = default) => Transform(image, ct, (source, result) =>
    {
        CheckRange(degrees, -360, 360);
        switch ((degrees + 360) % 360)
        {
            case 0: source.CopyTo(result); break;
            case 90: Cv2.Rotate(source, result, RotateFlags.Rotate90Clockwise); break;
            case 180: Cv2.Rotate(source, result, RotateFlags.Rotate180); break;
            case 270: Cv2.Rotate(source, result, RotateFlags.Rotate90Counterclockwise); break;
            default:
            {
                var center = new Point2f((source.Width - 1) / 2f, (source.Height - 1) / 2f);
                using var matrix = Cv2.GetRotationMatrix2D(center, -degrees, 1);
                var cos = Math.Abs(matrix.At<double>(0, 0));
                var sin = Math.Abs(matrix.At<double>(0, 1));
                var width = (int)Math.Ceiling(source.Width * cos + source.Height * sin);
                var height = (int)Math.Ceiling(source.Width * sin + source.Height * cos);
                CheckSize(width, height);
                matrix.Set(0, 2, matrix.At<double>(0, 2) + (width - source.Width) / 2.0);
                matrix.Set(1, 2, matrix.At<double>(1, 2) + (height - source.Height) / 2.0);
                Cv2.WarpAffine(source, result, matrix, new Size(width, height));
                break;
            }
        }
    });

    [ScenarioMethod("lang.kitopiaex.opencv.flip", Input, "horizontal=lang.kitopiaex.opencv.horizontal", Output, Id = "opencv.flip")]
    public ScreenCaptureResult Flip(ScreenCaptureResult image, [SelfInput] bool horizontal = true, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) => Cv2.Flip(source, result, horizontal ? FlipMode.Y : FlipMode.X));

    private static ScreenCaptureResult GrayFilter(ScreenCaptureResult image, CancellationToken ct, Action<Mat>? filter = null) =>
        Transform(image, ct, (source, result) =>
        {
            using var gray = new Mat();
            Cv2.CvtColor(source, gray, ColorConversionCodes.BGRA2GRAY);
            filter?.Invoke(gray);
            Cv2.CvtColor(gray, result, ColorConversionCodes.GRAY2BGRA);
        }, preserveAlpha: true);

    [ScenarioMethod("lang.kitopiaex.opencv.grayscale", Input, Output, Id = "opencv.grayscale")]
    public ScreenCaptureResult Grayscale(ScreenCaptureResult image, CancellationToken ct = default) => GrayFilter(image, ct);

    [ScenarioMethod("lang.kitopiaex.opencv.threshold", Input, ThresholdLabel, "inverse=lang.kitopiaex.opencv.inverse",
        "automatic=lang.kitopiaex.opencv.otsu", Output, Id = "opencv.threshold")]
    public ScreenCaptureResult Threshold(ScreenCaptureResult image, [SelfInput] int threshold = 127,
        [SelfInput] bool inverse = false, [SelfInput] bool automatic = false, CancellationToken ct = default) =>
        GrayFilter(image, ct, gray =>
        {
            CheckRange(threshold, 0, 255);
            var mode = inverse ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary;
            Cv2.Threshold(gray, gray, threshold, 255, automatic ? mode | ThresholdTypes.Otsu : mode);
        });

    [ScenarioMethod("lang.kitopiaex.opencv.adaptive", Input, Kernel, "offset=lang.kitopiaex.opencv.offset", Output, Id = "opencv.adaptive")]
    public ScreenCaptureResult AdaptiveThreshold(ScreenCaptureResult image, [SelfInput] int kernelSize = 11,
        [SelfInput] double offset = 2, CancellationToken ct = default) => GrayFilter(image, ct, gray =>
    {
        CheckRange(offset, -255, 255);
        Cv2.AdaptiveThreshold(gray, gray, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.Binary,
            KernelSize(kernelSize).Width, offset);
    });

    [ScenarioMethod("lang.kitopiaex.opencv.equalize", Input, Output, Id = "opencv.equalize")]
    public ScreenCaptureResult EqualizeHistogram(ScreenCaptureResult image, CancellationToken ct = default) =>
        GrayFilter(image, ct, gray => Cv2.EqualizeHist(gray, gray));

    [ScenarioMethod("lang.kitopiaex.opencv.canny", Input, "low=lang.kitopiaex.opencv.low", "high=lang.kitopiaex.opencv.high",
        Output, Id = "opencv.canny")]
    public ScreenCaptureResult Canny(ScreenCaptureResult image, [SelfInput] double low = 50,
        [SelfInput] double high = 150, CancellationToken ct = default) => GrayFilter(image, ct, gray =>
    {
        CheckRange(low, 0, 2040);
        CheckRange(high, low, 2040);
        Cv2.Canny(gray, gray, low, high);
    });

    [ScenarioMethod("lang.kitopiaex.opencv.sobel", Input, Output, Id = "opencv.sobel")]
    public ScreenCaptureResult Sobel(ScreenCaptureResult image, CancellationToken ct = default) => GrayFilter(image, ct, gray =>
    {
        using var gradient = new Mat();
        using var horizontal = new Mat();
        Cv2.Sobel(gray, gradient, MatType.CV_16S, 1, 0);
        Cv2.ConvertScaleAbs(gradient, horizontal);
        Cv2.Sobel(gray, gradient, MatType.CV_16S, 0, 1);
        Cv2.ConvertScaleAbs(gradient, gray);
        Cv2.AddWeighted(horizontal, 0.5, gray, 0.5, 0, gray);
    });

    [ScenarioMethod("lang.kitopiaex.opencv.gaussian", Input, Kernel, Output, Id = "opencv.gaussian")]
    public ScreenCaptureResult GaussianBlur(ScreenCaptureResult image, [SelfInput] int kernelSize = 5, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) => Cv2.GaussianBlur(source, result, KernelSize(kernelSize), 0), preserveAlpha: true);

    [ScenarioMethod("lang.kitopiaex.opencv.median", Input, Kernel, Output, Id = "opencv.median")]
    public ScreenCaptureResult MedianBlur(ScreenCaptureResult image, [SelfInput] int kernelSize = 3, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) => Cv2.MedianBlur(source, result, KernelSize(kernelSize).Width), preserveAlpha: true);

    [ScenarioMethod("lang.kitopiaex.opencv.sharpen", Input, "amount=lang.kitopiaex.opencv.amount", Output, Id = "opencv.sharpen")]
    public ScreenCaptureResult Sharpen(ScreenCaptureResult image, [SelfInput] double amount = 1, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) =>
        {
            CheckRange(amount, 0, 5);
            Cv2.GaussianBlur(source, result, new Size(5, 5), 0);
            Cv2.AddWeighted(source, 1 + amount, result, -amount, 0, result);
        }, preserveAlpha: true);

    [ScenarioMethod("lang.kitopiaex.opencv.morphology", Input, "operation=lang.kitopiaex.opencv.operation", Kernel,
        "iterations=lang.kitopiaex.opencv.iterations", Output, Id = "opencv.morphology")]
    public ScreenCaptureResult Morphology(ScreenCaptureResult image, [SelfInput] int operation = 2,
        [SelfInput] int kernelSize = 3, [SelfInput] int iterations = 1, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) =>
        {
            CheckRange(operation, 0, 6);
            CheckRange(iterations, 1, 8);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, KernelSize(kernelSize));
            Cv2.MorphologyEx(source, result, (MorphTypes)operation, kernel, null, iterations);
        }, preserveAlpha: true);

    [ScenarioMethod("lang.kitopiaex.opencv.invert", Input, Output, Id = "opencv.invert")]
    public ScreenCaptureResult Invert(ScreenCaptureResult image, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) => Cv2.BitwiseNot(source, result), preserveAlpha: true);

    [ScenarioMethod("lang.kitopiaex.opencv.adjust", Input, "brightness=lang.kitopiaex.opencv.brightness",
        "contrast=lang.kitopiaex.opencv.contrast", Output, Id = "opencv.adjust")]
    public ScreenCaptureResult BrightnessContrast(ScreenCaptureResult image, [SelfInput] double brightness = 10,
        [SelfInput] double contrast = 1, CancellationToken ct = default) => Transform(image, ct, (source, result) =>
    {
        CheckRange(brightness, -255, 255);
        CheckRange(contrast, 0, 10);
        source.ConvertTo(result, MatType.CV_8UC4, contrast, brightness + (1 - contrast) * 127.5);
    }, preserveAlpha: true);

    [ScenarioMethod("lang.kitopiaex.opencv.gamma", Input, "gamma=lang.kitopiaex.opencv.gamma_value", Output, Id = "opencv.gamma")]
    public ScreenCaptureResult Gamma(ScreenCaptureResult image, [SelfInput] double gamma = 1.2, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) =>
        {
            CheckRange(gamma, 0.1, 10);
            var table = new byte[256];
            for (var i = 0; i < table.Length; i++) table[i] = (byte)Math.Round(255 * Math.Pow(i / 255.0, 1 / gamma));
            Cv2.LUT(source, table, result);
        }, preserveAlpha: true);

    [ScenarioMethod("lang.kitopiaex.opencv.saturation", Input, "factor=lang.kitopiaex.opencv.factor", Output, Id = "opencv.saturation")]
    public ScreenCaptureResult Saturation(ScreenCaptureResult image, [SelfInput] double factor = 1.2, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) =>
        {
            CheckRange(factor, 0, 5);
            using var gray = new Mat();
            Cv2.CvtColor(source, gray, ColorConversionCodes.BGRA2GRAY);
            Cv2.CvtColor(gray, result, ColorConversionCodes.GRAY2BGRA);
            Cv2.AddWeighted(source, factor, result, 1 - factor, 0, result);
        }, preserveAlpha: true);

    private const string Red = "red=lang.kitopiaex.opencv.red";
    private const string Green = "green=lang.kitopiaex.opencv.green";
    private const string Blue = "blue=lang.kitopiaex.opencv.blue";
    private const string Thickness = "thickness=lang.kitopiaex.opencv.thickness";

    private static Scalar Color(int red, int green, int blue)
    {
        CheckRange(red, 0, 255);
        CheckRange(green, 0, 255);
        CheckRange(blue, 0, 255);
        return new Scalar(blue, green, red, 255);
    }

    [ScenarioMethod("lang.kitopiaex.opencv.color_mask", Input, Red, Green, Blue, "tolerance=lang.kitopiaex.opencv.tolerance",
        Output, Id = "opencv.color_mask")]
    public ScreenCaptureResult ColorMask(ScreenCaptureResult image, [SelfInput] int red = 255, [SelfInput] int green = 0,
        [SelfInput] int blue = 0, [SelfInput] int tolerance = 30, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) =>
        {
            Color(red, green, blue);
            CheckRange(tolerance, 0, 255);
            using var mask = new Mat();
            Cv2.InRange(source, new Scalar(blue - tolerance, green - tolerance, red - tolerance, 0),
                new Scalar(blue + tolerance, green + tolerance, red + tolerance, 255), mask);
            Cv2.CvtColor(mask, result, ColorConversionCodes.GRAY2BGRA);
        });

    [ScenarioMethod("lang.kitopiaex.opencv.blend", Input, "other=lang.kitopiaex.opencv.other", "weight=lang.kitopiaex.opencv.weight",
        Output, Id = "opencv.blend")]
    public ScreenCaptureResult Blend(ScreenCaptureResult image, ScreenCaptureResult other,
        [SelfInput] double weight = 0.5, CancellationToken ct = default) => Transform(image, ct, (source, result) =>
    {
        CheckRange(weight, 0, 1);
        using var second = Bgra(other, ct);
        if (source.Width != second.Width || source.Height != second.Height)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.opencv.same_size"), nameof(other));
        Cv2.AddWeighted(source, 1 - weight, second, weight, 0, result);
    });

    [ScenarioMethod("lang.kitopiaex.opencv.overlay", Input, "foreground=lang.kitopiaex.opencv.foreground", X, Y,
        "opacity=lang.kitopiaex.opencv.opacity", Output, Id = "opencv.overlay")]
    public ScreenCaptureResult Overlay(ScreenCaptureResult image, ScreenCaptureResult foreground,
        [SelfInput] int x = 0, [SelfInput] int y = 0, [SelfInput] double opacity = 1, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) =>
        {
            CheckRange(opacity, 0, 1);
            using var layer = Bgra(foreground, ct);
            CheckRange(x, 1 - layer.Width, source.Width - 1);
            CheckRange(y, 1 - layer.Height, source.Height - 1);
            source.CopyTo(result);
            var endX = Math.Min(source.Width, x + layer.Width);
            var endY = Math.Min(source.Height, y + layer.Height);
            for (var row = Math.Max(0, y); row < endY; row++)
            {
                ct.ThrowIfCancellationRequested();
                var front = layer.RowSpan<Vec4b>(row - y);
                var back = result.RowSpan<Vec4b>(row);
                for (var col = Math.Max(0, x); col < endX; col++)
                {
                    var f = front[col - x];
                    var b = back[col];
                    var a = f.Item3 * opacity;
                    if (a == 0) continue;
                    var remaining = b.Item3 * (1 - a / 255);
                    var alpha = a + remaining;
                    back[col] = new Vec4b((byte)Math.Round((f.Item0 * a + b.Item0 * remaining) / alpha),
                        (byte)Math.Round((f.Item1 * a + b.Item1 * remaining) / alpha),
                        (byte)Math.Round((f.Item2 * a + b.Item2 * remaining) / alpha), (byte)Math.Round(alpha));
                }
            }
        });

    [ScenarioMethod("lang.kitopiaex.opencv.rectangle", Input, X, Y, Width, Height, Red, Green, Blue, Thickness,
        Output, Id = "opencv.rectangle")]
    public ScreenCaptureResult DrawRectangle(ScreenCaptureResult image, [SelfInput] int x = 0, [SelfInput] int y = 0,
        [SelfInput] int width = 100, [SelfInput] int height = 100, [SelfInput] int red = 255, [SelfInput] int green = 0,
        [SelfInput] int blue = 0, [SelfInput] int thickness = 2, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) =>
        {
            var rect = Region(source, x, y, width, height);
            CheckRange(thickness, 0, 128);
            var color = Color(red, green, blue);
            source.CopyTo(result);
            Cv2.Rectangle(result, rect, color, thickness == 0 ? -1 : thickness);
        });

    [ScenarioMethod("lang.kitopiaex.opencv.circle", Input, X, Y, "radius=lang.kitopiaex.opencv.radius", Red, Green, Blue,
        Thickness, Output, Id = "opencv.circle")]
    public ScreenCaptureResult DrawCircle(ScreenCaptureResult image, [SelfInput] int x = 50, [SelfInput] int y = 50,
        [SelfInput] int radius = 30, [SelfInput] int red = 255, [SelfInput] int green = 0, [SelfInput] int blue = 0,
        [SelfInput] int thickness = 2, CancellationToken ct = default) => Transform(image, ct, (source, result) =>
    {
        CheckRange(x, 0, source.Width - 1);
        CheckRange(y, 0, source.Height - 1);
        CheckRange(radius, 1, MaxSide);
        CheckRange(thickness, 0, 128);
        var color = Color(red, green, blue);
        source.CopyTo(result);
        Cv2.Circle(result, x, y, radius, color, thickness == 0 ? -1 : thickness);
    });

    [AutoUnbox]
    public sealed record ImageStatistics([property: AutoUnboxProperty] int Width, [property: AutoUnboxProperty] int Height,
        [property: AutoUnboxProperty] double MeanRed, [property: AutoUnboxProperty] double MeanGreen,
        [property: AutoUnboxProperty] double MeanBlue, [property: AutoUnboxProperty] double MeanAlpha);

    [ScenarioMethod("lang.kitopiaex.opencv.analyze", Input, "Width=lang.kitopiaex.opencv.width", "Height=lang.kitopiaex.opencv.height",
        "MeanRed=lang.kitopiaex.opencv.mean_red", "MeanGreen=lang.kitopiaex.opencv.mean_green",
        "MeanBlue=lang.kitopiaex.opencv.mean_blue", "MeanAlpha=lang.kitopiaex.opencv.mean_alpha", Id = "opencv.analyze")]
    public ImageStatistics Analyze(ScreenCaptureResult image, CancellationToken ct = default)
    {
        using var source = Bgra(image, ct);
        var mean = Cv2.Mean(source);
        return new ImageStatistics(source.Width, source.Height, mean.Val2, mean.Val1, mean.Val0, mean.Val3);
    }

    [AutoUnbox]
    public sealed record TemplateMatch([property: AutoUnboxProperty] bool Found, [property: AutoUnboxProperty] double Score,
        [property: AutoUnboxProperty] int X, [property: AutoUnboxProperty] int Y,
        [property: AutoUnboxProperty] int Width, [property: AutoUnboxProperty] int Height);

    [ScenarioMethod("lang.kitopiaex.opencv.match", Input, "template=lang.kitopiaex.opencv.template",
        "minimumScore=lang.kitopiaex.opencv.minimum_score", "Found=lang.kitopiaex.opencv.found", "Score=lang.kitopiaex.opencv.score",
        "X=lang.kitopiaex.opencv.x", "Y=lang.kitopiaex.opencv.y", "Width=lang.kitopiaex.opencv.width",
        "Height=lang.kitopiaex.opencv.height", Id = "opencv.match")]
    public TemplateMatch MatchTemplate(ScreenCaptureResult image, ScreenCaptureResult template,
        [SelfInput] double minimumScore = 0.95, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        CheckRange(minimumScore, 0, 1);
        using var sample = PrepareTemplate(template, ct);
        return MatchPreparedTemplate(image, sample, minimumScore, ct);
    }

    internal static Mat PrepareTemplate(ScreenCaptureResult template, CancellationToken ct)
    {
        var pattern = GetImageSource(template, ct, null);
        if (pattern.Width > 1024 || pattern.Height > 1024)
            throw new ArgumentOutOfRangeException(nameof(template), Lang.Get("lang.kitopiaex.opencv.match_limit"));
        return ToBgr(pattern);
    }

    internal static TemplateMatch MatchPreparedTemplate(ScreenCaptureResult image, Mat template, double minimumScore,
        CancellationToken ct)
    {
        var source = GetImageSource(image, ct, null);
        if (template.Width > source.Width || template.Height > source.Height)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.opencv.template_fit"), nameof(template));
        if (source.Width * source.Height > 4096 * 2160)
            throw new ArgumentOutOfRangeException(nameof(template), Lang.Get("lang.kitopiaex.opencv.match_limit"));
        using var scene = ToBgr(source);
        using var scores = new Mat();
        ct.ThrowIfCancellationRequested();
        // Pixel RMSE is defined even for a constant or completely black template.
        Cv2.MatchTemplate(scene, template, scores, TemplateMatchModes.SqDiff);
        ct.ThrowIfCancellationRequested();
        Cv2.MinMaxLoc(scores, out _, out _, out var location, out _);
        using var best = scene.SubMat(new Rect(location.X, location.Y, template.Width, template.Height));
        var error = Cv2.Norm(best, template, NormTypes.L2);
        var score = Math.Clamp(1 - error / (255 * Math.Sqrt(template.Width * template.Height * 3)), 0, 1);
        return new TemplateMatch(score >= minimumScore, score, location.X, location.Y, template.Width, template.Height);
    }

    [AutoUnbox]
    public sealed record ContourResult([property: AutoUnboxProperty] int Count, [property: AutoUnboxProperty] double Area,
        [property: AutoUnboxProperty] int X, [property: AutoUnboxProperty] int Y,
        [property: AutoUnboxProperty] int Width, [property: AutoUnboxProperty] int Height);

    [ScenarioMethod("lang.kitopiaex.opencv.contours", Input, ThresholdLabel, "minimumArea=lang.kitopiaex.opencv.minimum_area",
        "Count=lang.kitopiaex.opencv.count", "Area=lang.kitopiaex.opencv.area", "X=lang.kitopiaex.opencv.x",
        "Y=lang.kitopiaex.opencv.y", "Width=lang.kitopiaex.opencv.width", "Height=lang.kitopiaex.opencv.height",
        Id = "opencv.contours")]
    public ContourResult FindContours(ScreenCaptureResult image, [SelfInput] int threshold = 127,
        [SelfInput] double minimumArea = 1, CancellationToken ct = default)
    {
        using var source = Bgra(image, ct);
        CheckRange(threshold, 0, 255);
        CheckRange(minimumArea, 0, MaxPixels);
        using var binary = new Mat();
        Cv2.CvtColor(source, binary, ColorConversionCodes.BGRA2GRAY);
        Cv2.Threshold(binary, binary, threshold, 255, ThresholdTypes.Binary);
        // Limit foreground runs before OpenCV materializes a separate point array for every contour.
        var runs = 0;
        for (var y = 0; y < binary.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var row = binary.RowSpan<byte>(y);
            for (var x = 0; x < row.Length; x++)
                if (row[x] != 0 && (x == 0 || row[x - 1] == 0) && ++runs > 200000)
                    throw new InvalidDataException(Lang.Get("lang.kitopiaex.opencv.complexity"));
        }
        var contours = Cv2.FindContoursAsArray(binary, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var count = 0;
        var largestArea = 0.0;
        var bounds = new Rect();
        foreach (var contour in contours)
        {
            ct.ThrowIfCancellationRequested();
            var area = Cv2.ContourArea(contour);
            if (area < minimumArea) continue;
            if (++count > 1 && area <= largestArea) continue;
            largestArea = area;
            bounds = Cv2.BoundingRect(contour);
        }
        return new ContourResult(count, largestArea, bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }
}
