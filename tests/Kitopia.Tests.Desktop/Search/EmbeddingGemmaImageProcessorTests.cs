using System.Buffers.Binary;
using Hjg.Pngcs;
using Kitopia.Desktop.Features.Imaging;
using Kitopia.Desktop.Features.Search.Semantic;
using OpenCvSharp;

namespace KitopiaTest.Search;

[TestClass]
public sealed class EmbeddingGemmaImageProcessorTests
{
    [TestMethod]
    public void ResizeHorizontalBicubicRgb_ParallelPartitions_MatchSerialOnStridedOddRows()
    {
        using var image = new Mat(515, 1025, MatType.CV_8UC3);
        Cv2.Randu(image, Scalar.All(0), Scalar.All(256));
        using var roi = image.SubMat(new Rect(1, 1, 1023, 513));
        using var expected = new Mat(roi.Rows, 641, roi.Type());
        using var actual = new Mat(roi.Rows, 641, roi.Type());
        ImageInputLoader.ResizeHorizontalBicubicRgb(roi, expected, 641);
        ImageInputLoader.ResizeHorizontalBicubicRgb(roi, actual, 641, 4);
        Assert.AreEqual(0d, Cv2.Norm(expected, actual, NormTypes.L1));
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            ImageInputLoader.ResizeHorizontalBicubicRgb(roi, actual, 641, 4, new CancellationToken(true)));
    }

    [TestMethod]
    [DataRow(false, false, false, 8)]
    [DataRow(true, false, false, 8)]
    [DataRow(false, true, false, 8)]
    [DataRow(true, true, false, 8)]
    [DataRow(false, false, true, 8)]
    [DataRow(false, true, false, 1)]
    [DataRow(false, true, false, 2)]
    [DataRow(false, true, false, 4)]
    [DataRow(false, false, false, 16)]
    [DataRow(true, false, false, 16)]
    [DataRow(false, true, false, 16)]
    public void LoadPngRows_Streaming_MatchesFullImageHorizontalResize(bool alpha, bool grayscale, bool indexed, int bitDepth)
    {
        const int width = 257;
        const int height = 129;
        var pngBytes = CreateTestPng(width, height, bitDepth, alpha, grayscale, indexed);
        using var fullBgr = Cv2.ImDecode(pngBytes, ImreadModes.Color);
        using var fullRgb = new Mat();
        Cv2.CvtColor(fullBgr, fullRgb, ColorConversionCodes.BGR2RGB);
        using var expected = new Mat(height, 80, MatType.CV_8UC3);
        ImageInputLoader.ResizeHorizontalBicubicRgb(fullRgb, expected, 80);

        using var stream = new MemoryStream(pngBytes);
        using var actual = ImageInputLoader.LoadPngRows(stream, 80, height, CancellationToken.None);

        Assert.AreEqual(expected.Size(), actual.Size());
        Assert.AreEqual(MatType.CV_8UC3, actual.Type());
        var tolerance = bitDepth == 16 ? 1 : 0;
        var rows = expected.Rows;
        var cols = expected.Cols;
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < cols; column++)
            {
                var expectedPixel = expected.At<Vec3b>(row, column);
                var actualPixel = actual.At<Vec3b>(row, column);
                Assert.IsTrue(Math.Abs(expectedPixel.Item0 - actualPixel.Item0) <= tolerance
                              && Math.Abs(expectedPixel.Item1 - actualPixel.Item1) <= tolerance
                              && Math.Abs(expectedPixel.Item2 - actualPixel.Item2) <= tolerance,
                    $"Pixel {column}, {row}: expected {expectedPixel}, actual {actualPixel}");
            }
        }
    }

    [TestMethod]
    [DataRow(8192, 8193, 256)]
    [DataRow(65536, 1025, 266)]
    public void Process_PngOver64MegapixelsWithJpegExtension_ReturnsBoundedTensor(int width, int height, int expectedSoftTokens)
    {
        var path = Path.Combine(Path.GetTempPath(), $"KitopiaLargeImage_{Guid.NewGuid():N}.jpg");
        try
        {
            using (var stream = File.Create(path))
            {
                var writer = new PngWriter(stream, new Hjg.Pngcs.ImageInfo(width, height, 8, false));
                var row = new byte[width * 3];
                for (var column = 0; column < width; column++)
                {
                    row[column * 3] = 255;
                    row[column * 3 + 1] = 64;
                    row[column * 3 + 2] = 128;
                }
                for (var index = 0; index < height; index++) writer.WriteRowByte(row, index);
                writer.End();
            }

            var pixels = new float[EmbeddingGemmaImageProcessor.PixelCount];
            var positions = new long[EmbeddingGemmaImageProcessor.PositionCount];
            Assert.ThrowsExactly<IOException>(() =>
                EmbeddingGemmaImageProcessor.Process(path, pixels, positions, expectedHash: "stale"));
            using var input = File.OpenRead(path);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input));
            var softTokens = EmbeddingGemmaImageProcessor.Process(path, pixels, positions, expectedHash: hash);

            Assert.AreEqual(expectedSoftTokens, softTokens);
            Assert.HasCount(EmbeddingGemmaImageProcessor.MaximumPatches * 768, pixels);
            Assert.HasCount(EmbeddingGemmaImageProcessor.MaximumPatches * 2, positions);
            for (var offset = 0; offset < softTokens * 9 * 768; offset += 3)
            {
                Assert.AreEqual(1f, pixels[offset]);
                Assert.AreEqual(64 / 255f, pixels[offset + 1]);
                Assert.AreEqual(128 / 255f, pixels[offset + 2]);
            }
            Assert.IsTrue(pixels.AsSpan(softTokens * 9 * 768).IndexOfAnyExcept(0f) < 0);
            Assert.IsTrue(positions.AsSpan(softTokens * 9 * 2).IndexOfAnyExcept(-1L) < 0);
            using var ocrImage = ImageInputLoader.LoadBgr(path, ImageInputLoader.MaximumOcrPixels);
            Assert.IsTrue((long)ocrImage.Rows * ocrImage.Cols <= ImageInputLoader.MaximumOcrPixels);
            Assert.AreEqual(new Vec3b(128, 64, 255), ocrImage.At<Vec3b>(0, 0));
            using var singlePixel = ImageInputLoader.LoadBgr(path, 1);
            Assert.AreEqual(1L, singlePixel.Total());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void Process_JpegOver64Megapixels_UsesReducedDecodeAndReturnsBoundedTensor()
    {
        var path = Path.Combine(Path.GetTempPath(), $"KitopiaLargeImage_{Guid.NewGuid():N}.jpg");
        try
        {
            using (var source = new Mat(8193, 8193, MatType.CV_8UC3, new Scalar(192, 128, 64)))
            {
                Cv2.ImEncode(".jpg", source, out var bytes);
                File.WriteAllBytes(path, bytes);
            }

            var pixels = new float[EmbeddingGemmaImageProcessor.PixelCount];
            var positions = new long[EmbeddingGemmaImageProcessor.PositionCount];
            var softTokens = EmbeddingGemmaImageProcessor.Process(path, pixels, positions);

            Assert.AreEqual(256, softTokens);
            Assert.HasCount(EmbeddingGemmaImageProcessor.MaximumPatches * 768, pixels);
            Assert.HasCount(EmbeddingGemmaImageProcessor.MaximumPatches * 2, positions);
            Assert.AreEqual(64 / 255f, pixels[0], 2 / 255f);
            Assert.AreEqual(128 / 255f, pixels[1], 2 / 255f);
            Assert.AreEqual(192 / 255f, pixels[2], 2 / 255f);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void LoadPngRows_InterlacedOrExcessiveIntermediate_RejectsBeforeDecoding()
    {
        var normalPng = CreateSimpleRgbPng(8, 8);
        var interlacedPng = (byte[])normalPng.Clone();
        // Set IHDR interlace byte (offset 8 signature + 4 length + 4 "IHDR" + 12 header fields = 28) and update CRC32.
        interlacedPng[28] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(interlacedPng.AsSpan(29, 4), ComputeCrc32(interlacedPng.AsSpan(12, 17)));

        using var stream = new MemoryStream(interlacedPng);
        Assert.ThrowsExactly<InvalidDataException>(() =>
            ImageInputLoader.LoadPngRows(stream, 8, 8, CancellationToken.None));

        using var normalStream = new MemoryStream(normalPng);
        Assert.ThrowsExactly<InvalidDataException>(() =>
            ImageInputLoader.LoadPngRows(normalStream, int.MaxValue, 8, CancellationToken.None));
    }

    [TestMethod]
    public void LoadPngRows_Canceled_StopsWithoutClosingCallerStream()
    {
        using var stream = new MemoryStream(CreateSimpleRgbPng(8, 8));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            ImageInputLoader.LoadPngRows(stream, 8, 8, cancellation.Token));
        Assert.IsTrue(stream.CanRead);
    }

    [TestMethod]
    public void LoadPngRows_CancelDuringSharedHash_StopsBeforeReadingWholeStream()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancelOnReadStream(cancellation);
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            ImageInputLoader.LoadPngRows(stream, 10, 10, cancellation.Token, "stale"));
        Assert.IsTrue(stream.Position > 0 && stream.Position < stream.Length);
    }

    private sealed class CancelOnReadStream(CancellationTokenSource cancellation) : MemoryStream(new byte[128 * 1024])
    {
        public override int Read(Span<byte> buffer)
        {
            var read = base.Read(buffer);
            cancellation.Cancel();
            return read;
        }
    }

    [TestMethod]
    public void LoadPngRows_InvalidTargetSize_Throws()
    {
        using var stream = new MemoryStream(CreateSimpleRgbPng(8, 8));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ImageInputLoader.LoadPngRows(stream, 0, 8, CancellationToken.None));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ImageInputLoader.LoadPngRows(stream, 8, 0, CancellationToken.None));
    }

    private static byte[] CreateSimpleRgbPng(int width, int height)
    {
        using var stream = new MemoryStream();
        var writer = new PngWriter(stream, new Hjg.Pngcs.ImageInfo(width, height, 8, false)) { ShouldCloseStream = false };
        var row = new byte[width * 3];
        for (var index = 0; index < height; index++) writer.WriteRowByte(row, index);
        writer.End();
        return stream.ToArray();
    }

    private static byte[] CreateTestPng(int width, int height, int bitDepth, bool alpha, bool grayscale, bool indexed)
    {
        using var stream = new MemoryStream();
        var info = new Hjg.Pngcs.ImageInfo(width, height, bitDepth, alpha, grayscale, indexed);
        var writer = new PngWriter(stream, info) { ShouldCloseStream = false };
        if (indexed)
        {
            var palette = writer.GetMetadata().CreatePLTEChunk();
            palette.SetNentries(256);
            for (var index = 0; index < 256; index++)
            {
                palette.SetEntry(index, index, (index * 3) & 0xFF, (255 - index) & 0xFF);
            }
        }

        var maxSample = (1 << bitDepth) - 1;
        var rowValues = new int[info.SamplesPerRow];
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                var r16 = (column * 255) & 0xFFFF;
                var g16 = (row * 507) & 0xFFFF;
                var b16 = (column * 317 + row * 73) & 0xFFFF;
                var a16 = (column * 173 + row * 379) & 0xFFFF;
                var offset = column * info.Channels;
                if (indexed)
                {
                    rowValues[offset] = (column + row * 5) & 0xFF;
                }
                else if (grayscale)
                {
                    rowValues[offset] = bitDepth == 16 ? r16 : (r16 * maxSample / 65535);
                    if (alpha) rowValues[offset + 1] = bitDepth == 16 ? a16 : (a16 >> 8);
                }
                else if (bitDepth == 16)
                {
                    rowValues[offset] = r16;
                    rowValues[offset + 1] = g16;
                    rowValues[offset + 2] = b16;
                    if (alpha) rowValues[offset + 3] = a16;
                }
                else
                {
                    rowValues[offset] = r16 >> 8;
                    rowValues[offset + 1] = g16 >> 8;
                    rowValues[offset + 2] = b16 >> 8;
                    if (alpha) rowValues[offset + 3] = a16 >> 8;
                }
            }
            writer.WriteRowInt(rowValues, row);
        }
        writer.End();
        return stream.ToArray();
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}
