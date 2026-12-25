using Kitopia.Desktop.Features.Imaging;
using OpenCvSharp;

namespace Kitopia.Desktop.Features.Search.Semantic;

internal static class EmbeddingGemmaImageProcessor
{
    public const int MaximumPatches = 280 * 9;
    private const int PatchSize = 16;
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

    public static (float[] Pixels, long[] Positions, int SoftTokens) Process(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ImageInputLoader.TryReadDimensions(path, out var dimensions, out var isJpeg, out var isPng))
        {
            throw new InvalidDataException($"Unable to read supported image dimensions from '{path}'.");
        }

        var (width, height) = GetTargetSize(dimensions.Width, dimensions.Height);
        Mat decoded;
        var alreadyResized = false;
        if ((long)dimensions.Width * dimensions.Height <= MaximumDecodedPixels)
        {
            decoded = DecodeRgb(path, ImreadModes.Color);
        }
        else if (isPng && (long)width * dimensions.Height <= MaximumDecodedPixels)
        {
            using var stream = File.OpenRead(path);
            decoded = ImageInputLoader.LoadPngRows(stream, width, height, cancellationToken);
            alreadyResized = true;
        }
        else if (isJpeg && ((long)dimensions.Width + 7) / 8 * (((long)dimensions.Height + 7) / 8) <= MaximumDecodedPixels)
        {
            decoded = DecodeRgb(path, ImreadModes.ReducedColor8);
        }
        else
        {
            throw new InvalidDataException($"Image '{path}' ({dimensions.Width}x{dimensions.Height}) cannot be decoded within the indexing memory budget.");
        }

        using var image = decoded;
        Mat finalImage;
        Mat? horizontal = null;
        Mat? vertical = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (alreadyResized)
            {
                finalImage = image;
            }
            else
            {
                if (checked((long)image.Rows * width) > MaximumDecodedPixels)
                {
                    throw new InvalidDataException($"Image '{path}' intermediate resize ({width}x{image.Rows}) exceeds the {MaximumDecodedPixels:N0}-pixel safety limit.");
                }
                // The official uint8 processor rounds and clips between separable resize passes.
                horizontal = new Mat(image.Rows, width, MatType.CV_8UC3);
                ImageInputLoader.ResizeHorizontalBicubicRgb(image, horizontal, width);
                cancellationToken.ThrowIfCancellationRequested();
                vertical = new Mat(height, width, MatType.CV_8UC3);
                ImageInputLoader.ResizeVerticalBicubicRgb(horizontal, vertical, height);
                finalImage = vertical;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var patchWidth = width / PatchSize;
            var patchHeight = height / PatchSize;
            var pixels = new float[MaximumPatches * PatchSize * PatchSize * 3];
            var positions = new long[MaximumPatches * 2];
            Array.Fill(positions, -1L);
            unsafe
            {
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
                            var row = (byte*)finalImage.Ptr(patchY * PatchSize + y);
                            var rowOffset = patchX * PatchSize * 3;
                            for (var x = 0; x < PatchSize; x++)
                            {
                                var offset = patch * 768 + (y * PatchSize + x) * 3;
                                var pixelOffset = rowOffset + x * 3;
                                pixels[offset] = row[pixelOffset] / 255f;
                                pixels[offset + 1] = row[pixelOffset + 1] / 255f;
                                pixels[offset + 2] = row[pixelOffset + 2] / 255f;
                            }
                        }
                    }
                }
            }
            return (pixels, positions, patchWidth * patchHeight / (PoolingSize * PoolingSize));
        }
        finally
        {
            vertical?.Dispose();
            horizontal?.Dispose();
        }
    }

    private static Mat DecodeRgb(string path, ImreadModes mode)
    {
        var image = ImageInputLoader.DecodeImage(path, mode);
        try
        {
            Cv2.CvtColor(image, image, ColorConversionCodes.BGR2RGB);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }
}
