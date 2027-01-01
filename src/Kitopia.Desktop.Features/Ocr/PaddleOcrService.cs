using System.Text;
using System.Buffers;
using System.Runtime.InteropServices;
using Kitopia.Desktop.Features.Imaging;
using OpenCvSharp;
using OpenCvSharp.Dnn;
using PluginCore;
using PluginCore.Onnx;
using Serilog;
using Rect = OpenCvSharp.Rect;

namespace Kitopia.Desktop.Features.Ocr;

/// <summary>
/// Reuses native sessions across bursts of OCR requests, then releases their arenas while idle.
/// </summary>
public sealed class PaddleOcrService : IOcrService, IDisposable
{
    private const int MaximumDetectedRegions = 1024;
    private const double DetectionPixelThreshold = 0.2d;
    private const double DetectionBoxThreshold = 0.4d;
    private const float DetectionUnclipRatio = 1.5f;
    private const float MaximumDetectionPaddingHeightRatio = 1f;
    // The recognition model accepts a dynamic width. Without a bound, a very wide
    // detection box creates an unbounded resize and output tensor in native memory.
    private const int MaximumRecognitionWidth = 3200;
    private const int RecognitionHeight = 48;
    private const int RecognitionWidthMultiple = 32;
    private readonly IInferenceSessionManager _sessions;
    private readonly SemaphoreSlim _inferenceGate = new(1, 1);
    private readonly string[] _alphabet;
    private readonly System.Threading.Timer _idleTimer;
    private long _releaseAt;
    private bool _disposed;
    private IInferenceSession? _detector;
    private IInferenceSession? _recognizer;
    private string? _detectorInputName;
    private string? _recognizerInputName;
    private int _recognizerOutputDimensions;

    public PaddleOcrService(IInferenceSessionManager sessions)
    {
        _sessions = sessions;
        _alphabet = OcrModelPackage.IsComplete()
            ? File.ReadAllLines(OcrModelPackage.DictionaryPath)
                // The Paddle dictionary represents the ASCII space as an empty
                // line. Keep that token instead of dropping it during decoding.
                .Select(character => character.Length == 0 ? " " : character)
                .ToArray()
            : [];
        _idleTimer = new System.Threading.Timer(ReleaseIfIdle);
    }

    public bool IsAvailable => OcrModelPackage.IsComplete();

    public async Task<IReadOnlyList<OcrTextRegion>> RecognizeFileAsync(
        string imagePath,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable) return [];
        using var image = ImageInputLoader.LoadBgr(imagePath, ImageInputLoader.MaximumOcrPixels, cancellationToken);
        return await RecognizeAsync(image, cancellationToken);
    }

    public async Task<IReadOnlyList<OcrTextRegion>> RecognizeAsync(
        Mat image,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!IsAvailable) return [];

        await _inferenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureSessions();
            var detector = _detector ?? throw new InvalidOperationException("The OCR detector session has not been initialized.");
            var recognizer = _recognizer ?? throw new InvalidOperationException("The OCR recognizer session has not been initialized.");
            var detectorInputName = _detectorInputName ?? throw new InvalidOperationException("The OCR detector input metadata is unavailable.");
            var recognizerInputName = _recognizerInputName ?? throw new InvalidOperationException("The OCR recognizer input metadata is unavailable.");
            using var resized = ImageInputLoader.ResizeToMaximumPixels(image, ImageInputLoader.MaximumOcrPixels);
            var input = resized ?? image;
            var scaleX = image.Cols / (double)input.Cols;
            var scaleY = image.Rows / (double)input.Rows;
            return await Task.Run(() => RecognizeCore(input, detector, recognizer,
                detectorInputName, recognizerInputName, _recognizerOutputDimensions,
                scaleX, scaleY, image.Cols, image.Rows, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (_detector is not null || _recognizer is not null)
            {
                var memory = GC.GetGCMemoryInfo();
                var delay = memory.HighMemoryLoadThresholdBytes > 0 &&
                            memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes ? 5_000 : 45_000;
                _releaseAt = Environment.TickCount64 + delay;
                _idleTimer.Change(delay, Timeout.Infinite);
            }
            _inferenceGate.Release();
        }
    }

    public async Task ReleaseSessionsAsync()
    {
        await _inferenceGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_disposed) _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            ReleaseSessions();
        }
        finally { _inferenceGate.Release(); }
    }

    private void ReleaseIfIdle(object? state)
    {
        // A queued callback may outlive Change. An active request schedules its own deadline.
        if (!_inferenceGate.Wait(0)) return;
        try
        {
            if (_disposed || _detector is null && _recognizer is null) return;
            var remaining = _releaseAt - Environment.TickCount64;
            if (remaining > 0) _idleTimer.Change(remaining, Timeout.Infinite);
            else ReleaseSessions();
        }
        catch (Exception error) { Log.Warning(error, "Could not release idle OCR sessions"); }
        finally { _inferenceGate.Release(); }
    }

    private void ReleaseSessions()
    {
        var detector = _detector;
        var recognizer = _recognizer;
        _detector = null;
        _recognizer = null;
        _detectorInputName = null;
        _recognizerInputName = null;
        _recognizerOutputDimensions = 0;
        try { detector?.Dispose(); }
        finally { recognizer?.Dispose(); }
    }

    public void Dispose()
    {
        _inferenceGate.Wait();
        try
        {
            if (_disposed) return;
            _disposed = true;
            _idleTimer.Dispose();
            ReleaseSessions();
        }
        finally { _inferenceGate.Release(); }
    }

    private void EnsureSessions()
    {
        _detector ??= _sessions.GetSession(OcrModelPackage.DetectorSignName, useCpuMemoryArena: true)
                      ?? throw new InvalidOperationException("The OCR detector runtime is unavailable.");
        _recognizer ??= _sessions.GetSession(OcrModelPackage.RecognizerSignName, useCpuMemoryArena: true)
                        ?? throw new InvalidOperationException("The OCR recognizer runtime is unavailable.");
        _detectorInputName ??= _detector.InputNames.FirstOrDefault()
                              ?? throw new InvalidOperationException("The OCR detector input metadata is unavailable.");
        _recognizerInputName ??= _recognizer.InputNames.FirstOrDefault()
                                ?? throw new InvalidOperationException("The OCR recognizer input metadata is unavailable.");
        if (_recognizerOutputDimensions == 0)
        {
            _recognizerOutputDimensions = _recognizer.OutputShape.FirstOrDefault()?.ElementAtOrDefault(2) ?? 0;
            if (_recognizerOutputDimensions == 0)
            {
                throw new InvalidOperationException("The OCR recognizer output metadata is unavailable.");
            }
        }
        if (_recognizerOutputDimensions != _alphabet.Length + 1)
        {
            throw new InvalidDataException("The OCR dictionary does not match the recognizer's CTC output dimensions.");
        }
    }

    private IReadOnlyList<OcrTextRegion> RecognizeCore(
        Mat image,
        IInferenceSession detector,
        IInferenceSession recognizer,
        string detectorInputName,
        string recognizerInputName,
        int recognizerOutputDimensions,
        double scaleX,
        double scaleY,
        int outputWidth,
        int outputHeight,
        CancellationToken cancellationToken)
    {
        var detectorImage = PrepareDetectionImage(image);
        try
        {
            var regions = Detect(detector, detectorImage, detectorInputName, cancellationToken);
            var results = new List<OcrTextRegion>(regions.Count);

            foreach (var region in regions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var crop = new Mat(detectorImage, region.Bounds);
                var text = Recognize(recognizer, recognizerInputName, recognizerOutputDimensions, crop);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    var bounds = ScaleBounds(region.Bounds, image.Cols, image.Rows,
                        scaleX, scaleY, outputWidth, outputHeight);
                    results.Add(new OcrTextRegion(text, bounds.Left, bounds.Top,
                        bounds.Width, bounds.Height));
                }
            }

            // FindContours does not guarantee reading order (OpenCV commonly returns
            // contours from the bottom of the image upwards). Return OCR regions in
            // the order users read them so indexing and the result window are stable.
            return results
                .OrderBy(region => region.Top)
                .ThenBy(region => region.Left)
                .ToArray();
        }
        finally
        {
            if (!ReferenceEquals(detectorImage, image))
            {
                detectorImage.Dispose();
            }
        }
    }

    private static List<DetectedRegion> Detect(
        IInferenceSession session,
        Mat input,
        string inputName,
        CancellationToken cancellationToken)
    {
        var elementCount = 3 * input.Rows * input.Cols;
        var tensor = ArrayPool<float>.Shared.Rent(elementCount);
        try
        {
            PreprocessToNchw(
                input,
                tensor,
                new Scalar(0.485, 0.456, 0.406),
                new Scalar(0.229, 0.224, 0.225));
            var output = session.Infer(
            [
                (inputName, new Memory<int>([1, 3, input.Rows, input.Cols]),
                    tensor.AsMemory(0, elementCount))
            ]);

            if (output.Length < (long)input.Rows * input.Cols)
                throw new InvalidDataException(
                    $"OCR detector returned only {output.Length} values for {input.Cols} × {input.Rows} pixels.");

            unsafe
            {
                using var outputHandle = output.Pin();
                using var binary = Mat.WrapPixelData(input.Rows, input.Cols, MatType.CV_32FC1,
                    (IntPtr)outputHandle.Pointer, input.Cols * sizeof(float));
                using var threshold = new Mat();
                binary.ConvertTo(threshold, MatType.CV_8UC1, 255d);
                Cv2.Threshold(threshold, threshold, DetectionPixelThreshold * 255d, 255,
                    ThresholdTypes.Binary);
                Cv2.FindContours(threshold, out Point[][] contours, out _, RetrievalModes.External,
                    ContourApproximationModes.ApproxTC89L1);

                var regions = new List<DetectedRegion>(contours.Length);
                foreach (var contour in contours)
                {
                    if (regions.Count == MaximumDetectedRegions) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    var contourBounds = Clamp(Cv2.BoundingRect(contour), input.Cols, input.Rows);
                    // Mat.Zeros returns a lazy MatExpr; materialize a writable mask for FillPoly.
                    using var contourMask = new Mat(contourBounds.Height, contourBounds.Width, MatType.CV_8UC1,
                        Scalar.Black);
                    Cv2.FillPoly(
                        contourMask,
                        [contour],
                        Scalar.White,
                        offset: new Point(-contourBounds.X, -contourBounds.Y));
                    using var contourScores = new Mat(binary, contourBounds);
                    if (Cv2.Mean(contourScores, contourMask).Val0 < DetectionBoxThreshold) continue;
                    var box = Cv2.MinAreaRect(contour);
                    if (Math.Min(box.Size.Width, box.Size.Height) < 3f) continue;
                    // DB's unclip operation expands a polygon by area * (ratio - 1) / perimeter.
                    // The height-derived cap keeps long code lines from expanding in
                    // proportion to their full width.
                    var padding = Math.Min(box.Size.Height * MaximumDetectionPaddingHeightRatio,
                        box.Size.Width * box.Size.Height * (DetectionUnclipRatio - 1f) /
                        (2f * (box.Size.Width + box.Size.Height)));
                    var expandedBox = new RotatedRect(box.Center,
                        new Size2f(box.Size.Width + 2f * padding,
                            box.Size.Height + 2f * padding), box.Angle);
                    if (Math.Min(expandedBox.Size.Width, expandedBox.Size.Height) < 5f) continue;
                    var bounds = Clamp(Cv2.BoundingRect(expandedBox.Points()), input.Cols, input.Rows);
                    if (bounds.Width > 1 && bounds.Height > 1) regions.Add(new DetectedRegion(bounds));
                }

                return regions;
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tensor);
        }
    }

    private string Recognize(IInferenceSession session, string inputName, int dimensions, Mat source)
    {
        using var input = PrepareRecognitionImage(source);
        var elementCount = 3 * input.Rows * input.Cols;
        var tensor = ArrayPool<float>.Shared.Rent(elementCount);
        try
        {
            PreprocessToNchw(input, tensor, Scalar.All(0.5), Scalar.All(0.5));
            var output = session.Infer(
            [
                (inputName, new Memory<int>([1, 3, input.Rows, input.Cols]),
                    tensor.AsMemory(0, elementCount))
            ]);
            if (dimensions <= 0 || output.Length % dimensions != 0
                || output.Length > MaximumRecognitionWidth * dimensions)
            {
                throw new InvalidDataException(
                    $"OCR recognizer returned an invalid output length ({output.Length}) for width {input.Cols}.");
            }

            var characterCount = output.Length / dimensions;
            var values = output.Span;
            var builder = new StringBuilder(characterCount);
            var previous = 0;
            for (var character = 0; character < characterCount; character++)
            {
                var label = 0;
                var confidence = float.NegativeInfinity;
                var offset = character * dimensions;
                for (var dimension = 0; dimension < dimensions; dimension++)
                {
                    var value = values[offset + dimension];
                    if (value > confidence)
                    {
                        confidence = value;
                        label = dimension;
                    }
                }

                if (label != 0 && label != previous && confidence >= 0.4f && label - 1 < _alphabet.Length)
                {
                    builder.Append(_alphabet[label - 1]);
                }
                previous = label;
            }

            return builder.ToString();
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tensor);
        }
    }

    internal static void PreprocessToNchw(
        Mat input,
        float[] destination,
        Scalar mean,
        Scalar standardDeviation)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(destination);
        var elementCount = checked(3 * input.Rows * input.Cols);
        if (input.Channels() != 3 || destination.Length < elementCount)
        {
            throw new ArgumentException(
                "OCR preprocessing requires a three-channel image and a sufficiently large NCHW destination.");
        }

        var parameters = new Image2BlobParams(
            new Scalar(
                1d / (255d * standardDeviation.Val0),
                1d / (255d * standardDeviation.Val1),
                1d / (255d * standardDeviation.Val2)),
            input.Size(),
            new Scalar(255d * mean.Val0, 255d * mean.Val1, 255d * mean.Val2),
            swapRB: false,
            depth: MatType.CV_32F,
            dataLayout: DataLayout.NCHW,
            paddingMode: ImagePaddingMode.NULL,
            borderValue: Scalar.All(0));
        using var blob = Cv2.Dnn.BlobFromImageWithParams(input, parameters);
        if (blob.Type() != MatType.CV_32FC1 || blob.Total() != elementCount)
        {
            throw new InvalidDataException(
                $"OCR preprocessing produced a {blob.Type()} tensor with {blob.Total()} values; expected {elementCount} CV_32FC1 values.");
        }

        Marshal.Copy(blob.Data, destination, 0, elementCount);
    }

    internal static Mat PrepareDetectionImage(Mat source)
    {
        if (source.Channels() != 3) return ConvertToBgr(source, 32);
        if (source.Rows % 32 == 0 && source.Cols % 32 == 0) return source;

        var result = new Mat();
        try
        {
            Cv2.CopyMakeBorder(source, result, 0, RoundUp(source.Rows, 32) - source.Rows,
                0, RoundUp(source.Cols, 32) - source.Cols, BorderTypes.Constant | BorderTypes.Isolated, Scalar.All(255));
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    internal static Mat PrepareRecognitionImage(Mat source)
    {
        if (source.Channels() == 3) return ResizeRecognitionImage(source);

        using var bgr = ConvertToBgr(source);
        return ResizeRecognitionImage(bgr);
    }

    private static Mat ResizeRecognitionImage(Mat source)
    {
        if (source.Rows <= 0 || source.Cols <= 0)
        {
            throw new InvalidDataException("OCR recognition input is empty.");
        }

        // Resize directly instead of padding to the source width first. A one-pixel-high
        // wide box would otherwise allocate a multi-million-column Mat before resizing.
        var proportionalWidth = Math.Max(
            RecognitionWidthMultiple,
            (int)Math.Ceiling(source.Cols * (double)RecognitionHeight / source.Rows));
        var resizedWidth = Math.Min(
            MaximumRecognitionWidth,
            RoundUp(proportionalWidth, RecognitionWidthMultiple));
        var result = new Mat();
        Cv2.Resize(source, result, new Size(resizedWidth, RecognitionHeight));
        return result;
    }

    private static Mat ConvertToBgr(Mat source, int multiple = 1)
    {
        var conversion = source.Channels() switch
        {
            4 => ColorConversionCodes.BGRA2BGR,
            1 => ColorConversionCodes.GRAY2BGR,
            _ => throw new ArgumentException("OCR images must have one, three, or four channels.", nameof(source))
        };
        var rows = RoundUp(source.Rows, multiple);
        var cols = RoundUp(source.Cols, multiple);
        var result = new Mat();
        try
        {
            if (rows == source.Rows && cols == source.Cols)
            {
                Cv2.CvtColor(source, result, conversion);
            }
            else
            {
                result.Create(rows, cols, MatType.MakeType(source.Depth(), 3));
                using var content = result.SubMat(new Rect(0, 0, source.Cols, source.Rows));
                Cv2.CvtColor(source, content, conversion);
                if (cols > source.Cols)
                {
                    using var right = result.ColRange(source.Cols, cols);
                    right.SetTo(Scalar.All(255));
                }
                if (rows > source.Rows)
                {
                    using var bottom = result.RowRange(source.Rows, rows);
                    bottom.SetTo(Scalar.All(255));
                }
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static Rect Clamp(Rect bounds, int maximumWidth, int maximumHeight)
    {
        var left = Math.Clamp(bounds.Left, 0, maximumWidth - 1);
        var top = Math.Clamp(bounds.Top, 0, maximumHeight - 1);
        var right = Math.Clamp(bounds.Right, left + 1, maximumWidth);
        var bottom = Math.Clamp(bounds.Bottom, top + 1, maximumHeight);
        return new Rect(left, top, right - left, bottom - top);
    }

    internal static Rect ScaleBounds(
        Rect bounds,
        int inputWidth,
        int inputHeight,
        double scaleX,
        double scaleY,
        int outputWidth,
        int outputHeight)
    {
        var leftInput = Math.Clamp(bounds.Left, 0, inputWidth - 1);
        var topInput = Math.Clamp(bounds.Top, 0, inputHeight - 1);
        var left = Math.Clamp((int)Math.Floor(leftInput * scaleX), 0, outputWidth - 1);
        var top = Math.Clamp((int)Math.Floor(topInput * scaleY), 0, outputHeight - 1);
        var rightInput = Math.Clamp(bounds.Right, 0, inputWidth);
        var bottomInput = Math.Clamp(bounds.Bottom, 0, inputHeight);
        var right = Math.Clamp((int)Math.Ceiling(rightInput * scaleX), left + 1, outputWidth);
        var bottom = Math.Clamp((int)Math.Ceiling(bottomInput * scaleY), top + 1, outputHeight);
        return new Rect(left, top, right - left, bottom - top);
    }

    private static int RoundUp(int value, int multiple) => ((value + multiple - 1) / multiple) * multiple;

    private sealed record DetectedRegion(Rect Bounds);
}
