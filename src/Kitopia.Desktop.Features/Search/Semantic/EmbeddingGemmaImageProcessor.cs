using Kitopia.Desktop.Features.Imaging;
using Kitopia.Desktop.Features.Services.Config;
using OpenCvSharp;

namespace Kitopia.Desktop.Features.Search.Semantic;

internal static class EmbeddingGemmaImageProcessor
{
    public const int MaximumPatches = 280 * 9;
    private const int PatchSize = 16;
    public const int PixelCount = MaximumPatches * PatchSize * PatchSize * 3;
    public const int PositionCount = MaximumPatches * 2;
    private const int PoolingSize = 3;
    private const long MaximumDecodedPixels = 64L * 1024 * 1024;

    internal static (int Width, int Height) GetTargetSize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        const int multiple = PatchSize * PoolingSize;
        var factor = Math.Sqrt(MaximumPatches * PatchSize * PatchSize / ((double)width * height));
        var targetHeight = (int)Math.Floor(factor * height / multiple) * multiple;
        var targetWidth = (int)Math.Floor(factor * width / multiple) * multiple;
        const int maximumSide = 280 * multiple;
        if (targetHeight == 0)
        {
            targetHeight = multiple;
            targetWidth = Math.Min((int)Math.Floor((double)width / height) * multiple, maximumSide);
        }
        else if (targetWidth == 0)
        {
            targetWidth = multiple;
            targetHeight = Math.Min((int)Math.Floor((double)height / width) * multiple, maximumSide);
        }
        return (targetWidth, targetHeight);
    }

    public static int Process(string path, Span<float> pixels, Span<long> positions,
        CancellationToken cancellationToken = default, string? expectedHash = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNotEqual(pixels.Length, PixelCount);
        ArgumentOutOfRangeException.ThrowIfNotEqual(positions.Length, PositionCount);
        // Probe and decode the same open file even if its path is replaced while indexing.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            expectedHash is null ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read);
        if (!ImageInputLoader.TryReadDimensions(stream, out var dimensions, out var isJpeg, out var isPng))
        {
            throw new InvalidDataException($"Unable to read supported image dimensions from '{path}'.");
        }

        var (width, height) = GetTargetSize(dimensions.Width, dimensions.Height);
        Mat decoded;
        var alreadyResized = false;
        if ((long)dimensions.Width * dimensions.Height <= MaximumDecodedPixels)
        {
            decoded = ImageInputLoader.DecodeImage(stream, ImreadModes.Color, expectedHash);
        }
        else if (isPng && (long)width * dimensions.Height <= MaximumDecodedPixels)
        {
            decoded = ImageInputLoader.LoadPngRows(stream, width, height, cancellationToken, expectedHash);
            alreadyResized = true;
        }
        else if (isJpeg && ((long)dimensions.Width + 7) / 8 * (((long)dimensions.Height + 7) / 8) <= MaximumDecodedPixels)
        {
            decoded = ImageInputLoader.DecodeImage(stream, ImreadModes.ReducedColor8, expectedHash);
        }
        else
        {
            throw new InvalidDataException($"Image '{path}' ({dimensions.Width}x{dimensions.Height}) cannot be decoded within the indexing memory budget.");
        }

        using var image = decoded;
        var finalImage = image;
        Mat? horizontal = null;
        Mat? vertical = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!alreadyResized)
            {
                if (checked((long)image.Rows * width) > MaximumDecodedPixels)
                {
                    throw new InvalidDataException($"Image '{path}' intermediate resize ({width}x{image.Rows}) exceeds the {MaximumDecodedPixels:N0}-pixel safety limit.");
                }
                // The official uint8 processor rounds and clips between separable resize passes.
                if (image.Cols != width)
                {
                    horizontal = new Mat(image.Rows, width, MatType.CV_8UC3);
                    var cpuPercent = Math.Clamp(ConfigManger.Config?.indexingMaximumCpuUsagePercent ?? 50, 1, 100);
                    ImageInputLoader.ResizeHorizontalBicubicRgb(image, horizontal, width,
                        Environment.ProcessorCount * cpuPercent / 100, cancellationToken);
                    finalImage = horizontal;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (image.Rows != height)
                {
                    vertical = new Mat(height, width, MatType.CV_8UC3);
                    ImageInputLoader.ResizeVerticalBicubicRgb(finalImage, vertical, height);
                    finalImage = vertical;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var patchWidth = width / PatchSize;
            var patchHeight = height / PatchSize;
            var patches = patchWidth * patchHeight;
            pixels[(patches * 768)..].Clear();
            positions[(patches * 2)..].Fill(-1L);
            // The streaming PNG reader supplies RGB; OpenCV supplies BGR. Swap only when packing.
            var red = alreadyResized ? 0 : 2;
            var blue = 2 - red;
            unsafe
            {
                var data = (byte*)finalImage.Data;
                var stride = finalImage.Step();
                for (var patchY = 0; patchY < patchHeight; patchY++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    for (var patchX = 0; patchX < patchWidth; patchX++)
                    {
                        var patch = patchY * patchWidth + patchX;
                        positions[patch * 2] = patchX;
                        positions[patch * 2 + 1] = patchY;
                        for (var y = 0; y < PatchSize; y++)
                        {
                            var row = data + (patchY * PatchSize + y) * stride + patchX * PatchSize * 3;
                            for (var x = 0; x < PatchSize; x++)
                            {
                                var offset = patch * 768 + (y * PatchSize + x) * 3;
                                var pixelOffset = x * 3;
                                pixels[offset] = row[pixelOffset + red] / 255f;
                                pixels[offset + 1] = row[pixelOffset + 1] / 255f;
                                pixels[offset + 2] = row[pixelOffset + blue] / 255f;
                            }
                        }
                    }
                }
            }
            return patches / (PoolingSize * PoolingSize);
        }
        finally
        {
            vertical?.Dispose();
            horizontal?.Dispose();
        }
    }
}
