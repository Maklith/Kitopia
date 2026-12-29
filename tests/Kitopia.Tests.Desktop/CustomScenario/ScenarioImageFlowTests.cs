using System.Text.Json;
using Kitopia.Desktop.Features.Services.Config;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Windows.TaskEditors;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.Ocr;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario;

namespace KitopiaTest.CustomScenario;

[TestClass, DoNotParallelize]
public sealed class ScenarioImageFlowTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task SetImagePin_AfterWindowClosed_CannotPublishToDetachedImage(bool setBeforeClose) =>
        HeadlessTest.RunAsync(() =>
        {
            using var pixels = new Mat(8, 16, MatType.CV_8UC4, Scalar.Black);
            var capture = new ScreenCaptureResult { Source = pixels };
            var node = new KitopiaEx.CustomScenarioMethods.ImagePinScenarioMethod();
            var pin = node.OcrResultShow(CancellationToken.None)!;
            Image? target;
            try
            {
                target = pin.FindControl<Image>("Image");
                Assert.IsNotNull(target);
                if (setBeforeClose)
                {
                    node.SetImagePin(pin, capture, CancellationToken.None);
                    Assert.IsInstanceOfType<Avalonia.Media.Imaging.WriteableBitmap>(target.Source);
                }
                pin.Closed += (_, _) => node.SetImagePin(pin, capture, CancellationToken.None);
            }
            finally { pin.Close(); }

            Assert.IsNull(target.Source);
            node.SetImagePin(pin, capture, CancellationToken.None);
            Assert.IsNull(target.Source);
            Assert.IsFalse(pixels.IsDisposed);
        });

    [TestMethod]
    public async Task Entry_ToOcr_UsesOneImageWithoutClipboardOrSecondCapture()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var previous = ServiceManager.Services;
            var ocr = new TestOcr();
            using var services = new ServiceCollection().AddSingleton<PluginCore.IOcrService>(ocr)
                .AddSingleton<IOcrResultWindow>(ocr).AddSingleton<IActionRegistry, ActionRegistry>().BuildServiceProvider();
            ServiceManager.Services = services;
            var editor = new TaskEditorViewModel();
            using var scenario = editor.Scenario;
            using var image = new Mat(512, 1024, MatType.CV_8UC4, Scalar.Black);
            try
            {
                var action = KitopiaActions.Create(services).Single(item => item.Definition.Id == "kitopia/ocr");
                using var registration = services.GetRequiredService<IActionRegistry>().Register(action);
                var entry = editor.ActionSurfaceOptions.Single(option => option.Surface == ActionSurface.ScreenCapture);
                entry.IsSelected = true;
                var start = (ScenarioMethodNode)scenario.Nodes[0];
                var search = new TaskNodeSearchViewModel(start.Output[1], editor, default);
                var result = search.FilteredNodes.Single(item => item.Node.ScenarioMethod is { ValueName: "kitopia/ocr" });
                search.ConfirmSelect(result);
                var node = (ScenarioMethodNode)scenario.Nodes.Last();
                Assert.AreSame(node.Input[1], scenario.Connections.Single().Target);
                var inputs = new ObservableDictionary<string, CustomScenarioValue>
                {
                    { "capture", new CustomScenarioValue(typeof(ScreenCaptureResult), new ScreenCaptureResult { Source = image }) }
                };
                await scenario.ExecutePhaseAsync(start, inputs, CancellationToken.None);
                Assert.AreSame(image, ocr.Shown);
                Assert.AreEqual(1, ocr.Calls);
                Assert.AreEqual("Hello", node.Output[1].InputObject.Value);
                Assert.IsFalse(image.IsDisposed);
                Assert.AreSame(start.Preview, node.Input[1].Preview);
                Assert.AreEqual("Hello", node.Output[1].Preview?.Summary);
                var json = JsonSerializer.Serialize(scenario, ConfigManger.DefaultOptions);
                Assert.IsFalse(json.Contains("Hello", StringComparison.Ordinal));
                using var reloaded = JsonSerializer.Deserialize<Kitopia.Desktop.Features.CustomScenario.CustomScenario>(
                    json, ConfigManger.DefaultOptions);
                Assert.IsNotNull(reloaded);
                var restored = (ScenarioMethodNode)reloaded.Nodes.Last();
                Assert.IsNotNull(restored.ScenarioMethod);
                Assert.AreEqual("kitopia/ocr", restored.ScenarioMethod.ValueName);
                Assert.AreSame(restored.Input[1], reloaded.Connections.Single().Target);
                Assert.IsNull(restored.Output[1].InputObject.Value);
                Assert.IsNotNull(start.Preview?.Thumbnail);
                StringAssert.Contains(start.Preview.Summary, "1024 × 512");
                image.Dispose();
                using var thumb = Cv2.ImDecode(start.Preview.Thumbnail, ImreadModes.Unchanged);
                Assert.AreEqual(256, thumb.Width);
                Assert.AreEqual(128, thumb.Height);
                var tip = new NodePreviewTip { Snapshot = start.Preview, IsVisible = false };
                var window = new Avalonia.Controls.Window { Content = tip };
                try
                {
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    var preview = tip.GetVisualDescendants().OfType<Image>().Single();
                    Assert.IsNull(preview.Source);
                    tip.IsVisible = true;
                    Assert.AreEqual(256d, preview.Source!.Size.Width);
                    tip.IsVisible = false;
                    Assert.IsNull(preview.Source);
                }
                finally { window.Close(); }
                entry.IsSelected = false;
                Assert.IsEmpty(scenario.Connections);
                Assert.IsFalse(node.Input[1].IsConnected);
                Assert.IsNull(node.Input[1].Preview);
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                ServiceManager.Services = previous;
            }
            return true;
        });
    }

    private sealed class TestOcr : PluginCore.IOcrService, IOcrResultWindow
    {
        public int Calls { get; private set; }
        public Mat? Shown { get; private set; }
        public bool IsAvailable => true;
        public Task<IReadOnlyList<OcrTextRegion>> RecognizeAsync(Mat image, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<OcrTextRegion>>([new("Hello", 0, 0, 8, 8)]);
        }
        public Task<IReadOnlyList<OcrTextRegion>> RecognizeFileAsync(string imagePath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void Show(Mat image, IReadOnlyList<OcrTextRegion> regions) => Shown = image;
    }
}
