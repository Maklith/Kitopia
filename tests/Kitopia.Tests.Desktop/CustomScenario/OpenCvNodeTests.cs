using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using KitopiaEx.CustomScenarioMethods;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
public sealed class OpenCvNodeTests
{
    private readonly OpenCvNodes _nodes = new();

    [TestMethod]
    public void ScenarioMethods_Metadata_UsesStableIdsSupportedDefaultsAndLocalizedPorts()
    {
        var type = typeof(OpenCvNodes);
        var ids = new HashSet<string>();
        var keys = new HashSet<string> { type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name };
        using var services = new ServiceCollection().AddSingleton<OpenCvNodes>().BuildServiceProvider();
        foreach (var method in type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public))
        {
            var attribute = method.GetCustomAttribute<ScenarioMethodAttribute>()!;
            Assert.IsNotNull(attribute, method.Name);
            Assert.IsFalse(string.IsNullOrWhiteSpace(attribute.Id));
            Assert.IsTrue(ids.Add(attribute.Id!), method.Name);
            keys.Add(attribute.Name);
            keys.Add(attribute.Name + ".description");
            var parameters = method.GetParameters();
            Assert.AreEqual(typeof(CancellationToken), parameters[^1].ParameterType);
            var node = new ScenarioMethod(method, new PluginLocalInfo(), attribute, ScenarioMethodType.PluginMethod, services).GenerateNode();
            for (var i = 0; i < parameters.Length - 1; i++)
            {
                var parameter = parameters[i];
                var input = node.Input[i + 1];
                Assert.IsNotNull(input.Title, method.Name);
                keys.Add(input.Title);
                Assert.AreEqual(parameter.ParameterType, input.InputObject.SerializeType);
                if (parameter.ParameterType == typeof(ScreenCaptureResult))
                {
                    Assert.IsFalse(input.InputObject.IsSelf);
                    continue;
                }
                Assert.IsTrue(parameter.HasDefaultValue && parameter.IsDefined(typeof(SelfInput)));
                Assert.IsTrue(input.InputObject.IsSelf);
                Assert.AreEqual(parameter.DefaultValue, input.InputObject.Value);
                Assert.IsTrue(parameter.ParameterType == typeof(string) ||
                    CustomScenarioGlobe.JsonConverters.ContainsKey(parameter.ParameterType));
            }
            Assert.IsTrue(node.Output.Count > 1, method.Name);
            foreach (var output in node.Output.Skip(1))
            {
                Assert.IsNotNull(output.Title, method.Name);
                keys.Add(output.Title);
                var outputType = output.InputObject.SerializeType;
                Assert.IsTrue(outputType == typeof(ScreenCaptureResult) || outputType == typeof(int) ||
                    outputType == typeof(double) || outputType == typeof(bool));
            }
        }
        foreach (var language in new[] { "zh-CN", "en-US" })
        {
            using var stream = type.Assembly.GetManifestResourceStream($"KitopiaEx.lang.{language}.json")!;
            using var resources = JsonDocument.Parse(stream);
            foreach (var key in keys)
                Assert.IsTrue(resources.RootElement.TryGetProperty(key, out var label) && !string.IsNullOrWhiteSpace(label.GetString()),
                    $"{language}: {key}");
        }
    }

    [TestMethod]
    public async Task Analyze_ScenarioInvocation_UnboxesDimensionsAndChannels()
    {
        using var services = new ServiceCollection().AddSingleton<OpenCvNodes>().BuildServiceProvider();
        var method = typeof(OpenCvNodes).GetMethod(nameof(OpenCvNodes.Analyze))!;
        var node = new ScenarioMethod(method, new PluginLocalInfo(), method.GetCustomAttribute<ScenarioMethodAttribute>()!,
            ScenarioMethodType.PluginMethod, services).GenerateNode();
        using var image = new Mat(3, 5, MatType.CV_8UC4, new Scalar(10, 20, 30, 40));
        node.Input[1].InputObject.Value = new ScreenCaptureResult { Source = image };
        var values = new ObservableDictionary<string, CustomScenarioValue>();
        Assert.IsTrue(await node.InvokeAsync(CancellationToken.None, [], values, values, values));
        var outputs = node.Output.Skip(1).ToDictionary(c => c.AutoUnboxPropertyName, c => c.InputObject.Value);
        Assert.AreEqual(5, outputs["Width"]);
        Assert.AreEqual(3, outputs["Height"]);
        Assert.AreEqual(30d, outputs["MeanRed"]);
        Assert.AreEqual(20d, outputs["MeanGreen"]);
        Assert.AreEqual(10d, outputs["MeanBlue"]);
        Assert.AreEqual(40d, outputs["MeanAlpha"]);
    }

    [TestMethod]
    public void CropRotateFlip_NonContiguousImage_ProducesIndependentPixels()
    {
        using var original = new Mat(4, 6, MatType.CV_8UC4, Scalar.All(0));
        original.Set(1, 2, new Vec4b(12, 34, 56, 78));
        using var view = original.SubMat(new OpenCvSharp.Rect(1, 1, 4, 2));
        var crop = _nodes.Crop(new ScreenCaptureResult { Source = view }, 1, 0, 3, 2);
        using var cropped = crop.Source!;
        var rotate = _nodes.Rotate(crop);
        using var rotated = rotate.Source!;
        using var flipped = _nodes.Flip(rotate).Source!;
        cropped.Set(0, 0, new Vec4b(1, 2, 3, 4));
        Assert.AreEqual(new Vec4b(12, 34, 56, 78), view.At<Vec4b>(0, 1));
        Assert.AreEqual(new Size(2, 3), rotated.Size());
        Assert.AreEqual(new Vec4b(12, 34, 56, 78), rotated.At<Vec4b>(0, 1));
        Assert.AreEqual(new Vec4b(12, 34, 56, 78), flipped.At<Vec4b>(0, 0));
        using var scaled = _nodes.Resize(rotate, 4).Source!;
        Assert.AreEqual(new Size(4, 6), scaled.Size());
        using var expanded = _nodes.Rotate(crop, 45).Source!;
        Assert.AreEqual(new Size(4, 4), expanded.Size());
    }

    [TestMethod]
    public void Filters_ChainedOutputs_StayBgraAndPreserveAlpha()
    {
        using var source = new Mat(15, 15, MatType.CV_8UC4, new Scalar(5, 10, 150, 50));
        source.Set(7, 7, new Vec4b(244, 245, 246, 123));
        var image = new ScreenCaptureResult { Source = source };
        Func<ScreenCaptureResult, ScreenCaptureResult>[] filters =
        [
            i => _nodes.Grayscale(i), i => _nodes.Threshold(i), i => _nodes.AdaptiveThreshold(i),
            i => _nodes.EqualizeHistogram(i), i => _nodes.Canny(i), i => _nodes.Sobel(i),
            i => _nodes.GaussianBlur(i), i => _nodes.MedianBlur(i), i => _nodes.Sharpen(i),
            i => _nodes.Morphology(i), i => _nodes.Invert(i), i => _nodes.BrightnessContrast(i),
            i => _nodes.Gamma(i), i => _nodes.Saturation(i)
        ];
        try
        {
            foreach (var filter in filters)
            {
                var previous = image.Source!;
                image = filter(image);
                try
                {
                    Assert.IsFalse(previous.IsDisposed);
                    Assert.AreNotEqual(previous.Data, image.Source!.Data);
                    Assert.AreEqual(MatType.CV_8UC4, image.Source.Type());
                    Assert.AreEqual((byte)123, image.Source.At<Vec4b>(7, 7).Item3);
                }
                finally
                {
                    if (!ReferenceEquals(previous, source)) previous.Dispose();
                }
            }
            Assert.AreEqual(new Vec4b(244, 245, 246, 123), source.At<Vec4b>(7, 7));
        }
        finally
        {
            if (!ReferenceEquals(image.Source, source)) image.Source?.Dispose();
        }
    }

    [TestMethod]
    public void ColorAndThreshold_BgrAndGrayInputs_UseOpaqueAlphaAndCorrectChannelOrder()
    {
        using var bgr = new Mat(1, 2, MatType.CV_8UC3, new Scalar(0, 0, 255));
        bgr.Set(0, 1, new Vec3b(255, 0, 0));
        var image = new ScreenCaptureResult { Source = bgr };
        using var inverted = _nodes.Invert(image).Source!;
        Assert.AreEqual(new Vec4b(255, 255, 0, 255), inverted.At<Vec4b>(0, 0));
        using var mask = _nodes.ColorMask(image).Source!;
        Assert.AreEqual(new Vec4b(255, 255, 255, 255), mask.At<Vec4b>(0, 0));
        Assert.AreEqual(new Vec4b(0, 0, 0, 255), mask.At<Vec4b>(0, 1));
        using var gray = new Mat(1, 2, MatType.CV_8UC1, Scalar.All(127));
        gray.Set(0, 1, (byte)128);
        using var binary = _nodes.Threshold(new ScreenCaptureResult { Source = gray }).Source!;
        Assert.AreEqual(new Vec4b(0, 0, 0, 255), binary.At<Vec4b>(0, 0));
        Assert.AreEqual(new Vec4b(255, 255, 255, 255), binary.At<Vec4b>(0, 1));
    }

    [TestMethod]
    public void BlendAndOverlay_TransparentForeground_RespectWeightsClippingAndOwnership()
    {
        using var blue = new Mat(2, 3, MatType.CV_8UC4, new Scalar(200, 0, 0, 255));
        using var red = new Mat(2, 3, MatType.CV_8UC4, new Scalar(0, 0, 200, 128));
        var background = new ScreenCaptureResult { Source = blue };
        var layer = new ScreenCaptureResult { Source = red };
        using var mixed = _nodes.Blend(background, layer, 0.25).Source!;
        Assert.AreEqual(new Vec4b(150, 0, 50, 223), mixed.At<Vec4b>(0, 0));
        using var overlay = _nodes.Overlay(background, layer, -2, 1).Source!;
        Assert.AreEqual(new Vec4b(100, 0, 100, 255), overlay.At<Vec4b>(1, 0));
        Assert.AreEqual(new Vec4b(200, 0, 0, 255), overlay.At<Vec4b>(1, 1));
        Assert.AreEqual(new Vec4b(200, 0, 0, 255), blue.At<Vec4b>(1, 0));
        Assert.AreEqual(new Vec4b(0, 0, 200, 128), red.At<Vec4b>(0, 2));
    }

    [TestMethod]
    [DataRow(1, 3)]
    [DataRow(3, 4)]
    [DataRow(4, 1)]
    public void MatchTemplate_StridedInputs_UsesBgrRmseWithoutChangingBorrowedPixels(int sceneChannels, int templateChannels)
    {
        using var background = new Mat(8, 12, MatType.CV_8UC(sceneChannels), Scalar.All(0));
        using var scene = background.SubMat(new OpenCvSharp.Rect(1, 1, 10, 6));
        using var patch = scene.SubMat(new OpenCvSharp.Rect(4, 2, 3, 2));
        patch.SetTo(new Scalar(120, 120, 120, 0));
        using var parent = new Mat(4, 5, MatType.CV_8UC(templateChannels), Scalar.All(0));
        using var template = parent.SubMat(new OpenCvSharp.Rect(1, 1, 3, 2));
        template.SetTo(new Scalar(110, 110, 110, 255));

        var match = _nodes.MatchTemplate(new ScreenCaptureResult { Source = scene },
            new ScreenCaptureResult { Source = template }, 0.97);

        Assert.IsFalse(match.Found);
        Assert.AreEqual(1 - 10d / 255, match.Score, 1e-10);
        Assert.AreEqual((4, 2, 3, 2), (match.X, match.Y, match.Width, match.Height));
        Assert.AreEqual(sceneChannels, scene.Channels());
        Assert.AreEqual(templateChannels, template.Channels());
        Assert.AreEqual(120d, Cv2.Mean(patch).Val0);
        Assert.AreEqual(110d, Cv2.Mean(template).Val0);
    }

    [TestMethod]
    public void DrawingAndAnalysis_SolidTemplateAndContours_ReportBoundsAndArea()
    {
        using var source = new Mat(12, 20, MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        var blank = new ScreenCaptureResult { Source = source };
        var image = _nodes.DrawRectangle(blank, 5, 4, 6, 5, 255, 255, 255, 0);
        using var drawn = image.Source!;
        var crop = _nodes.Crop(image, 5, 4, 6, 5);
        using var sample = crop.Source!;
        Assert.AreEqual(new OpenCvNodes.TemplateMatch(true, 1, 5, 4, 6, 5), _nodes.MatchTemplate(image, crop));
        Assert.IsFalse(_nodes.MatchTemplate(blank, crop).Found);
        Assert.AreEqual(new OpenCvNodes.ContourResult(1, 20, 5, 4, 6, 5), _nodes.FindContours(image));
        Assert.AreEqual(0, _nodes.FindContours(image, minimumArea: 21).Count);
        Assert.AreEqual(0, _nodes.FindContours(blank).Count);
        using var circle = _nodes.DrawCircle(image, 2, 2, 1, thickness: 0).Source!;
        Assert.AreEqual(new Vec4b(0, 0, 255, 255), circle.At<Vec4b>(2, 2));
    }

    [TestMethod]
    [DataRow(".png")]
    [DataRow(".jpg")]
    [DataRow(".bmp")]
    public void ReadFile_UnicodePath_ReturnsIndependentBgra(string extension)
    {
        var directory = Directory.CreateTempSubdirectory("Kitopia-OpenCV-");
        var path = Path.Combine(directory.FullName, "图片" + extension);
        try
        {
            using var original = new Mat(3, 4, MatType.CV_8UC3, new Scalar(20, 50, 80));
            Cv2.ImEncode(extension, original, out var bytes);
            File.WriteAllBytes(path, bytes);
            using var loaded = _nodes.ReadFile(path).Source!;
            File.Delete(path);
            Assert.AreEqual(MatType.CV_8UC4, loaded.Type());
            Assert.AreEqual(original.Size(), loaded.Size());
            Assert.AreEqual((byte)255, loaded.At<Vec4b>(0, 0).Item3);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public void ReadFile_AlphaAndOversizedHeader_PreservesAlphaAndRejectsBeforeDecoding()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var original = new Mat(2, 2, MatType.CV_8UC4, new Scalar(10, 20, 30, 40));
            Cv2.ImEncode(".png", original, out var bytes);
            File.WriteAllBytes(path, bytes);
            using var loaded = _nodes.ReadFile(path).Source!;
            Assert.AreEqual(new Vec4b(10, 20, 30, 40), loaded.At<Vec4b>(0, 0));
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), int.MaxValue);
            File.WriteAllBytes(path, bytes);
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.ReadFile(path));
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            Assert.ThrowsExactly<InvalidDataException>(() => _nodes.ReadFile(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void InvalidParametersAndCancellation_RejectUnsafeWorkWithoutDisposingInputs()
    {
        using var source = new Mat(2, 3, MatType.CV_8UC4, Scalar.All(10));
        using var gray = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(42));
        using var unsupported = new Mat(1, 1, MatType.CV_32FC1);
        var image = new ScreenCaptureResult { Source = source };
        var other = new ScreenCaptureResult { Source = gray };
        Assert.ThrowsExactly<ArgumentException>(() => _nodes.Grayscale(default));
        Assert.ThrowsExactly<ArgumentException>(() => _nodes.Invert(new ScreenCaptureResult { Source = unsupported }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.Resize(image, 16384, 16384));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.Resize(image, 0, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.Crop(image, 1, 0, int.MaxValue, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.Rotate(image, double.NaN));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.GaussianBlur(image, 4));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.Canny(image, 120, 100));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.Morphology(image, iterations: int.MaxValue));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.BrightnessContrast(image, double.PositiveInfinity));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _nodes.Overlay(image, other, int.MinValue));
        Assert.ThrowsExactly<ArgumentException>(() => _nodes.Blend(image, other));
        Assert.ThrowsExactly<ArgumentException>(() => _nodes.MatchTemplate(other, image));
        var cancelled = new CancellationToken(true);
        Assert.ThrowsExactly<OperationCanceledException>(() => _nodes.ReadFile(ct: cancelled));
        Assert.ThrowsExactly<OperationCanceledException>(() => _nodes.Invert(image, cancelled));
        Assert.AreEqual(new Vec4b(10, 10, 10, 10), source.At<Vec4b>(0, 0));
        Assert.AreEqual((byte)42, gray.At<byte>(0, 0));
    }
}
