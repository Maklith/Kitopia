using System;
using System.Globalization;
using static KitopiaEx.CustomScenarioMethods.OpenCvNodes;
using System.Text;
using System.Threading;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;
using Rect = OpenCvSharp.Rect;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.opencv")]
public sealed class AdvancedImageNodes
{
    private const string Input = "image=lang.kitopiaex.image_data";
    private const string Output = "return=lang.kitopiaex.opencv.output";
    private const string Other = "other=lang.kitopiaex.opencv.other";
    private const string X = "x=lang.kitopiaex.opencv.x";
    private const string Y = "y=lang.kitopiaex.opencv.y";
    private const string Width = "width=lang.kitopiaex.opencv.width";
    private const string Height = "height=lang.kitopiaex.opencv.height";
    private const string Red = "red=lang.kitopiaex.opencv.red";
    private const string Green = "green=lang.kitopiaex.opencv.green";
    private const string Blue = "blue=lang.kitopiaex.opencv.blue";
    private const string EndX = "endX=lang.kitopiaex.opencv.end_x";
    private const string EndY = "endY=lang.kitopiaex.opencv.end_y";
    private const string Stroke = "thickness=lang.kitopiaex.opencv.stroke";

    [ScenarioMethod("lang.kitopiaex.opencv.mosaic", Input, X, Y, Width, Height, "blockSize=lang.kitopiaex.opencv.block", Output,
        Id = "opencv.mosaic")]
    public ScreenCaptureResult Mosaic(ScreenCaptureResult image, [SelfInput] int x = 0, [SelfInput] int y = 0,
        [SelfInput] int width = 0, [SelfInput] int height = 0, [SelfInput] int blockSize = 12, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) =>
        {
            CheckRange(x, 0, source.Width - 1);
            CheckRange(y, 0, source.Height - 1);
            CheckRange(width, 0, source.Width - x);
            CheckRange(height, 0, source.Height - y);
            CheckRange(blockSize, 2, 1024);
            var region = new Rect(x, y, width == 0 ? source.Width - x : width, height == 0 ? source.Height - y : height);
            source.CopyTo(result);
            using var roi = result.SubMat(region);
            using var reduced = new Mat();
            Cv2.Resize(roi, reduced, new Size(Math.Max(1, roi.Width / blockSize), Math.Max(1, roi.Height / blockSize)),
                0, 0, InterpolationFlags.Area);
            Cv2.Resize(reduced, roi, roi.Size(), 0, 0, InterpolationFlags.Nearest);
            Cv2.MixChannels([source], [result], [3, 3]);
        });

    [ScenarioMethod("lang.kitopiaex.opencv.denoise", Input, "strength=lang.kitopiaex.opencv.denoise_strength", Output,
        Id = "opencv.denoise")]
    public ScreenCaptureResult Denoise(ScreenCaptureResult image, [SelfInput] double strength = 30, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) =>
        {
            CheckRange(strength, 1, 255);
            using var bgr = new Mat();
            using var filtered = new Mat();
            Cv2.CvtColor(source, bgr, ColorConversionCodes.BGRA2BGR);
            Cv2.BilateralFilter(bgr, filtered, 7, strength, 5);
            Cv2.CvtColor(filtered, result, ColorConversionCodes.BGR2BGRA);
            Cv2.MixChannels([source], [result], [3, 3]);
        });

    [ScenarioMethod("lang.kitopiaex.opencv.stitch", Input, Other, "vertical=lang.kitopiaex.opencv.vertical", Output, Id = "opencv.stitch")]
    public ScreenCaptureResult Stitch(ScreenCaptureResult image, ScreenCaptureResult other, [SelfInput] bool vertical = false,
        CancellationToken ct = default) => Transform(image, ct, (source, result) =>
    {
        using var second = Bgra(other, ct);
        var width = vertical ? Math.Max(source.Width, second.Width) : source.Width + second.Width;
        var height = vertical ? source.Height + second.Height : Math.Max(source.Height, second.Height);
        CheckSize(width, height);
        result.Create(height, width, MatType.CV_8UC4);
        result.SetTo(Scalar.All(0));
        using var firstArea = result.SubMat(new Rect(0, 0, source.Width, source.Height));
        using var secondArea = result.SubMat(new Rect(vertical ? 0 : source.Width, vertical ? source.Height : 0,
            second.Width, second.Height));
        source.CopyTo(firstArea);
        second.CopyTo(secondArea);
    });

    [ScenarioMethod("lang.kitopiaex.opencv.difference", Input, Other, Output, Id = "opencv.difference")]
    public ScreenCaptureResult Difference(ScreenCaptureResult image, ScreenCaptureResult other, CancellationToken ct = default) =>
        Transform(image, ct, (source, result) =>
        {
            using var second = Bgra(other, ct, source.Size());
            Cv2.Absdiff(source, second, result);
            using var alpha = new Mat(source.Size(), MatType.CV_8UC1, Scalar.All(255));
            Cv2.InsertChannel(alpha, result, 3);
        });

    [ScenarioMethod("lang.kitopiaex.opencv.watermark", Input, "mark=lang.kitopiaex.opencv.mark",
        "margin=lang.kitopiaex.opencv.margin", "opacity=lang.kitopiaex.opencv.opacity", Output, Id = "opencv.watermark")]
    public ScreenCaptureResult Watermark(ScreenCaptureResult image, ScreenCaptureResult mark, [SelfInput] int margin = 0,
        [SelfInput] double opacity = 0.4, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var background = image.Source;
        var logo = mark.Source;
        if (background is null || background.IsDisposed || background.Empty() || logo is null || logo.IsDisposed || logo.Empty())
            throw new ArgumentException(Lang.Get("lang.kitopiaex.no_image_data"));
        var right = background.Width - logo.Width;
        var bottom = background.Height - logo.Height;
        if (right < 0 || bottom < 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.opencv.mark_fit"), nameof(mark));
        CheckRange(margin, 0, Math.Min(right, bottom));
        return new OpenCvNodes().Overlay(image, mark, right - margin, bottom - margin, opacity, ct);
    }

    private static Scalar Color(int red, int green, int blue)
    {
        CheckRange(red, 0, 255);
        CheckRange(green, 0, 255);
        CheckRange(blue, 0, 255);
        return new Scalar(blue, green, red, 255);
    }

    [ScenarioMethod("lang.kitopiaex.opencv.line", Input, X, Y, EndX, EndY, Red, Green, Blue, Stroke, Output, Id = "opencv.line")]
    public ScreenCaptureResult DrawLine(ScreenCaptureResult image, [SelfInput] int x = 0, [SelfInput] int y = 0,
        [SelfInput] int endX = 100, [SelfInput] int endY = 100, [SelfInput] int red = 255, [SelfInput] int green = 0,
        [SelfInput] int blue = 0, [SelfInput] int thickness = 2, CancellationToken ct = default) =>
        DrawSegment(image, x, y, endX, endY, red, green, blue, thickness, false, ct);

    [ScenarioMethod("lang.kitopiaex.opencv.arrow", Input, X, Y, EndX, EndY, Red, Green, Blue, Stroke, Output, Id = "opencv.arrow")]
    public ScreenCaptureResult DrawArrow(ScreenCaptureResult image, [SelfInput] int x = 0, [SelfInput] int y = 0,
        [SelfInput] int endX = 100, [SelfInput] int endY = 100, [SelfInput] int red = 255, [SelfInput] int green = 0,
        [SelfInput] int blue = 0, [SelfInput] int thickness = 2, CancellationToken ct = default) =>
        DrawSegment(image, x, y, endX, endY, red, green, blue, thickness, true, ct);

    private static ScreenCaptureResult DrawSegment(ScreenCaptureResult image, int x, int y, int endX, int endY,
        int red, int green, int blue, int thickness, bool arrow, CancellationToken ct) => Transform(image, ct, (source, result) =>
    {
        CheckRange(x, 0, source.Width - 1);
        CheckRange(y, 0, source.Height - 1);
        CheckRange(endX, 0, source.Width - 1);
        CheckRange(endY, 0, source.Height - 1);
        CheckRange(thickness, 1, 128);
        var color = Color(red, green, blue);
        source.CopyTo(result);
        if (arrow) Cv2.ArrowedLine(result, new Point(x, y), new Point(endX, endY), color, thickness);
        else Cv2.Line(result, x, y, endX, endY, color, thickness);
    });

    [ScenarioMethod("lang.kitopiaex.opencv.text", Input, "text=lang.kitopiaex.opencv.caption", X, Y,
        "fontSize=lang.kitopiaex.opencv.font_size", Red, Green, Blue, Output, Id = "opencv.text")]
    public ScreenCaptureResult DrawText(ScreenCaptureResult image, [SelfInput] string text = "Kitopia", [SelfInput] int x = 0,
        [SelfInput] int y = 32, [SelfInput] int fontSize = 24, [SelfInput] int red = 255, [SelfInput] int green = 0,
        [SelfInput] int blue = 0, CancellationToken ct = default) => Transform(image, ct, (source, result) =>
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 512 || text.Contains('\0'))
            throw new ArgumentException(Lang.Get("lang.kitopiaex.opencv.invalid_caption"), nameof(text));
        CheckRange(x, 0, source.Width - 1);
        CheckRange(y, 0, source.Height - 1);
        CheckRange(fontSize, 6, 256);
        var color = Color(red, green, blue);
        using var font = new FontFace("uni");
        source.CopyTo(result);
        Cv2.PutText(result, text, new Point(x, y), color, font, fontSize, 400, PutTextFlags.AlignLeft);
    });

    [ScenarioMethod("lang.kitopiaex.opencv.perspective", Input,
        "topLeftX=lang.kitopiaex.opencv.tl_x", "topLeftY=lang.kitopiaex.opencv.tl_y",
        "topRightX=lang.kitopiaex.opencv.tr_x", "topRightY=lang.kitopiaex.opencv.tr_y",
        "bottomRightX=lang.kitopiaex.opencv.br_x", "bottomRightY=lang.kitopiaex.opencv.br_y",
        "bottomLeftX=lang.kitopiaex.opencv.bl_x", "bottomLeftY=lang.kitopiaex.opencv.bl_y",
        Width, Height, Output, Id = "opencv.perspective")]
    public ScreenCaptureResult WarpPerspective(ScreenCaptureResult image, [SelfInput] int topLeftX = 0, [SelfInput] int topLeftY = 0,
        [SelfInput] int topRightX = -1, [SelfInput] int topRightY = 0, [SelfInput] int bottomRightX = -1,
        [SelfInput] int bottomRightY = -1, [SelfInput] int bottomLeftX = 0, [SelfInput] int bottomLeftY = -1,
        [SelfInput] int width = 0, [SelfInput] int height = 0, CancellationToken ct = default) => Transform(image, ct, (source, result) =>
    {
        if (width == 0) width = source.Width;
        if (height == 0) height = source.Height;
        CheckRange(width, 2, 16384);
        CheckRange(height, 2, 16384);
        CheckSize(width, height);
        Point2f Corner(int x, int y)
        {
            CheckRange(x, -1, source.Width - 1);
            CheckRange(y, -1, source.Height - 1);
            return new Point2f(x < 0 ? source.Width - 1 : x, y < 0 ? source.Height - 1 : y);
        }

        Point2f[] corners = [Corner(topLeftX, topLeftY), Corner(topRightX, topRightY),
            Corner(bottomRightX, bottomRightY), Corner(bottomLeftX, bottomLeftY)];
        // Positive turns in image coordinates require a convex, clockwise, non-degenerate quad.
        for (var i = 0; i < 4; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % 4];
            var c = corners[(i + 2) % 4];
            if ((double)(b.X - a.X) * (c.Y - b.Y) <= (double)(b.Y - a.Y) * (c.X - b.X))
                throw new ArgumentException(Lang.Get("lang.kitopiaex.opencv.invalid_quad"));
        }
        Point2f[] target = [new(0, 0), new(width - 1, 0), new(width - 1, height - 1), new(0, height - 1)];
        using var matrix = Cv2.GetPerspectiveTransform(corners, target);
        Cv2.WarpPerspective(source, result, matrix, new Size(width, height));
    });

    [ScenarioMethod("lang.kitopiaex.opencv.color_channel", Input, "space=lang.kitopiaex.opencv.space",
        "channel=lang.kitopiaex.opencv.channel", Output, Id = "opencv.color_channel")]
    public ScreenCaptureResult ColorChannel(ScreenCaptureResult image, [SelfInput] int space = 0, [SelfInput] int channel = 0,
        CancellationToken ct = default) => Transform(image, ct, (source, result) =>
    {
        CheckRange(space, 0, 2);
        CheckRange(channel, 0, 2);
        using var converted = new Mat();
        using var plane = new Mat();
        Cv2.CvtColor(source, converted, space switch
        {
            0 => ColorConversionCodes.BGR2HSV,
            1 => ColorConversionCodes.BGR2HLS,
            _ => ColorConversionCodes.BGR2YCrCb
        });
        Cv2.ExtractChannel(converted, plane, channel);
        Cv2.CvtColor(plane, result, ColorConversionCodes.GRAY2BGRA);
    });

    [AutoUnbox]
    public sealed record Channels([property: AutoUnboxProperty] ScreenCaptureResult Red,
        [property: AutoUnboxProperty] ScreenCaptureResult Green, [property: AutoUnboxProperty] ScreenCaptureResult Blue,
        [property: AutoUnboxProperty] ScreenCaptureResult Alpha);

    [ScenarioMethod("lang.kitopiaex.opencv.split", Input, "Red=lang.kitopiaex.opencv.red_plane",
        "Green=lang.kitopiaex.opencv.green_plane", "Blue=lang.kitopiaex.opencv.blue_plane",
        "Alpha=lang.kitopiaex.opencv.alpha_plane", Id = "opencv.split")]
    public Channels SplitChannels(ScreenCaptureResult image, CancellationToken ct = default)
    {
        using var source = Bgra(image, ct);
        using var plane = new Mat();
        var outputs = new ScreenCaptureResult[4];
        try
        {
            for (var i = 0; i < outputs.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                Cv2.ExtractChannel(source, plane, i);
                var result = new Mat();
                outputs[i] = new ScreenCaptureResult { Source = result, Info = image.Info };
                Cv2.CvtColor(plane, result, ColorConversionCodes.GRAY2BGRA);
            }
            ct.ThrowIfCancellationRequested();
            return new Channels(outputs[2], outputs[1], outputs[0], outputs[3]);
        }
        catch
        {
            foreach (var output in outputs) output.Source?.Dispose();
            throw;
        }
    }

    [ScenarioMethod("lang.kitopiaex.opencv.merge", "red=lang.kitopiaex.opencv.red_plane",
        "green=lang.kitopiaex.opencv.green_plane", "blue=lang.kitopiaex.opencv.blue_plane",
        "alpha=lang.kitopiaex.opencv.alpha_plane", Output, Id = "opencv.merge")]
    public ScreenCaptureResult MergeChannels(ScreenCaptureResult red, ScreenCaptureResult green, ScreenCaptureResult blue,
        ScreenCaptureResult alpha, CancellationToken ct = default) => Transform(red, ct, (source, result) =>
    {
        using var plane = new Mat();
        result.Create(source.Size(), MatType.CV_8UC4);
        Cv2.CvtColor(source, plane, ColorConversionCodes.BGRA2GRAY);
        Cv2.InsertChannel(plane, result, 2);
        void Insert(ScreenCaptureResult image, int index)
        {
            using var input = Bgra(image, ct, source.Size());
            Cv2.CvtColor(input, plane, ColorConversionCodes.BGRA2GRAY);
            Cv2.InsertChannel(plane, result, index);
        }
        Insert(green, 1);
        Insert(blue, 0);
        Insert(alpha, 3);
    });

    [ScenarioMethod("lang.kitopiaex.opencv.apply_mask", Input, "mask=lang.kitopiaex.opencv.mask_image",
        "inverse=lang.kitopiaex.opencv.inverse", Output, Id = "opencv.apply_mask")]
    public ScreenCaptureResult ApplyMask(ScreenCaptureResult image, ScreenCaptureResult mask, [SelfInput] bool inverse = false,
        CancellationToken ct = default) => Transform(image, ct, (source, result) =>
    {
        var gray = GetImageSource(mask, ct, source.Size());
        using var scratch = new Mat();
        if (gray.Channels() != 1)
        {
            Cv2.CvtColor(gray, scratch, gray.Channels() == 3 ? ColorConversionCodes.BGR2GRAY : ColorConversionCodes.BGRA2GRAY);
            gray = scratch;
        }
        if (inverse)
        {
            Cv2.BitwiseNot(gray, scratch);
            gray = scratch;
        }
        using var alpha = new Mat();
        Cv2.ExtractChannel(source, alpha, 3);
        Cv2.Multiply(alpha, gray, alpha, 1.0 / 255);
        source.CopyTo(result);
        Cv2.InsertChannel(alpha, result, 3);
    });

    [ScenarioMethod("lang.kitopiaex.opencv.create_kernel", "kind=lang.kitopiaex.opencv.kernel_kind",
        "kernelSize=lang.kitopiaex.opencv.filter_size", "return=lang.kitopiaex.opencv.coefficients", Id = "opencv.create_kernel")]
    public string CreateKernel([SelfInput] int kind = 0, [SelfInput] int kernelSize = 3, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        CheckRange(kind, 0, 3);
        if (kernelSize is < 3 or > 15 || kernelSize % 2 == 0)
            throw new ArgumentOutOfRangeException(nameof(kernelSize), Lang.Get("lang.kitopiaex.opencv.filter_size"));
        using var horizontal = kind switch
        {
            0 => Cv2.GetGaussianKernel(kernelSize, 0, MatType.CV_64F) ??
                throw new InvalidOperationException(Lang.Get("lang.kitopiaex.opencv.invalid_kernel")),
            1 => new Mat(kernelSize, 1, MatType.CV_64FC1, Scalar.All(1.0 / kernelSize)),
            _ => new Mat()
        };
        using var vertical = kind >= 2 ? new Mat() : null;
        if (vertical is not null)
            Cv2.GetDerivKernels(horizontal, vertical, kind == 2 ? 1 : 0, kind == 3 ? 1 : 0, kernelSize, true, MatType.CV_64F);

        var text = new StringBuilder();
        for (var y = 0; y < kernelSize; y++)
        {
            if (y > 0) text.Append(';');
            for (var x = 0; x < kernelSize; x++)
            {
                if (x > 0) text.Append(',');
                var value = (vertical ?? horizontal).At<double>(y, 0) * horizontal.At<double>(x, 0);
                text.Append(value.ToString("R", CultureInfo.InvariantCulture));
            }
        }
        return text.ToString();
    }

    [ScenarioMethod("lang.kitopiaex.opencv.filter2d", Input, "kernel=lang.kitopiaex.opencv.coefficients",
        "bias=lang.kitopiaex.opencv.filter_bias", Output, Id = "opencv.filter2d")]
    public ScreenCaptureResult Filter2D(ScreenCaptureResult image, [SelfInput] string kernel = "0,-1,0;-1,5,-1;0,-1,0",
        [SelfInput] double bias = 0, CancellationToken ct = default) => Transform(image, ct, (source, result) =>
    {
        CheckRange(bias, -255, 255);
        static ArgumentException InvalidKernel() => new(Lang.Get("lang.kitopiaex.opencv.invalid_kernel"), "kernel");
        if (string.IsNullOrWhiteSpace(kernel) || kernel.Length > 8192) throw InvalidKernel();
        var rows = kernel.Split(';');
        var columns = rows[0].Split(',').Length;
        if (rows.Length > 15 || columns > 15 || rows.Length % 2 == 0 || columns % 2 == 0) throw InvalidKernel();
        using var weights = new Mat(rows.Length, columns, MatType.CV_32FC1);
        for (var y = 0; y < rows.Length; y++)
        {
            var values = rows[y].Split(',');
            if (values.Length != columns) throw InvalidKernel();
            for (var x = 0; x < columns; x++)
            {
                if (!float.TryParse(values[x], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                    !float.IsFinite(value) || Math.Abs(value) > 1024) throw InvalidKernel();
                weights.Set(y, x, value);
            }
        }
        Cv2.Filter2D(source, result, MatType.CV_8U, weights, null, bias, BorderTypes.Reflect101 | BorderTypes.Isolated);
        Cv2.MixChannels([source], [result], [3, 3]);
    });
}
