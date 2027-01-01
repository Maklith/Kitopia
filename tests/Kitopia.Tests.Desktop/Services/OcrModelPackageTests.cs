using System.Globalization;
using Kitopia.Desktop.Converter.OnnxModelManagerPage;
using Kitopia.Desktop.Features.Ocr;
using OpenCvSharp;

namespace KitopiaTest.Services;

[TestClass]
public sealed class OcrModelPackageTests
{
    [TestMethod]
    [DataRow(1, 31, 33)]
    [DataRow(3, 31, 33)]
    [DataRow(4, 32, 33)]
    [DataRow(4, 31, 64)]
    public void PrepareDetectionImage_NonContiguousInput_ConvertsAndPadsOnlyOutsideContent(int channels, int width, int height)
    {
        using var parent = new Mat(height + 2, width + 2, MatType.CV_8UC(channels), Scalar.All(0));
        using var source = parent.SubMat(new Rect(1, 1, width, height));
        source.SetTo(new Scalar(5, 20, 90, 42));
        using var result = PaddleOcrService.PrepareDetectionImage(source);
        Assert.AreEqual(MatType.CV_8UC3, result.Type());
        Assert.AreEqual(new Size(32, 64), result.Size());
        var content = channels == 1 ? new Vec3b(5, 5, 5) : new Vec3b(5, 20, 90);
        Assert.AreEqual(content, result.At<Vec3b>(height - 1, width - 1));
        var white = new Vec3b(255, 255, 255);
        if (width < 32) Assert.AreEqual(white, result.At<Vec3b>(0, width));
        if (height < 64) Assert.AreEqual(white, result.At<Vec3b>(height, 0));
        Assert.AreEqual(white, result.At<Vec3b>(63, 31));
    }

    [TestMethod]
    public void PrepareDetectionImage_AlignedBgr_BorrowsSource()
    {
        using var source = new Mat(32, 64, MatType.CV_8UC3);
        Assert.AreSame(source, PaddleOcrService.PrepareDetectionImage(source));
    }

    [TestMethod]
    public void ModelManager_OcrEntries_ReportIndividualSizesAndDependencies()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"KitopiaTest_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(directory);
            var models = OcrModelPackage.CreateModelInfos();
            foreach (var wrapper in models)
            {
                wrapper.Model.ModelPath = Path.Combine(directory, Path.GetFileName(wrapper.Model.ModelPath));
                wrapper.Model.RequiredFiles = wrapper.Model.RequiredFiles
                    .Select(path => Path.Combine(directory, Path.GetFileName(path))).ToArray();
            }

            var detector = models.Single(wrapper => wrapper.Model.SignName == OcrModelPackage.DetectorSignName);
            var recognizer = models.Single(wrapper => wrapper.Model.SignName == OcrModelPackage.RecognizerSignName);
            var dictionaryPath = Path.Combine(directory, Path.GetFileName(OcrModelPackage.DictionaryPath));
            using (var file = File.Create(detector.Model.ModelPath)) file.SetLength(1024 * 1024);
            using (var file = File.Create(recognizer.Model.ModelPath)) file.SetLength(2 * 1024 * 1024);
            using (var file = File.Create(dictionaryPath)) file.SetLength(256 * 1024);

            var converter = new OnnxModelInfoWrapperToModelSizeCtr();
            Assert.AreEqual("1 MiB", converter.Convert(detector, typeof(string), null, CultureInfo.InvariantCulture));
            Assert.AreEqual("2.25 MiB", converter.Convert(recognizer, typeof(string), null, CultureInfo.InvariantCulture));
            Assert.IsTrue(DataGridModelSizeComparer.Default.Compare(detector, recognizer) < 0);
            Assert.IsFalse(detector.Model.NeedDownload);
            Assert.IsFalse(recognizer.Model.NeedDownload);

            File.Delete(dictionaryPath);
            Assert.IsFalse(detector.Model.NeedDownload);
            Assert.IsTrue(recognizer.Model.NeedDownload);

            File.Delete(recognizer.Model.ModelPath);
            Assert.AreEqual("1 MiB", converter.Convert(detector, typeof(string), null, CultureInfo.InvariantCulture));
            Assert.IsFalse(detector.Model.NeedDownload);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
