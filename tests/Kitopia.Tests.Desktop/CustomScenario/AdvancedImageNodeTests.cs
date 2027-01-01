using System.Reflection;
using System.Text.Json;
using KitopiaEx.CustomScenarioMethods;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
public sealed class AdvancedImageNodeTests
{
    private readonly AdvancedImageNodes _nodes = new();

    [TestMethod]
    public void ScenarioMethods_Metadata_HasUniqueIdsLocalizedPortsAndEditableDefaults()
    {
        var type = typeof(AdvancedImageNodes);
        var keys = new HashSet<string> { type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name };
        var ids = typeof(OpenCvNodes).GetMethods().Select(m => m.GetCustomAttribute<ScenarioMethodAttribute>()?.Id)
            .Where(id => id != null).ToHashSet();
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance))
        {
            var node = method.GetCustomAttribute<ScenarioMethodAttribute>()!;
            Assert.IsNotNull(node, method.Name);
            Assert.AreEqual("lang.kitopiaex." + node.Id, node.Name);
            Assert.IsTrue(ids.Add(node.Id), node.Id);
            keys.Add(node.Name);
            keys.Add(node.Name + ".description");
            var parameters = method.GetParameters();
            Assert.AreEqual(typeof(CancellationToken), parameters[^1].ParameterType);
            foreach (var parameter in parameters[..^1])
            {
                keys.Add(node.GetParameterName(parameter.Name!));
                if (parameter.ParameterType != typeof(ScreenCaptureResult))
                    Assert.IsTrue(parameter.HasDefaultValue && parameter.IsDefined(typeof(SelfInput)), parameter.Name);
            }
            if (method.ReturnType == typeof(AdvancedImageNodes.Channels))
            {
                Assert.IsTrue(method.ReturnType.IsDefined(typeof(AutoUnbox)));
                foreach (var property in method.ReturnType.GetProperties())
                {
                    Assert.IsTrue(property.IsDefined(typeof(AutoUnboxProperty)));
                    keys.Add(node.GetParameterName(property.Name));
                }
            }
            else keys.Add(node.GetParameterName("return"));
        }
        foreach (var language in new[] { "en-US", "zh-CN" })
        {
            using var stream = type.Assembly.GetManifestResourceStream($"KitopiaEx.lang.{language}.json")!;
            using var resources = JsonDocument.Parse(stream);
            foreach (var key in keys)
                Assert.IsTrue(resources.RootElement.TryGetProperty(key, out var label) && !string.IsNullOrWhiteSpace(label.GetString()),
                    $"{language}: {key}");
        }
    }

    [TestMethod]
    public void MosaicAndDenoise_Subregion_KeepOriginalPixelsAndAlpha()
    {
        using var original = new Mat(7, 10, MatType.CV_8UC4, new Scalar(20, 20, 20, 55));
        using var view = original.SubMat(new OpenCvSharp.Rect(1, 0, 7, 7));
        view.Set(3, 3, new Vec4b(40, 40, 40, 88));
        var image = new ScreenCaptureResult { Source = view };
        using var mosaic = _nodes.Mosaic(image, 3, 3, 2, 2, 2).Source!;
        Assert.AreEqual(new Vec4b(25, 25, 25, 88), mosaic.At<Vec4b>(3, 3));
        Assert.AreEqual(new Vec4b(25, 25, 25, 55), mosaic.At<Vec4b>(4, 4));
        Assert.AreEqual(new Vec4b(20, 20, 20, 55), mosaic.At<Vec4b>(3, 2));
        using var denoised = _nodes.Denoise(image, 100).Source!;
        Assert.IsTrue(denoised.At<Vec4b>(3, 3).Item0 < 40);
        Assert.AreEqual((byte)88, denoised.At<Vec4b>(3, 3).Item3);
        Assert.AreEqual(new Vec4b(40, 40, 40, 88), view.At<Vec4b>(3, 3));
    }

    [TestMethod]
    public void StitchAndWatermark_UnequalInputs_PadOrCompositeAtExpectedCoordinates()
    {
        using var source = new Mat(3, 4, MatType.CV_8UC3, new Scalar(200, 0, 0));
        using var logo = new Mat(1, 2, MatType.CV_8UC4, new Scalar(0, 0, 200, 128));
        var image = new ScreenCaptureResult { Source = source };
        var mark = new ScreenCaptureResult { Source = logo };
        using var right = _nodes.Stitch(image, mark).Source!;
        using var below = _nodes.Stitch(image, mark, true).Source!;
        Assert.AreEqual(new Size(6, 3), right.Size());
        Assert.AreEqual(new Size(4, 4), below.Size());
        Assert.AreEqual(logo.At<Vec4b>(0, 0), right.At<Vec4b>(0, 4));
        Assert.AreEqual(logo.At<Vec4b>(0, 0), below.At<Vec4b>(3, 0));
        Assert.AreEqual(default(Vec4b), right.At<Vec4b>(2, 5));
        Assert.AreEqual(default(Vec4b), below.At<Vec4b>(3, 3));
        using var stamped = _nodes.Watermark(image, mark, 1, 1).Source!;
        Assert.AreEqual(new Vec4b(100, 0, 100, 255), stamped.At<Vec4b>(1, 1));
        Assert.AreEqual(new Vec4b(200, 0, 0, 255), stamped.At<Vec4b>(1, 3));
        using var difference = _nodes.Difference(image, new ScreenCaptureResult { Source = stamped }).Source!;
        Assert.AreEqual(new Vec4b(100, 0, 100, 255), difference.At<Vec4b>(1, 1));
        Assert.AreEqual(new Vec4b(0, 0, 0, 255), difference.At<Vec4b>(0, 0));
        Assert.AreEqual(new Vec3b(200, 0, 0), source.At<Vec3b>(1, 1));
    }

    [TestMethod]
    public void Channels_SplitAndMerge_RoundTripAlphaAndAllowIndependentEditing()
    {
        using var source = new Mat(2, 3, MatType.CV_8UC4, new Scalar(1, 20, 80, 0));
        source.Set(0, 0, new Vec4b(0, 255, 0, 123));
        var image = new ScreenCaptureResult { Source = source, Info = new ScreenCaptureInfo { HMonitor = 42 } };
        var parts = _nodes.SplitChannels(image);
        using var red = parts.Red.Source!;
        using var green = parts.Green.Source!;
        using var blue = parts.Blue.Source!;
        using var alpha = parts.Alpha.Source!;
        Assert.AreEqual(new Vec4b(80, 80, 80, 255), red.At<Vec4b>(1, 1));
        Assert.AreEqual(new Vec4b(123, 123, 123, 255), alpha.At<Vec4b>(0, 0));
        var merged = _nodes.MergeChannels(parts.Red, parts.Green, parts.Blue, parts.Alpha);
        using var result = merged.Source!;
        Assert.AreEqual(image.Info.HMonitor, merged.Info.HMonitor);
        Assert.AreEqual(0d, Cv2.Norm(source, result, NormTypes.L1));
        red.SetTo(Scalar.All(255));
        Assert.AreEqual(new Vec4b(20, 20, 20, 255), green.At<Vec4b>(1, 1));
        Assert.AreEqual(new Vec4b(1, 20, 80, 0), result.At<Vec4b>(1, 1));
        using var hue = _nodes.ColorChannel(image).Source!;
        Assert.AreEqual(new Vec4b(60, 60, 60, 255), hue.At<Vec4b>(0, 0));
    }

    [TestMethod]
    public void ApplyMask_GrayInput_AdjustsExistingAlphaWithoutChangingColors()
    {
        using var source = new Mat(1, 3, MatType.CV_8UC4, new Scalar(40, 20, 10, 128));
        using var mask = new Mat(1, 3, MatType.CV_8UC1, Scalar.All(128));
        mask.Set(0, 0, (byte)0);
        mask.Set(0, 2, (byte)255);
        var image = new ScreenCaptureResult { Source = source };
        var layer = new ScreenCaptureResult { Source = mask };
        using var masked = _nodes.ApplyMask(image, layer).Source!;
        using var inverted = _nodes.ApplyMask(image, layer, true).Source!;
        Assert.AreEqual(new Vec4b(40, 20, 10, 0), masked.At<Vec4b>(0, 0));
        Assert.AreEqual(new Vec4b(40, 20, 10, 64), masked.At<Vec4b>(0, 1));
        Assert.AreEqual(source.At<Vec4b>(0, 2), masked.At<Vec4b>(0, 2));
        Assert.AreEqual((byte)128, inverted.At<Vec4b>(0, 0).Item3);
        Assert.AreEqual((byte)0, inverted.At<Vec4b>(0, 2).Item3);
        Assert.AreEqual((byte)0, mask.At<byte>(0, 0));
        Assert.AreEqual((byte)128, mask.At<byte>(0, 1));
        Assert.AreEqual((byte)255, mask.At<byte>(0, 2));
        Assert.AreEqual(new Vec4b(40, 20, 10, 128), source.At<Vec4b>(0, 0));
    }

    [TestMethod]
    [DataRow(3)]
    [DataRow(4)]
    public void ApplyMask_ColorMask_UsesLuminanceAndIgnoresMaskAlpha(int channels)
    {
        using var source = new Mat(2, 2, MatType.CV_8UC4, new Scalar(12, 34, 56, 255));
        using var mask = new Mat(2, 2, MatType.CV_8UC(channels), new Scalar(0, 0, 255, 0));
        var image = new ScreenCaptureResult { Source = source };
        var layer = new ScreenCaptureResult { Source = mask };
        using var masked = _nodes.ApplyMask(image, layer).Source!;
        using var inverted = _nodes.ApplyMask(image, layer, true).Source!;
        Assert.AreEqual(new Vec4b(12, 34, 56, 76), masked.At<Vec4b>(0, 1));
        Assert.AreEqual(new Vec4b(12, 34, 56, 179), inverted.At<Vec4b>(0, 1));
    }

    [TestMethod]
    public void DrawAndWarp_ExplicitCorners_KeepSourceIntactAndMapEndpoints()
    {
        using var source = new Mat(80, 160, MatType.CV_8UC4, Scalar.All(0));
        var image = new ScreenCaptureResult { Source = source };
        var annotated = _nodes.DrawLine(image, 10, 5, 100, 5, thickness: 1);
        using var line = annotated.Source!;
        using var arrow = _nodes.DrawArrow(image, 10, 5, 100, 5, thickness: 1).Source!;
        using var text = _nodes.DrawText(image).Source!;
        Assert.AreEqual(new Vec4b(0, 0, 255, 255), line.At<Vec4b>(5, 10));
        Assert.IsTrue(Cv2.Norm(arrow, NormTypes.L1) > Cv2.Norm(line, NormTypes.L1));
        Assert.IsTrue(Cv2.Norm(text, NormTypes.L1) > 0);
        using var warped = _nodes.WarpPerspective(annotated, 10, 5, 100, 5, 120, 60, 0, 60, 40, 20).Source!;
        Assert.AreEqual(new Size(40, 20), warped.Size());
        Assert.AreEqual(line.At<Vec4b>(5, 10), warped.At<Vec4b>(0, 0));
        Assert.AreEqual(line.At<Vec4b>(5, 100), warped.At<Vec4b>(0, 39));
        Assert.AreEqual(0d, Cv2.Norm(source, NormTypes.L1));
    }

    [TestMethod]
    public void Filter2D_GeneratedAndManualKernels_RespectWeightsBiasAndAlpha()
    {
        using var source = new Mat(5, 5, MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        source.Set(2, 2, new Vec4b(36, 72, 144, 12));
        var image = new ScreenCaptureResult { Source = source };
        using var gaussian = _nodes.Filter2D(image, _nodes.CreateKernel()).Source!;
        using var box = _nodes.Filter2D(image, _nodes.CreateKernel(1)).Source!;
        using var manual = _nodes.Filter2D(image, "0.5", 2).Source!;
        Assert.AreEqual(new Vec4b(9, 18, 36, 12), gaussian.At<Vec4b>(2, 2));
        Assert.AreEqual(new Vec4b(4, 8, 16, 12), box.At<Vec4b>(2, 2));
        Assert.AreEqual(new Vec4b(20, 38, 74, 12), manual.At<Vec4b>(2, 2));
    }

    [TestMethod]
    public void InvalidInputAndCancellation_RejectUnsafeWorkWithoutDisposingImages()
    {
        using var source = new Mat(4, 5, MatType.CV_8UC4, Scalar.All(17));
        using var gray = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(99));
        using var wide = new Mat(1, 16384, MatType.CV_8UC1, Scalar.All(0));
        var image = new ScreenCaptureResult { Source = source };
        var other = new ScreenCaptureResult { Source = gray };
        Assert.ThrowsExactly<ArgumentException>(() => _nodes.SplitChannels(default));
        Assert.ThrowsExactly<ArgumentException>(() => _nodes.ApplyMask(image, other));
        Assert.ThrowsExactly<ArgumentException>(() => _nodes.MergeChannels(image, image, image, other));
        Assert.ThrowsExactly<ArgumentException>(() => _nodes.WarpPerspective(image, topRightX: 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.WarpPerspective(image, width: 16384, height: 16384));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.Stitch(image, new ScreenCaptureResult { Source = wide }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.Mosaic(image, width: int.MaxValue));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.Denoise(image, double.NaN));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.CreateKernel(kernelSize: 4));
        foreach (var invalid in new[] { "1,2", "0;1,2;3", "NaN", "1e100", new string('1', 8193) })
            Assert.ThrowsExactly<ArgumentException>(() => _nodes.Filter2D(image, invalid));
        var cancelled = new CancellationToken(true);
        Assert.ThrowsExactly<OperationCanceledException>(() => _nodes.SplitChannels(image, cancelled));
        Assert.ThrowsExactly<OperationCanceledException>(() => _nodes.CreateKernel(ct: cancelled));
        Assert.AreEqual(new Vec4b(17, 17, 17, 17), source.At<Vec4b>(0, 0));
        Assert.AreEqual((byte)99, gray.At<byte>(0, 0));
    }
}
