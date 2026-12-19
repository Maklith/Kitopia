using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input.Platform;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.JsonConverter;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using KitopiaEx.CustomScenarioMethods;
using KitopiaTest.Services;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using PluginHost = PluginCore.Kitopia;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ClipboardDebugNodeTests
{
    private const string Secret = "private-clipboard-value";
    private readonly TestClipboard _clipboard = new();
    private readonly IServiceProvider _previousHost = PluginHost.ServiceProvider;
    private ServiceProvider _services = null!;

    [TestInitialize]
    public void Initialize()
    {
        _services = new ServiceCollection().AddSingleton<IClipboardService>(_clipboard).BuildServiceProvider();
        PluginHost.ServiceProvider = _services;
    }

    [TestCleanup]
    public void Cleanup()
    {
        PluginHost.ServiceProvider = _previousHost;
        _services.Dispose();
    }

    [TestMethod]
    [DataRow("zh-CN")]
    [DataRow("en-US")]
    public void Nodes_StaticMethodsOnConcreteClasses_HaveLocalizedPortsAndDescriptions(string culture)
    {
        using var stream = typeof(ClipboardNodes).Assembly.GetManifestResourceStream($"KitopiaEx.lang.{culture}.json");
        Assert.IsNotNull(stream);
        var labels = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        var ids = new HashSet<string>();
        foreach (var type in new[] { typeof(ClipboardNodes), typeof(DebugNodes) })
        {
            Assert.IsTrue(type.IsPublic && !type.IsAbstract);
            Assert.IsFalse(string.IsNullOrWhiteSpace(labels[type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name]));
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var node = method.GetCustomAttribute<ScenarioMethodAttribute>()!;
                Assert.IsTrue(!string.IsNullOrWhiteSpace(node.Id) && ids.Add(node.Id));
                Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.Name]));
                Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.Name + ".description"]));
                Assert.AreEqual(typeof(CancellationToken), method.GetParameters()[^1].ParameterType);
                foreach (var parameter in method.GetParameters())
                    Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.GetParameterName(parameter.Name)]));
                if (method.ReturnType != typeof(void) && method.ReturnType != typeof(Task))
                    Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.GetParameterName("return")]));
            }
        }
        Assert.HasCount(9, ids);
    }

    [TestMethod]
    public async Task Snapshot_ConnectedNodes_RestoreTextWithoutPersistingOrPreviewingIt()
    {
        ScenarioMethodNode Node(string name)
        {
            var method = typeof(ClipboardNodes).GetMethod(name)!;
            return new ScenarioMethod(method, new PluginLocalInfo(), method.GetCustomAttribute<ScenarioMethodAttribute>()!,
                ScenarioMethodType.PluginMethod, _services).GenerateNode();
        }

        var previous = ServiceManager.Services;
        try
        {
            ServiceManager.Services = _services;
            var save = Node(nameof(ClipboardNodes.Save));
            var restore = Node(nameof(ClipboardNodes.Restore));
            var output = save.Output[1];
            var input = restore.Input[1];
            Assert.AreEqual(typeof(ClipboardSnapshot), input.InputObject.SerializeType);
            Assert.IsFalse(input.InputObject.IsSelf);
            var values = new ObservableDictionary<string, CustomScenarioValue>();
            _clipboard.Text = Secret;
            Assert.IsTrue(await save.InvokeAsync(default, [new ConnectionItem { Source = output, Target = input }], values, values, values));
            Assert.IsInstanceOfType<ClipboardSnapshot>(input.RuntimeValue);
            Assert.AreEqual("{}", JsonSerializer.Serialize(input.RuntimeValue));
            Assert.IsFalse(input.Preview!.Summary.Contains(Secret));
            var options = new JsonSerializerOptions { Converters = { new CustomScenarioInputValueJsonConverter { IncludeVariableValues = true } } };
            var stored = JsonSerializer.SerializeToElement(input.InputObject, options);
            Assert.AreEqual(JsonValueKind.Null, stored.GetProperty("Value").ValueKind);
            _clipboard.Text = "replacement";
            Assert.IsTrue(await restore.InvokeAsync(default, [], values, values, values));
            Assert.AreEqual(Secret, _clipboard.Text);
        }
        finally { ServiceManager.Services = previous; }
    }

    [TestMethod]
    public async Task Snapshot_MultipleFormats_PrefersPathsAndClearsOnlyTheHeadlessClipboard()
    {
        _clipboard.Text = Secret;
        _clipboard.Files = [Path.Combine(Path.GetTempPath(), Secret, Guid.NewGuid().ToString("N"))];
        _clipboard.Image = () => throw new AssertFailedException("Should not read image pixels");
        foreach (var format in Enum.GetValues<ClipboardContentFormat>()) Assert.IsTrue(ClipboardNodes.HasFormat(format));
        var snapshot = ClipboardNodes.Save();
        Assert.AreEqual("{}", JsonSerializer.Serialize(snapshot));
        Assert.IsFalse(snapshot.ToString().Contains(Secret));
        _clipboard.Files[0] = Path.GetTempPath(); // A later change must not retarget the saved path.
        await using var session = HeadlessUnitTestSession.StartNew(typeof(McpTransportTests.ApprovalApp));
        await session.Dispatch(async () =>
        {
            using var lifetime = (ClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
            var owner = lifetime.MainWindow = new Avalonia.Controls.Window();
            owner.Show();
            try
            {
                var clipboard = owner.Clipboard!;
                await clipboard.SetTextAsync("keep");
                var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ClipboardNodes.Restore(snapshot));
                Assert.IsFalse(failure.ToString().Contains(Secret));
                Assert.AreEqual("keep", await clipboard.TryGetTextAsync());
                await ClipboardNodes.Clear();
                Assert.IsTrue(string.IsNullOrEmpty(await clipboard.TryGetTextAsync()));
            }
            finally { owner.Close(); }
            return true;
        }, default);
    }

    [TestMethod]
    public async Task Snapshot_Image_DisposesReadAndKeepsDecodedPixelsAliveUntilWriteFinishes()
    {
        using var original = new Mat(2, 3, MatType.CV_8UC4, new Scalar(1, 2, 3, 4));
        _clipboard.Image = () => original;
        var snapshot = ClipboardNodes.Save();
        Assert.IsTrue(original.IsDisposed);
        Assert.AreEqual("{}", JsonSerializer.Serialize(snapshot));
        using var cancellation = new CancellationTokenSource();
        var restore = ClipboardNodes.Restore(snapshot, cancellation.Token);
        cancellation.Cancel();
        var written = _clipboard.Written!;
        Assert.IsFalse(restore.IsCompleted);
        Assert.IsFalse(written.IsDisposed);
        Assert.AreEqual(new Vec4b(1, 2, 3, 4), written.At<Vec4b>(0, 0));
        _clipboard.Completion.SetResult(true);
        await restore;
        Assert.IsTrue(written.IsDisposed);
        await ClipboardNodes.Restore(snapshot);
        Assert.AreNotSame(written, _clipboard.Written);
        Assert.IsTrue(_clipboard.Written!.IsDisposed);
    }

    [TestMethod]
    public async Task Snapshot_EmptyAndFailedWrites_DoNotExposeContentOrLeakImages()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => ClipboardNodes.Save());
        _clipboard.Text = Secret;
        var text = ClipboardNodes.Save();
        _clipboard.RejectText = true;
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ClipboardNodes.Restore(text));
        Assert.IsFalse(failure.ToString().Contains(Secret));
        _clipboard.Image = () => new Mat(1, 1, MatType.CV_8UC1, Scalar.All(1));
        var image = ClipboardNodes.Save();
        _clipboard.Completion.SetResult(false);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ClipboardNodes.Restore(image));
        Assert.IsTrue(_clipboard.Written!.IsDisposed);
    }

    [TestMethod]
    public async Task WaitForChange_SameFormat_ComparesContentsAndDisposesAllImageSamples()
    {
        _clipboard.Text = "abc";
        var text = ClipboardNodes.WaitForChange();
        _clipboard.Text = "def";
        Assert.IsTrue(await text);
        _clipboard.Files = ["a", "b"];
        var files = ClipboardNodes.WaitForChange();
        Array.Reverse(_clipboard.Files);
        Assert.IsTrue(await files);
        using var first = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(1));
        using var second = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(2));
        _clipboard.Image = () => first;
        var image = ClipboardNodes.WaitForChange();
        _clipboard.Image = () => second;
        Assert.IsTrue(await image);
        Assert.IsTrue(first.IsDisposed && second.IsDisposed);
    }

    [TestMethod]
    public async Task WaitForChange_TimeoutAndCancellation_DoNotWriteOrRetainImages()
    {
        Assert.IsFalse(await ClipboardNodes.WaitForChange(0));
        Assert.IsFalse(await ClipboardNodes.WaitForChange(10));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => ClipboardNodes.WaitForChange(-1));
        using var source = new CancellationTokenSource();
        using var image = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(2));
        _clipboard.Image = () => image;
        var wait = ClipboardNodes.WaitForChange(ct: source.Token);
        source.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => wait);
        Assert.IsTrue(image.IsDisposed);
        await Assert.ThrowsAsync<OperationCanceledException>(() => ClipboardNodes.Clear(source.Token));
    }

    [TestMethod]
    public void Debug_ArbitraryValues_LogOnlyMetadataAndLeaveBorrowedPixelsAlone()
    {
        var previous = PluginHost.Logger;
        var sink = new LogSink();
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        using var image = new Mat(2, 3, MatType.CV_8UC4);
        try
        {
            PluginHost.Logger = logger;
            Assert.IsFalse(DebugNodes.LogValue(Secret).Contains(Secret));
            Assert.IsFalse(DebugNodes.LogValue(new[] { Secret }).Contains(Secret));
            Assert.AreEqual(nameof(SensitiveValue), DebugNodes.LogValue(new SensitiveValue()));
            StringAssert.Contains(DebugNodes.LogValue(new ScreenCaptureResult { Source = image }), "3 × 2");
            Assert.IsFalse(image.IsDisposed);
            DebugNodes.Assert(true);
            Assert.ThrowsExactly<InvalidOperationException>(() => DebugNodes.Assert(false));
            var timer = DebugNodes.StartTimer();
            var elapsed = DebugNodes.Elapsed(timer);
            Assert.IsTrue(elapsed >= 0 && DebugNodes.Elapsed(timer) >= elapsed && timer.IsRunning);
            Assert.HasCount(6, sink.Messages);
            Assert.IsFalse(sink.Messages.Any(message => message.Contains(Secret)));
            Assert.ThrowsExactly<OperationCanceledException>(() => DebugNodes.LogValue(Secret, new CancellationToken(true)));
        }
        finally { PluginHost.Logger = previous; }
    }

    private sealed class SensitiveValue
    {
        public override string ToString() => throw new AssertFailedException("Do not stringify values");
    }

    private sealed class LogSink : ILogEventSink
    {
        public List<string> Messages { get; } = [];
        public void Emit(LogEvent logEvent) => Messages.Add(logEvent.RenderMessage());
    }

    private sealed class TestClipboard : IClipboardService
    {
        public string? Text { get; set; }
        public bool RejectText { get; set; }
        public string[] Files { get; set; } = [];
        public Func<Mat>? Image { get; set; }
        public Mat? Written { get; private set; }
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HasText() => Text is not null;
        public string? GetText() => Text;
        public bool SetText(string text)
        {
            if (RejectText) throw new InvalidOperationException(text);
            Text = text;
            return true;
        }
        public bool HasFiles() => Files.Length > 0;
        public IReadOnlyList<string> GetFiles() => Files;
        public bool HasImage() => Image is not null;
        public Mat? GetImage() => Image?.Invoke();
        public Task<bool> SetImageAsync(ScreenCaptureResult screenCaptureResult)
        {
            Written = screenCaptureResult.Source;
            return Completion.Task;
        }
    }
}
