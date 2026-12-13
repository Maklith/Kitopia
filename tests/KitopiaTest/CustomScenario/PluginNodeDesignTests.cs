using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Kitopia.Desktop.Features.Services.Plugin;
using KitopiaEx.Actions;
using KitopiaEx.CustomScenarioMethods;
using KitopiaEx.Translate;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using ImageNode = KitopiaEx.CustomScenarioMethods.Image;
using OcrNode = KitopiaEx.CustomScenarioMethods.Ocr;
using PluginHost = PluginCore.Kitopia;
using TranslateNode = KitopiaEx.CustomScenarioMethods.Translate;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class PluginNodeDesignTests
{
    [TestMethod]
    public void WindowActions_KeepInteractiveSurfacesButDoNotOfferDuplicateScenarioNodes()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var registry = new ActionRegistry(services);
        IAction[] launchers = [new ImageCompressionAction(), new VideoCompressionAction(), new BatchRenameAction(),
            new TextTranslateAction(), new KitopiaEx.ScreenCaptureExs.Translate(), new KitopiaEx.ScreenCaptureExs.SaveImageToFile()];
        foreach (var action in launchers)
        {
            using var registration = registry.Register(action);
            Assert.IsEmpty(registry.GetActions(ActionSurface.Scenario), action.Definition.Id);
            foreach (var surface in new[] { ActionSurface.Home, ActionSurface.Search, ActionSurface.QuickMenu })
                Assert.AreSame(action, registry.GetActions(surface).Single());
            if (action is ImageCompressionAction or VideoCompressionAction or BatchRenameAction)
                Assert.AreSame(action, registry.GetActions(ActionSurface.Explorer).Single());
            if (action is ImageCompressionAction or KitopiaEx.ScreenCaptureExs.Translate or KitopiaEx.ScreenCaptureExs.SaveImageToFile)
                Assert.AreSame(action, registry.GetActions(ActionSurface.ScreenCapture).Single());
        }
        using var pin = registry.Register(new KitopiaEx.ScreenCaptureExs.ImagePin());
        Assert.AreEqual(1, registry.GetActions(ActionSurface.Scenario).Count());
    }

    [TestMethod]
    public void Nodes_KeepExistingIdsAndLocalizeEveryVisiblePortAndDescription()
    {
        Type[] types = [typeof(ImageNode), typeof(ImagePinScenarioMethod), typeof(KeyboardSimulation), typeof(OcrNode),
            typeof(QrCoder), typeof(ScreenCaptureNode), typeof(SearchItemScenarioMethod), typeof(TranslateNode)];
        var ids = new HashSet<string>();
        var keys = new HashSet<string>();
        foreach (var type in types)
        {
            var category = type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name;
            keys.Add(category);
            foreach (var method in type.GetMethods())
            {
                if (method.GetCustomAttribute<ScenarioMethodAttribute>() is not { } node) continue;
                Assert.IsNotNull(node.Id);
                Assert.IsTrue(ids.Add(node.Id), node.Id);
                keys.Add(node.Name);
                keys.Add(node.Name + ".description");
                if (node.Id is "创建图片置顶窗口" or "设置置顶窗口图片" or "获取文字提取结果显示实例" or "设置文字提取结果")
                {
                    var group = method.GetCustomAttribute<CategoryAttribute>()?.Category ?? category;
                    Assert.AreEqual("lang.kitopiaex.advanced_windows", group);
                    keys.Add(group);
                }

                foreach (var parameter in method.GetParameters()[..^1])
                {
                    if (node.SupportsLocalItemInputs && parameter.ParameterType == typeof(object[])) continue;
                    var label = node.GetParameterName(parameter.Name);
                    keys.Add(label);
                    if (parameter.ParameterType == typeof(ScreenCaptureResult))
                        Assert.AreEqual("lang.kitopiaex.image_data", label, node.Id);
                }

                if (method.ReturnType == typeof(void) || method.ReturnType == typeof(Task)) continue;
                var output = node.GetParameterName("return");
                keys.Add(output);
                if (method.ReturnType == typeof(ScreenCaptureResult) || method.ReturnType == typeof(Task<ScreenCaptureResult>))
                    Assert.AreEqual("lang.kitopiaex.image_data", output, node.Id);
            }
        }

        string[] existing = ["保存图片到指定位置", "保存图片到指定位置并打开保存目录", "复制图片到剪贴板", "创建图片置顶窗口",
            "设置置顶窗口图片", "按下键盘按键", "释放键盘按键", "按下键盘按键并延迟释放", "文字提取", "合并文字提取结果",
            "复制文字到剪贴板", "文字提取结果显示", "获取文字提取结果显示实例", "设置文字提取结果", "识别QRCode", "选定截图区域",
            "获取指定区域截图信息", "获取指定区域截图数据", "保存图片到文件", "打开/运行本地项目", "翻译文字提取结果", "翻译文字"];
        CollectionAssert.IsSubsetOf(existing, ids.ToArray());
        foreach (var culture in new[] { "zh-CN", "en-US" })
        {
            using var stream = typeof(OcrNode).Assembly.GetManifestResourceStream($"KitopiaEx.lang.{culture}.json");
            Assert.IsNotNull(stream);
            using var dictionary = JsonDocument.Parse(stream);
            foreach (var key in keys)
                Assert.IsTrue(dictionary.RootElement.TryGetProperty(key, out var entry) &&
                    !string.IsNullOrWhiteSpace(entry.GetString()), $"{culture}: {key}");
            Assert.AreEqual(culture == "zh-CN" ? "图片" : "Image",
                dictionary.RootElement.GetProperty("lang.kitopiaex.screen_capture_data").GetString());
        }
    }

    [TestMethod]
    public async Task ImageText_UsesLocalRecognitionAndTranslatesOnlyJoinedText()
    {
        var original = PluginHost.ServiceProvider;
        var ocr = new PendingOcr();
        var translator = new RecordingTranslator();
        using var services = new ServiceCollection().AddSingleton<IOcrService>(ocr)
            .AddSingleton<ITranslationService>(translator).BuildServiceProvider();
        using var image = new Mat(2, 2, MatType.CV_8UC4, Scalar.All(255));
        var input = new ScreenCaptureResult { Source = image };
        using var cancellation = new CancellationTokenSource();
        try
        {
            PluginHost.ServiceProvider = services;
            var text = OcrNode.ExtractTextAsync(input, cancellation.Token);
            Assert.IsFalse(text.IsCompleted);
            Assert.AreSame(image, ocr.Image);
            Assert.AreEqual(cancellation.Token, ocr.Token);
            ocr.Completion.SetResult([new("first", 0, 0, 2, 1), new("second", 0, 1, 2, 1)]);
            Assert.AreEqual("first\nsecond", await text);
            Assert.AreEqual(0, translator.Calls);

            var translated = await new TranslateNode().TranslateImage(input, SourceTranslateLang.English,
                TargetTranslateLang.日本語, cancellation.Token);
            Assert.AreEqual("translated", translated);
            Assert.AreEqual(1, translator.Calls);
            Assert.AreEqual("first\nsecond", translator.Text);
            Assert.AreEqual(TranslationSourceLanguage.English, translator.Source);
            Assert.AreEqual(TranslationTargetLanguage.Japanese, translator.Target);
            Assert.AreEqual(cancellation.Token, translator.Token);
            Assert.IsFalse(image.IsDisposed);
        }
        finally
        {
            PluginHost.ServiceProvider = original;
        }
    }

    [TestMethod]
    public async Task ImageText_EmptyOrCanceled_DoesNotContactTranslationService()
    {
        var original = PluginHost.ServiceProvider;
        var ocr = new PendingOcr();
        var translator = new RecordingTranslator();
        using var services = new ServiceCollection().AddSingleton<IOcrService>(ocr)
            .AddSingleton<ITranslationService>(translator).BuildServiceProvider();
        using var image = new Mat(1, 1, MatType.CV_8UC4, Scalar.All(255));
        var input = new ScreenCaptureResult { Source = image };
        try
        {
            PluginHost.ServiceProvider = services;
            var node = new TranslateNode();
            await Assert.ThrowsAsync<OperationCanceledException>(() => node.TranslateImage(input, ct: new CancellationToken(true)));
            Assert.IsNull(ocr.Image);
            ocr.Completion.SetResult([]);
            Assert.AreEqual(string.Empty, await node.TranslateImage(input));
            Assert.AreEqual(0, translator.Calls);
        }
        finally
        {
            PluginHost.ServiceProvider = original;
        }
    }

    [TestMethod]
    public void GenerateQrCode_ProducesReadableBgraImageAndHonorsCancellation()
    {
        var node = new QrCoder();
        const string content = "https://example.org/kitopia";
        var result = node.GenerateQrCode(content, CancellationToken.None);
        using var image = result.Source;
        Assert.IsNotNull(image);
        Assert.AreEqual(MatType.CV_8UC4, image.Type());
        Assert.AreEqual(content, node.QRCodeDecode(result, CancellationToken.None));
        Assert.IsFalse(image.IsDisposed);
        Assert.ThrowsExactly<ArgumentException>(() => node.GenerateQrCode("", CancellationToken.None));
        Assert.ThrowsExactly<OperationCanceledException>(() => node.GenerateQrCode(content, new CancellationToken(true)));
    }

    private sealed class PendingOcr : IOcrService
    {
        public bool IsAvailable => true;
        public Mat? Image { get; private set; }
        public CancellationToken Token { get; private set; }
        public TaskCompletionSource<IReadOnlyList<OcrTextRegion>> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<OcrTextRegion>> RecognizeAsync(Mat image, CancellationToken cancellationToken = default)
        {
            Image = image;
            Token = cancellationToken;
            return Completion.Task;
        }

        public Task<IReadOnlyList<OcrTextRegion>> RecognizeFileAsync(string imagePath,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecordingTranslator : ITranslationService
    {
        public int Calls { get; private set; }
        public string? Text { get; private set; }
        public TranslationSourceLanguage Source { get; private set; }
        public TranslationTargetLanguage Target { get; private set; }
        public CancellationToken Token { get; private set; }

        public Task<string> TranslateAsync(string text, TranslationSourceLanguage sourceLanguage,
            TranslationTargetLanguage targetLanguage, CancellationToken cancellationToken)
        {
            Calls++;
            Text = text;
            Source = sourceLanguage;
            Target = targetLanguage;
            Token = cancellationToken;
            return Task.FromResult("translated");
        }
    }
}
