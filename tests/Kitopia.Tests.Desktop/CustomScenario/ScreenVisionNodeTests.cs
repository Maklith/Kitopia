using System.Reflection;
using System.Text.Json;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Plugin;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginHost = PluginCore.Kitopia;
using Rect = PluginCore.Rect;
using Vision = KitopiaEx.CustomScenarioMethods.ScreenVisionNodes;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScreenVisionNodeTests
{
    private readonly CaptureHost _host = new();
    private IServiceProvider? _original;
    private ServiceProvider _services = null!;

    [TestInitialize]
    public void Initialize()
    {
        _original = PluginHost.ServiceProvider;
        _services = new ServiceCollection().AddSingleton<IScreenCaptureManager>(_host)
            .AddSingleton<IOcrService>(_host).BuildServiceProvider();
        PluginHost.ServiceProvider = _services;
    }

    [TestCleanup]
    public void Cleanup()
    {
        PluginHost.ServiceProvider = _original;
        _services.Dispose();
        foreach (var frame in _host.Frames) frame.Dispose();
    }

    [TestMethod]
    public void ScenarioMethods_StaticNodes_ExposeLocalizedPortsAndDescriptions()
    {
        var type = typeof(Vision);
        var keys = new HashSet<string> { type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name };
        var ids = new HashSet<string>();
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            var attribute = method.GetCustomAttribute<ScenarioMethodAttribute>();
            Assert.IsNotNull(attribute, method.Name);
            Assert.IsTrue(ids.Add(attribute.Id!), method.Name);
            keys.Add(attribute.Name);
            keys.Add(attribute.Name + ".description");
            var node = new ScenarioMethod(method, new PluginLocalInfo(), attribute, ScenarioMethodType.PluginMethod, _services).GenerateNode();
            foreach (var port in node.Input.Skip(1).Concat(node.Output.Skip(1)))
            {
                Assert.IsNotNull(port.Title, method.Name);
                keys.Add(port.Title);
            }
            if (method.ReturnType == typeof(Task<Vision.Match>))
                CollectionAssert.AreEqual(new[] { "Found", "X", "Y", "Width", "Height" },
                    node.Output.Skip(1).Select(port => port.AutoUnboxPropertyName).ToArray());
        }
        CollectionAssert.AreEquivalent(new[] { "screen.by-index", "screen.at", "capture.screen", "capture.window",
            "capture.region", "wait.image", "wait.text", "image.pixel", "screen.pixel" }, ids.ToArray());
        foreach (var language in new[] { "zh-CN", "en-US" })
        {
            using var stream = type.Assembly.GetManifestResourceStream($"KitopiaEx.lang.{language}.json")!;
            using var dictionary = JsonDocument.Parse(stream);
            foreach (var key in keys)
                Assert.IsTrue(dictionary.RootElement.TryGetProperty(key, out var label) && !string.IsNullOrWhiteSpace(label.GetString()),
                    $"{language}: {key}");
        }
    }

    [TestMethod]
    public void GetScreenAt_SnapshotOrderAndFullScreenCapture_PreserveMonitorAndNativePixels()
    {
        var left = _host.Screens[0];
        var selected = Vision.GetScreenAt([_host.Screens[1], left], 1);
        Assert.AreEqual(new DesktopControlNodes.ScreenResult(1, left, -20, -10, 20, 20), selected);
        Assert.AreEqual(left, Vision.GetScreenByIndex().Screen);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Vision.GetScreenAt(_host.Screens, -1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Vision.GetScreenByIndex(2));
        var result = Vision.CaptureScreen(selected.Screen);
        using var source = result.Source!;
        Assert.IsFalse(source.IsDisposed);
        Assert.AreEqual(left with { RequestRect = new Rect(0, 0, 20, 20) }, result.Info);
        Assert.AreEqual(new Rect(3, 2, 10, 8), left.RequestRect!.Value);
    }

    [TestMethod]
    public void CaptureRegion_NegativeOrigin_ConvertsOnceAndRejectsCrossScreenOrOverflow()
    {
        var result = Vision.CaptureRegion(-5, -2, 5, 4);
        using var source = result.Source!;
        Assert.AreEqual(_host.Screens[0] with { RequestRect = new Rect(15, 8, 5, 4) }, result.Info);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Vision.CaptureRegion(-5, -2, 6, 4));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Vision.CaptureRegion(1, 0, int.MaxValue, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Vision.CaptureRegion(0, 0, 0, 1));
        Assert.HasCount(1, _host.Frames);
    }

    [TestMethod]
    public void CaptureWindow_SameTitleAndProcess_RequiresExactHandleBeforeAndAfterCapture()
    {
        var window = new WindowInfo { Hwnd = 42, Title = "Same", ModuleFileName = "App", Rect = new Rect(-15, -6, 6, 5) };
        _host.Windows.Add(window with { Hwnd = 41 });
        _host.Windows.Add(window);
        Assert.ThrowsExactly<ArgumentException>(() => Vision.CaptureWindow(0));
        Assert.ThrowsExactly<InvalidOperationException>(() => Vision.CaptureWindow(43));
        Assert.IsEmpty(_host.Frames);
        var result = Vision.CaptureWindow(42);
        using var source = result.Source!;
        Assert.AreEqual(ScreenCaptureType.窗口, result.Info.ScreenCaptureType);
        Assert.AreEqual(window, result.Info.WindowInfo!.Value);
        Assert.AreEqual(_host.Screens[0].HMonitor, result.Info.HMonitor);
        _host.Substitute = _host.Windows[0];
        Assert.ThrowsExactly<InvalidOperationException>(() => Vision.CaptureWindow(42));
        Assert.IsTrue(_host.Frames[^1].IsDisposed);
        Assert.IsFalse(source.IsDisposed);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(4)]
    public async Task WaitForImage_Retry_ReturnsPhysicalMatchCenterAndReleasesOnlyFrames(int channels)
    {
        using var parent = new Mat(4, 4, MatType.CV_8UC(channels), Scalar.All(0));
        using var template = parent.SubMat(new OpenCvSharp.Rect(1, 1, 2, 2));
        template.SetTo(Scalar.All(255));
        _host.OnCapture = source =>
        {
            if (_host.Frames.Count == 1) return;
            Assert.IsTrue(_host.Frames[0].IsDisposed);
            // Gray and BGRA must reuse the first conversion. BGR can share its original pixels.
            if (channels != 3) template.SetTo(Scalar.All(0));
            using var patch = source.SubMat(new OpenCvSharp.Rect(4, 2, 2, 2));
            patch.SetTo(new Scalar(255, 255, 255, 0));
        };
        var hit = await Vision.WaitForImage(_host.Screens[0], new ScreenCaptureResult { Source = template }, interval: 1);
        Assert.AreEqual(new Vision.Match(true, -12, -5, 2, 2), hit);
        Assert.HasCount(2, _host.Frames);
        Assert.IsTrue(_host.Frames.All(frame => frame.IsDisposed));
        Assert.IsFalse(template.IsDisposed);
    }

    [TestMethod]
    public async Task WaitForImage_InvalidScoreOrTemplate_RejectsWithoutReleasingInput()
    {
        var area = _host.Screens[0];
        using var template = new Mat(2, 11, MatType.CV_8UC4, Scalar.All(255));
        var input = new ScreenCaptureResult { Source = template };
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => Vision.WaitForImage(area, input, double.NaN));
        Assert.IsEmpty(_host.Frames);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => Vision.WaitForImage(area, input));
        using var oversized = new Mat(1, 1025, MatType.CV_8UC1, Scalar.All(255));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            Vision.WaitForImage(area, new ScreenCaptureResult { Source = oversized }));
        Assert.IsTrue(_host.Frames.All(frame => frame.IsDisposed));
        Assert.IsFalse(template.IsDisposed);
        Assert.IsFalse(oversized.IsDisposed);
    }

    [TestMethod]
    public async Task WaitForImage_TimeoutAndCancellation_KeepBorrowedTemplateAlive()
    {
        using var template = new Mat(2, 2, MatType.CV_8UC4, Scalar.All(255));
        var input = new ScreenCaptureResult { Source = template };
        var area = _host.Screens[0];
        using var cancellation = new CancellationTokenSource();
        _host.OnCapture = _ =>
        {
            if (_host.Frames.Count == 2) cancellation.Cancel();
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            Vision.WaitForImage(area, input, interval: 1, ct: cancellation.Token));
        Assert.IsTrue(SpinWait.SpinUntil(() => _host.Frames.All(frame => frame.IsDisposed), TimeSpan.FromSeconds(5)));
        _host.OnCapture = null;
        var miss = await Vision.WaitForImage(area, input, timeout: 100, interval: 1000);
        Assert.AreEqual(new Vision.Match(false, 0, 0, 0, 0), miss);
        Assert.IsFalse(template.IsDisposed);
    }

    [TestMethod]
    public async Task WaitForText_CroppedScreen_UsesFirstMatchingOcrBoxWithoutDpiScaling()
    {
        _host.Read = (image, _) =>
        {
            Assert.IsFalse(image.IsDisposed);
            return Task.FromResult<IReadOnlyList<OcrTextRegion>>([new("Ignore", 1, 1, 1, 1), new("Click OK", 2, 1, 4, 2)]);
        };
        var hit = await Vision.WaitForText(_host.Screens[0], "ok");
        Assert.AreEqual(new Vision.Match(true, -13, -6, 4, 2), hit);
        Assert.IsTrue(_host.Frames.Single().IsDisposed);
    }

    [TestMethod]
    public async Task WaitForText_TimeoutAndCallerCancellation_AreDistinctAndReleaseFrames()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.Read = async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return [];
        };
        using var cancellation = new CancellationTokenSource();
        var wait = Vision.WaitForText(_host.Screens[0], "ok", ct: cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => wait);
        Assert.IsTrue(_host.Frames.Single().IsDisposed);
        var miss = await Vision.WaitForText(_host.Screens[0], "ok", timeout: 100);
        Assert.AreEqual(new Vision.Match(false, 0, 0, 0, 0), miss);
        Assert.IsTrue(_host.Frames.All(frame => frame.IsDisposed));
    }

    [TestMethod]
    public async Task WaitForText_CancelDuringSynchronousCapture_DiscardsLateFrame()
    {
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource<Mat>(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.OnCapture = frame =>
        {
            entered.SetResult(frame);
            release.Wait(TimeSpan.FromSeconds(10));
        };
        var wait = Vision.WaitForText(_host.Screens[0], "ok", ct: cancellation.Token);
        var late = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            release.Set();
        }
        Assert.IsTrue(SpinWait.SpinUntil(() => late.IsDisposed, TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    public async Task WaitForText_InvalidAreaOrOcrFailure_DoesNotSilentlyReturnCoordinates()
    {
        var screen = _host.Screens[0];
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => Vision.WaitForText(screen with { ScreenCaptureType = ScreenCaptureType.窗口 }, "ok"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => Vision.WaitForText(screen with { RequestRect = new Rect(-1, 0, 1, 1) }, "ok"));
        Assert.IsEmpty(_host.Frames);
        _host.Read = (_, _) => throw new InvalidOperationException();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Vision.WaitForText(screen, "ok"));
        Assert.IsTrue(_host.Frames.Single().IsDisposed);
    }

    [TestMethod]
    public void GetPixel_ImageAndDesktop_UseBgraOrderAndRespectOwnership()
    {
        using var image = new Mat(2, 3, MatType.CV_8UC4, Scalar.All(0));
        image.Set(1, 2, new Vec4b(1, 32, 254, 128));
        var input = new ScreenCaptureResult { Source = image };
        var expected = new Vision.Pixel(254, 32, 1, 128, "#FE2001");
        Assert.AreEqual(expected, Vision.GetPixel(input, 2, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Vision.GetPixel(input, 3, 1));
        Assert.IsFalse(image.IsDisposed);
        _host.OnCapture = source => source.Set(0, 0, new Vec4b(1, 32, 254, 128));
        Assert.AreEqual(expected, Vision.GetDesktopPixel(-1, -1));
        Assert.IsTrue(_host.Frames.Single().IsDisposed);
    }

    private sealed class CaptureHost : IScreenCaptureManager, IOcrService
    {
        public List<ScreenCaptureInfo> Screens { get; } =
        [
            new() { HMonitor = 7, ScreenInfo = new Rect(-20, -10, 20, 20), RequestRect = new Rect(3, 2, 10, 8), SdrWhiteLevelScale = 1.5f },
            new() { HMonitor = 8, ScreenInfo = new Rect(0, 0, 20, 20) }
        ];
        public List<WindowInfo> Windows { get; } = [];
        public List<Mat> Frames { get; } = [];
        public WindowInfo? Substitute { get; set; }
        public Action<Mat>? OnCapture { get; set; }
        public Func<Mat, CancellationToken, Task<IReadOnlyList<OcrTextRegion>>>? Read { get; set; }
        public bool IsAvailable => true;
        public List<ScreenCaptureInfo> GetAllScreenInfo() => Screens;
        public List<WindowInfo> GetAllWindowInfo() => Windows;
        public ScreenCaptureResult CaptureScreenBytes(ScreenCaptureInfo target)
        {
            var rect = target.RequestRect!.Value;
            var frame = new Mat(rect.Height, rect.Width, MatType.CV_8UC4, Scalar.All(0));
            Frames.Add(frame);
            OnCapture?.Invoke(frame);
            if (Substitute.HasValue) target.WindowInfo = Substitute;
            return new ScreenCaptureResult { Source = frame, Info = target };
        }
        public Task<IReadOnlyList<OcrTextRegion>> RecognizeAsync(Mat image, CancellationToken cancellationToken) =>
            Read!(image, cancellationToken);
        public Task<IReadOnlyList<OcrTextRegion>> RecognizeFileAsync(string imagePath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public ScreenCaptureInfo GetScreenCaptureInfoByIndex(int index) => throw new NotSupportedException();
        public Stack<ScreenCaptureResult> CaptureAllScreenBytes() => throw new NotSupportedException();
        public void SetCaptureMethodName(string methodName) => throw new NotSupportedException();
        public List<string> GetCaptureMethodName() => throw new NotSupportedException();
    }
}
