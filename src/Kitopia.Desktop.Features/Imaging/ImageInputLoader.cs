using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using Hjg.Pngcs;
using OpenCvSharp;
using Size = OpenCvSharp.Size;

namespace Kitopia.Desktop.Features.Imaging;

/// <summary>
/// Loads images for indexing without allowing compressed files to turn into unbounded
/// OpenCV and ONNX tensors.
/// </summary>
internal static class ImageInputLoader
{
    public const int MaximumEmbeddingPixels = 4 * 1024 * 1024;
    // PaddleOCR detector workspace grows with the complete image area. One megapixel is enough
    // for document text while keeping a single inference bounded on CPU runtimes that retain
    // dynamic-shape buffers internally.
    public const int MaximumOcrPixels = 1024 * 1024;

    private const long MaximumDecodedPixels = 64L * 1024 * 1024;
    private const long MaximumEncodedBytes = 128L * 1024 * 1024;
    private const int HeaderProbeBytes = 1024 * 1024;
    private const ulong GifSignatureMask = 0x0000_FFFF_FFFF_FFFFUL;
    private const ulong Gif87aSignatureLittleEndian = 0x0000_6137_3846_4947UL;
    private const ulong Gif89aSignatureLittleEndian = 0x0000_6139_3846_4947UL;
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    public static Mat LoadBgr(string path, int maximumPixels, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumPixels, 1);
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryReadDimensions(path, out var dimensions, out var isJpeg, out var isPng))
        {
            throw new InvalidDataException($"Unable to read supported image dimensions from '{path}'.");
        }

        if ((long)dimensions.Width * dimensions.Height > MaximumDecodedPixels && !isJpeg)
        {
            var scale = Math.Sqrt(maximumPixels / ((double)dimensions.Width * dimensions.Height));
            var width = Math.Max(1, (int)Math.Floor(dimensions.Width * scale));
            var height = Math.Max(1, (int)Math.Floor(dimensions.Height * scale));
            if ((long)width * height > maximumPixels)
            {
                if (width >= height) width = maximumPixels / height;
                else height = maximumPixels / width;
            }
            if (!isPng || (long)width * dimensions.Height > MaximumDecodedPixels)
                throw new InvalidDataException(
                    $"Image '{path}' is too large for bounded indexing ({dimensions.Width}x{dimensions.Height}).");
            using var stream = File.OpenRead(path);
            using var rgb = LoadPngRows(stream, width, height, cancellationToken);
            var bgr = new Mat();
            try
            {
                Cv2.CvtColor(rgb, bgr, ColorConversionCodes.RGB2BGR);
                return bgr;
            }
            catch
            {
                bgr.Dispose();
                throw;
            }
        }

        var readMode = SelectReadMode(isJpeg, dimensions, maximumPixels);
        if (isJpeg && EstimateDecodedPixels(dimensions, readMode) >= MaximumDecodedPixels)
        {
            throw new InvalidDataException(
                $"Image '{path}' is too large for bounded decoding ({dimensions.Width}x{dimensions.Height}).");
        }

        Mat image;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                   FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, useAsync: false))
            image = DecodeImage(stream, readMode);

        try
        {
            var resized = ResizeToMaximumPixels(image, maximumPixels);
            if (resized is null)
            {
                return image;
            }

            image.Dispose();
            return resized;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    internal static Mat DecodeImage(FileStream stream, ImreadModes mode, string? expectedHash = null)
    {
        var path = stream.Name;
        var length = stream.Length;
        if (length <= 0)
            throw new InvalidDataException($"Unable to decode empty image '{path}'.");
        if (length > MaximumEncodedBytes)
            throw new InvalidDataException(
                $"Image '{path}' ({length:N0} bytes) exceeds the {MaximumEncodedBytes:N0}-byte safety limit.");

        // Read directly into OpenCV's input buffer. Its path overload can lose Unicode on Windows.
        using var encoded = new Mat(1, (int)length, MatType.CV_8UC1);
        var bytes = encoded.AsSpan<byte>();
        stream.ReadExactly(bytes);
        if (expectedHash is not null && Convert.ToHexString(SHA256.HashData(bytes)) != expectedHash)
            throw new IOException($"Image '{path}' changed before shared inference.");
        var image = Cv2.ImDecode(encoded, mode);
        if (image.Empty())
        {
            image.Dispose();
            throw new InvalidDataException($"Unable to decode image '{path}'.");
        }

        try
        {
            var pixels = checked((long)image.Rows * image.Cols);
            if (pixels > MaximumDecodedPixels)
            {
                throw new InvalidDataException(
                    $"Decoded image '{path}' exceeds the {MaximumDecodedPixels:N0}-pixel safety limit.");
            }

            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Returns an owned resized image only when a resize is needed; callers keep the source
    /// alive when this returns null.
    /// </summary>
    public static Mat? ResizeToMaximumPixels(Mat source, int maximumPixels)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumPixels, 1);
        if (source.Empty())
        {
            return null;
        }

        var pixels = checked((long)source.Rows * source.Cols);
        if (pixels <= maximumPixels)
        {
            return null;
        }

        var scale = Math.Sqrt(maximumPixels / (double)pixels);
        var width = Math.Max(1, (int)Math.Floor(source.Cols * scale));
        var height = Math.Max(1, (int)Math.Floor(source.Rows * scale));
        while ((long)width * height > maximumPixels)
        {
            if (width >= height)
            {
                width--;
            }
            else
            {
                height--;
            }
        }

        var result = new Mat();
        Cv2.Resize(source, result, new Size(width, height), 0d, 0d, InterpolationFlags.Area);
        return result;
    }

    internal static bool TryReadDimensions(string path, out Size size) =>
        TryReadDimensions(path, out size, out _, out _);

    internal static bool TryReadDimensions(string path, out Size size, out bool isJpeg, out bool isPng)
    {
        size = default;
        isJpeg = false;
        isPng = false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: false);
            return TryReadDimensions(stream, out size, out isJpeg, out isPng);
        }
        catch (Exception exception) when (exception is IOException
                                         or UnauthorizedAccessException
                                         or NotSupportedException
                                         or ArgumentException
                                         or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static bool TryReadDimensions(FileStream stream, out Size size, out bool isJpeg, out bool isPng)
    {
        size = default;
        isJpeg = false;
        isPng = false;
        try
        {
            Span<byte> signature = stackalloc byte[12];
            if (stream.Length < signature.Length)
            {
                return false;
            }

            stream.ReadExactly(signature);
            if (signature[..8].SequenceEqual(PngSignature))
            {
                isPng = true;
                stream.Position = 0;
                return TryReadPngDimensions(stream, out size);
            }

            if (signature[0] == (byte)'G')
            {
                var gifSignature = BinaryPrimitives.ReadUInt64LittleEndian(signature) & GifSignatureMask;
                if (gifSignature == Gif87aSignatureLittleEndian || gifSignature == Gif89aSignatureLittleEndian)
                {
                    var width = BinaryPrimitives.ReadUInt16LittleEndian(signature[6..8]);
                    var height = BinaryPrimitives.ReadUInt16LittleEndian(signature[8..10]);
                    return TryCreateSize(width, height, out size);
                }
            }

            stream.Position = 0;
            if (signature[0] == 0xFF && signature[1] == 0xD8)
            {
                isJpeg = true;
                return TryReadJpegDimensions(stream, out size);
            }

            if (signature[0] == (byte)'B' && signature[1] == (byte)'M')
            {
                return TryReadBmpDimensions(stream, out size);
            }

            return signature[..4].SequenceEqual("RIFF"u8)
                   && signature[8..12].SequenceEqual("WEBP"u8)
                   && TryReadWebpDimensions(stream, out size);
        }
        finally
        {
            stream.Position = 0;
        }
    }

    internal static Mat LoadPngRows(Stream stream, int targetWidth, int targetHeight, CancellationToken cancellationToken,
        string? expectedHash = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(targetWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(targetHeight, 1);
        PngReader? reader = null;
        Mat? resized = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (expectedHash is not null)
            {
                // Streamed PNGs have no encoded Mat and no encoded byte limit. Bound cancellation latency.
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                Span<byte> buffer = stackalloc byte[16384];
                int read;
                while ((read = stream.Read(buffer)) != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hash.AppendData(buffer[..read]);
                }
                if (Convert.ToHexString(hash.GetHashAndReset()) != expectedHash)
                    throw new IOException("PNG changed before shared inference.");
                stream.Position = 0;
            }
            reader = new PngReader(stream) { ShouldCloseStream = false, MaxTotalBytesRead = stream.Length };
            reader.SetUnpackedMode(true);
            var info = reader.ImgInfo;
            if (reader.IsInterlaced()
                || info.Cols <= 0
                || info.Rows <= 0
                || info.Cols > MaximumDecodedPixels
                || (long)targetWidth * info.Rows > MaximumDecodedPixels)
                throw new InvalidDataException($"PNG ({info.Cols}x{info.Rows}) cannot be streamed within the indexing memory budget (interlaced: {reader.IsInterlaced()}).");
            resized = new Mat(info.Rows, targetWidth, MatType.CV_8UC3);
            var needsResize = info.Cols != targetWidth;
            var needsConversion = info.Indexed || info.Greyscale || info.Alpha;
            var rgb = needsConversion && needsResize ? new byte[info.Cols * 3] : null;
            var weights = needsResize ? BuildBicubicWeights(info.Cols, targetWidth) : default;
            var palette = info.Indexed ? reader.GetMetadata().GetPLTE() : null;
            if (info.Indexed && palette is null)
                throw new InvalidDataException("Indexed PNG is missing a PLTE chunk.");
            var paletteCount = palette?.GetNentries() ?? 0;
            var maximumSample = (1 << Math.Min(8, info.BitDepth)) - 1;
            // Consume the decoder's row before it is reused; only non-RGB resizing needs a scratch row.
            var output = resized.AsSpan<byte>();
            for (var row = 0; row < info.Rows; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var samples = reader.ReadRowByte(row).ScanlineB;
                var target = output.Slice(row * targetWidth * 3, targetWidth * 3);
                if (needsConversion)
                {
                    var destination = needsResize ? rgb.AsSpan() : target;
                    for (var column = 0; column < info.Cols; column++)
                    {
                        var offset = column * info.Channels;
                        var pixel = destination.Slice(column * 3, 3);
                        if (info.Indexed)
                        {
                            var paletteIndex = samples[offset];
                            if (paletteIndex >= paletteCount)
                                throw new InvalidDataException($"Indexed PNG palette index {paletteIndex} is out of range.");
                            var color = palette!.GetEntry(paletteIndex);
                            pixel[0] = (byte)(color >> 16);
                            pixel[1] = (byte)(color >> 8);
                            pixel[2] = (byte)color;
                        }
                        else if (info.Greyscale) pixel.Fill((byte)(samples[offset] * 255 / maximumSample));
                        else samples.AsSpan(offset, 3).CopyTo(pixel);
                    }
                }
                if (needsResize)
                {
                    unsafe
                    {
                        fixed (byte* source = rgb ?? samples)
                        fixed (byte* destination = target)
                            ResizeHorizontalRow(source, destination, weights.Starts!, weights.Weights!);
                    }
                }
                else if (!needsConversion) samples.AsSpan(0, target.Length).CopyTo(target);
            }
            reader.End();
            reader = null;
            cancellationToken.ThrowIfCancellationRequested();
            if (targetHeight == info.Rows)
            {
                return resized;
            }
            var result = new Mat(targetHeight, targetWidth, MatType.CV_8UC3);
            try
            {
                ResizeVerticalBicubicRgb(resized, result, targetHeight);
                resized.Dispose();
                resized = null;
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }
        catch (PngjException exception)
        {
            resized?.Dispose();
            throw new InvalidDataException("Unable to stream the PNG image.", exception);
        }
        catch
        {
            resized?.Dispose();
            throw;
        }
        finally
        {
            if (reader is not null)
            {
                try { reader.End(); }
                catch (PngjException) { }
            }
        }
    }

    internal static void ResizeHorizontalBicubicRgb(Mat source, Mat destination, int targetWidth,
        int maxWorkers = 1, CancellationToken cancellationToken = default)
    {
        var sourceWidth = source.Cols;
        var height = source.Rows;
        if (sourceWidth == targetWidth)
        {
            source.CopyTo(destination);
            return;
        }

        var (starts, weights) = BuildBicubicWeights(sourceWidth, targetWidth);
        // Partition by row, not by tap: preserve the reference processor's summation order.
        var workers = (long)height * Math.Max(sourceWidth, targetWidth) < 262144
            ? 1 : Math.Clamp(maxWorkers, 1, Math.Min(4, height));
        if (workers == 1) ResizeRows(0);
        else Parallel.For(0, workers, new ParallelOptions
        {
            CancellationToken = cancellationToken, MaxDegreeOfParallelism = workers
        }, ResizeRows);

        unsafe void ResizeRows(int partition)
        {
            var end = height * (partition + 1) / workers;
            for (var y = height * partition / workers; y < end; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ResizeHorizontalRow((byte*)source.Ptr(y), (byte*)destination.Ptr(y), starts, weights);
            }
        }
    }

    private static unsafe void ResizeHorizontalRow(byte* srcRow, byte* dstRow, int[] starts, double[][] weights)
    {
        for (var x = 0; x < starts.Length; x++)
        {
            var start = starts[x] * 3;
            var kernel = weights[x];
            double r = 0, g = 0, b = 0;
            for (var k = 0; k < kernel.Length; k++)
            {
                var w = kernel[k];
                var offset = start + k * 3;
                r += srcRow[offset] * w;
                g += srcRow[offset + 1] * w;
                b += srcRow[offset + 2] * w;
            }
            var dstOffset = x * 3;
            dstRow[dstOffset] = ClampToByte(r);
            dstRow[dstOffset + 1] = ClampToByte(g);
            dstRow[dstOffset + 2] = ClampToByte(b);
        }
    }

    internal static void ResizeVerticalBicubicRgb(Mat source, Mat destination, int targetHeight)
    {
        var width = source.Cols;
        var sourceHeight = source.Rows;
        if (sourceHeight == targetHeight)
        {
            source.CopyTo(destination);
            return;
        }

        var (starts, weights) = BuildBicubicWeights(sourceHeight, targetHeight);
        var channelsLength = width * 3;
        var accum = new double[channelsLength];
        unsafe
        {
            for (var y = 0; y < targetHeight; y++)
            {
                Array.Clear(accum);
                var start = starts[y];
                var kernel = weights[y];
                for (var k = 0; k < kernel.Length; k++)
                {
                    var w = kernel[k];
                    var srcRow = (byte*)source.Ptr(start + k);
                    var i = 0;
                    if (Avx.IsSupported && Sse41.IsSupported)
                    {
                        // Widen four adjacent channels without changing tap order or rounding.
                        var weight = Vector256.Create(w);
                        for (; i <= channelsLength - 4; i += 4)
                        {
                            var values = Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(srcRow + i));
                            var sum = Vector256.LoadUnsafe(ref accum[i]) + values * weight;
                            sum.StoreUnsafe(ref accum[i]);
                        }
                    }
                    for (; i < channelsLength; i++) accum[i] += srcRow[i] * w;
                }
                var dstRow = (byte*)destination.Ptr(y);
                for (var i = 0; i < channelsLength; i++)
                {
                    dstRow[i] = ClampToByte(accum[i]);
                }
            }
        }
    }

    private static (int[] Starts, double[][] Weights) BuildBicubicWeights(int sourceSize, int targetSize)
    {
        var scale = (double)sourceSize / targetSize;
        var filterScale = Math.Max(1.0, scale);
        var support = 2.0 * filterScale;
        var invScale = 1.0 / filterScale;

        var starts = new int[targetSize];
        var weights = new double[targetSize][];
        for (var i = 0; i < targetSize; i++)
        {
            var center = (i + 0.5) * scale;
            var start = (int)Math.Max(0.0, Math.Floor(center - support + 0.5));
            var end = (int)Math.Min((double)sourceSize, Math.Floor(center + support + 0.5));
            var count = Math.Max(1, end - start);
            var kernel = new double[count];
            var sum = 0.0;
            for (var k = 0; k < count; k++)
            {
                var x = Math.Abs(((start + k) + 0.5 - center) * invScale);
                double w = 0.0;
                if (x < 1.0)
                    w = ((1.5 * x - 2.5) * x) * x + 1.0;
                else if (x < 2.0)
                    w = (((-0.5 * x + 2.5) * x) - 4.0) * x + 2.0;
                kernel[k] = w;
                sum += w;
            }
            if (sum != 0.0)
            {
                var invSum = 1.0 / sum;
                for (var k = 0; k < count; k++)
                    kernel[k] *= invSum;
            }
            starts[i] = start;
            weights[i] = kernel;
        }
        return (starts, weights);
    }

    private static byte ClampToByte(double value) =>
        value <= 0.0 ? (byte)0 : value >= 255.0 ? (byte)255 : (byte)(value + 0.5);

    private static ImreadModes SelectReadMode(bool isJpeg, Size dimensions, int maximumPixels)
    {
        if (!isJpeg || dimensions.Width <= 0 || dimensions.Height <= 0)
        {
            return ImreadModes.Color;
        }

        var pixels = (long)dimensions.Width * dimensions.Height;
        var limit = (long)maximumPixels;
        return pixels > limit * 16
            ? ImreadModes.ReducedColor8
            : pixels > limit * 4
                ? ImreadModes.ReducedColor4
                : pixels > limit
                    ? ImreadModes.ReducedColor2
                    : ImreadModes.Color;
    }

    private static long EstimateDecodedPixels(Size dimensions, ImreadModes mode)
    {
        var divisor = mode switch
        {
            ImreadModes.ReducedColor2 => 2,
            ImreadModes.ReducedColor4 => 4,
            ImreadModes.ReducedColor8 => 8,
            _ => 1
        };
        var width = ((long)dimensions.Width + divisor - 1) / divisor;
        var height = ((long)dimensions.Height + divisor - 1) / divisor;
        return checked(width * height);
    }

    private static bool TryReadPngDimensions(FileStream stream, out Size size)
    {
        size = default;
        Span<byte> header = stackalloc byte[24];
        if (stream.Length < header.Length)
        {
            return false;
        }

        stream.ReadExactly(header);
        if (!header[..8].SequenceEqual(PngSignature)
            || !header[12..16].SequenceEqual("IHDR"u8))
        {
            return false;
        }

        var width = BinaryPrimitives.ReadUInt32BigEndian(header[16..20]);
        var height = BinaryPrimitives.ReadUInt32BigEndian(header[20..24]);
        return TryCreateSize(width, height, out size);
    }

    private static bool TryReadBmpDimensions(FileStream stream, out Size size)
    {
        size = default;
        Span<byte> header = stackalloc byte[26];
        if (stream.Length < header.Length)
        {
            return false;
        }

        stream.ReadExactly(header);
        if (header[0] != (byte)'B' || header[1] != (byte)'M')
        {
            return false;
        }

        var width = BinaryPrimitives.ReadInt32LittleEndian(header[18..22]);
        var height = Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(header[22..26]));
        return width > 0 && height <= int.MaxValue && TryCreateSize((uint)width, (uint)height, out size);
    }

    private static bool TryReadJpegDimensions(FileStream stream, out Size size)
    {
        size = default;
        if (stream.Length < 4 || stream.ReadByte() != 0xFF || stream.ReadByte() != 0xD8)
        {
            return false;
        }

        while (stream.Position < Math.Min(stream.Length, HeaderProbeBytes))
        {
            if (ReadNextJpegMarker(stream) is not { } marker)
            {
                return false;
            }

            if (marker == 0xD8)
            {
                // Some camera/MJPEG files contain a second SOI marker before the
                // actual frame header. Keep scanning for the first valid SOF.
                continue;
            }

            if (marker is 0xD9 or 0xDA)
            {
                return false;
            }

            if (marker is >= 0xD0 and <= 0xD7 or 0x01)
            {
                continue;
            }

            var high = stream.ReadByte();
            var low = stream.ReadByte();
            var segmentLength = high < 0 || low < 0 ? 0 : (high << 8) | low;
            if (segmentLength < 2 || stream.Position + segmentLength - 2 > stream.Length)
            {
                return false;
            }

            if (IsJpegStartOfFrame(marker))
            {
                if (segmentLength < 7 || stream.ReadByte() < 0)
                {
                    return false;
                }

                var frameHeight = (stream.ReadByte() << 8) | stream.ReadByte();
                var frameWidth = (stream.ReadByte() << 8) | stream.ReadByte();
                return frameWidth > 0 && frameHeight > 0
                       && TryCreateSize((uint)frameWidth, (uint)frameHeight, out size);
            }

            stream.Position += segmentLength - 2;
        }

        return false;
    }

    private static bool TryReadWebpDimensions(FileStream stream, out Size size)
    {
        size = default;
        Span<byte> header = stackalloc byte[30];
        if (stream.Length < 30)
        {
            return false;
        }

        stream.ReadExactly(header);
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[8..12].SequenceEqual("WEBP"u8))
        {
            return false;
        }

        if (header[12..16].SequenceEqual("VP8X"u8))
        {
            var width = 1u + (uint)(header[24] | header[25] << 8 | header[26] << 16);
            var height = 1u + (uint)(header[27] | header[28] << 8 | header[29] << 16);
            return TryCreateSize((uint)width, (uint)height, out size);
        }

        if (header[12..16].SequenceEqual("VP8L"u8) && header[20] == 0x2F)
        {
            var width = 1u + (uint)(header[21] | (header[22] & 0x3F) << 8);
            var height = 1u + (uint)((header[22] >> 6 & 0x03) | header[23] << 2 | (header[24] & 0x0F) << 10);
            return TryCreateSize(width, height, out size);
        }

        if (!header[12..16].SequenceEqual("VP8 "u8))
        {
            return false;
        }

        var chunkLength = BinaryPrimitives.ReadUInt32LittleEndian(header[16..20]);
        var probeLength = (int)Math.Min(chunkLength, HeaderProbeBytes - 20);
        if (probeLength < 10 || stream.Length < 20 + probeLength)
        {
            return false;
        }

        var payload = new byte[probeLength];
        stream.Position = 20;
        stream.ReadExactly(payload);
        for (var index = 0; index + 9 < payload.Length; index++)
        {
            if (payload[index] is not 0x9D || payload[index + 1] != 0x01 || payload[index + 2] != 0x2A)
            {
                continue;
            }

            var width = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(index + 3, 2)) & 0x3FFF;
            var height = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(index + 5, 2)) & 0x3FFF;
            return TryCreateSize((uint)width, (uint)height, out size);
        }

        return false;
    }

    private static int? ReadNextJpegMarker(FileStream stream)
    {
        int value;
        do
        {
            value = stream.ReadByte();
        } while (value >= 0 && value != 0xFF);

        if (value < 0)
        {
            return null;
        }

        do
        {
            value = stream.ReadByte();
        } while (value == 0xFF);

        return value <= 0 ? null : value;
    }

    private static bool IsJpegStartOfFrame(int marker) =>
        marker is >= 0xC0 and <= 0xC3
            or >= 0xC5 and <= 0xC7
            or >= 0xC9 and <= 0xCB
            or >= 0xCD and <= 0xCF;

    private static bool TryCreateSize(uint width, uint height, out Size size)
    {
        size = default;
        if (width is 0 or > int.MaxValue || height is 0 or > int.MaxValue)
        {
            return false;
        }

        size = new Size((int)width, (int)height);
        return true;
    }
}
