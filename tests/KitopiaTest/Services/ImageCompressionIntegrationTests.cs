using System.Collections;
using System.Reflection;
using Window = Avalonia.Controls.Window;
using Avalonia.Headless;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Platform.Windows;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services.MQTT;
using KitopiaEx.ImageCompression;
using KitopiaEx.Actions;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.Config;
using PluginCore.CustomScenario;
using PluginCore.Media;
using PluginCore.SearchWindow.InputData;
using SkiaSharp;
using HostKitopia = PluginCore.Kitopia;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class ImageCompressionIntegrationTests
{
    private string _directory = null!;
    private ServiceProvider _services = null!;
    private IServiceProvider _originalHost = null!;
    private IServiceProvider _originalServices = null!;
    private Ffmpeg? _originalFfmpeg;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "Kitopia image entry tests " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _originalHost = HostKitopia.ServiceProvider;
        _originalServices = ServiceManager.Services;
        _services = new ServiceCollection().AddSingleton(new Ffmpeg(FfmpegTestAssets.ToolDirectory))
            .AddSingleton<IActionRegistry, ActionRegistry>()
            .AddSingleton<IConfigProvider, ConfigManger>()
            .AddSingleton<IHotKetImpl>(new HotKeyImpl())
            .AddSingleton<IExplorerContextMenuConfiger>(new MemoryContextMenu()).BuildServiceProvider();
        _originalFfmpeg = global::KitopiaEx.KitopiaEx.Ffmpeg;
        new global::KitopiaEx.KitopiaEx().OnOptionalDependenciesChanged(new() { ["kitopiaffmpeg"] = _services });
        HostKitopia.ServiceProvider = _services;
        ServiceManager.Services = _services;
    }

    [TestCleanup]
    public void Cleanup()
    {
        HostKitopia.ServiceProvider = _originalHost;
        ServiceManager.Services = _originalServices;
        typeof(global::KitopiaEx.KitopiaEx).GetProperty(nameof(global::KitopiaEx.KitopiaEx.Ffmpeg))!.SetValue(null, _originalFfmpeg);
        _services.Dispose();
        Directory.Delete(_directory, true);
    }

    [TestMethod]
    public async Task AnalyzeInputData_ImagePaths_ImportsOneDistinctBatchAndReusesWindow()
    {
        var first = CreateImage("first photo.png");
        var second = CreateImage("second photo.JPG");
        var text = Path.Combine(_directory, "document.txt");
        File.WriteAllText(text, "text");
        var action = new ImageCompressionAction();
        var context = new ActionContext(ActionOrigin.Search, new Dictionary<string, object?>
        {
            ["inputs"] = new[]
            {
                new InputData { InputType = InputType.文件, Data = text },
                new InputData { InputType = InputType.文件, Data = Path.Combine(_directory, "missing.png") }
            }
        });
        Assert.IsEmpty(action.GetSuggestions(context));
        var suggestions = action.GetSuggestions(new ActionContext(ActionOrigin.Search, new Dictionary<string, object?>
        {
            ["files"] = new[] { first, second, first, text }
        })).ToArray();
        Assert.AreEqual(1, suggestions.Length);
        Assert.AreEqual("kitopiaex/image-compression", action.Definition.Id);

        await using var session = HeadlessUnitTestSession.StartNew(typeof(ImageCompressionWindowTests));
        await session.Dispatch(async () =>
        {
            await action.ExecuteAsync(new ActionContext(ActionOrigin.Search, suggestions[0].Values));
            await ImageCompressionWindow.OpenFilesAsync([]);
            var window = (ImageCompressionWindow)typeof(ImageCompressionWindow)
                .GetProperty("Current", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            try
            {
                var viewModel = (ImageCompressionViewModel)window.DataContext!;
                CollectionAssert.AreEquivalent(new[] { first, second }, viewModel.Items.Select(item => item.SourcePath).ToArray());
                var third = CreateImage("third.png");
                await ImageCompressionWindow.OpenFilesAsync([third, first]);
                Assert.AreSame(window, typeof(ImageCompressionWindow)
                    .GetProperty("Current", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
                Assert.AreEqual(3, viewModel.Items.Count);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task AnalyzeInputData_ClipboardImage_SnapshotsPixelsAndCleansSourceWithoutDeletingOutput()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(ImageCompressionWindowTests));
        await session.Dispatch(async () =>
        {
            using var image = new Mat(48, 64, MatType.CV_8UC4, new Scalar(30, 80, 180, 255));
            var action = new ImageCompressionAction();
            var suggestions = action.GetSuggestions(new ActionContext(ActionOrigin.Search, new Dictionary<string, object?>
            {
                ["inputs"] = new[]
                {
                    new InputData { InputType = InputType.图像, Data = "invalid" },
                    new InputData { InputType = InputType.图像, Data = image }
                }
            })).ToArray();
            Assert.AreEqual(1, suggestions.Length);
            await action.ExecuteAsync(new ActionContext(ActionOrigin.Search, suggestions[0].Values));
            image.Dispose();
            await ImageCompressionWindow.OpenFilesAsync([]);
            var window = (ImageCompressionWindow)typeof(ImageCompressionWindow)
                .GetProperty("Current", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            string source;
            string output;
            try
            {
                var viewModel = (ImageCompressionViewModel)window.DataContext!;
                var item = viewModel.Items.Single();
                Assert.IsTrue(item.IsTemporary);
                source = item.SourcePath;
                using var snapshot = Cv2.ImRead(source, ImreadModes.Unchanged);
                Assert.AreEqual(new Vec4b(30, 80, 180, 255), snapshot.At<Vec4b>(0, 0));
                Assert.IsTrue(viewModel.FfmpegAvailable);
                viewModel.OutputDirectory = Path.Combine(_directory, "output");
                viewModel.SkipLarger = false;
                await viewModel.StartCommand.ExecuteAsync(null);
                Assert.AreEqual(ImageCompressionStatus.Completed, item.Status, item.Error);
                output = item.OutputPath!;
                viewModel.RemoveCommand.Execute(item);
                Assert.IsFalse(File.Exists(source));
                Cv2.ImEncode(".png", snapshot, out var bytes);
                await viewModel.AddPathsAsync([], bytes);
                source = viewModel.Items.Single().SourcePath;
            }
            finally { window.Close(); }
            Assert.IsFalse(File.Exists(source));
            Assert.IsTrue(File.Exists(output));
            return true;
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task AddPathsAsync_OverlappingImportsAndRunningCompression_DoesNotLoseInputs()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(ImageCompressionWindowTests));
        await session.Dispatch(async () =>
        {
            using var viewModel = new ImageCompressionViewModel(new Ffmpeg(FfmpegTestAssets.ToolDirectory));
            var first = CreateImage("first.png");
            var second = CreateImage("second.png");
            await Task.WhenAll(viewModel.AddPathsAsync([first]), viewModel.AddPathsAsync([second, first]));
            Assert.AreEqual(2, viewModel.Items.Count);
            Assert.IsFalse(viewModel.IsAdding);
            viewModel.SkipLarger = false;
            var compression = viewModel.StartCommand.ExecuteAsync(null);
            var third = CreateImage("third.png");
            await Task.WhenAll(compression, viewModel.AddPathsAsync([third]));
            Assert.AreEqual(3, viewModel.Items.Count);
            Assert.IsTrue(viewModel.Items.Take(2).All(item => item.Status == ImageCompressionStatus.Completed));
            Assert.AreEqual(ImageCompressionStatus.Waiting, viewModel.Items[2].Status);
            viewModel.Dispose();
            await viewModel.AddPathsAsync([CreateImage("after close.png")]);
            Assert.AreEqual(3, viewModel.Items.Count);
            return true;
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task PluginLifecycle_ActionIdMenus_RouteBatchesAndDisappearOnHostUnload()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(ImageCompressionWindowTests));
        await session.Dispatch(async () =>
        {
            var assemblyPath = typeof(ImageCompressionAction).Assembly.Location;
            var info = new PluginLocalInfo
            {
                PluginBaseInfo = new PluginBaseInfo
                {
                    Name = "Action entry test", NameSign = "action-entry-" + Guid.NewGuid().ToString("N"),
                    Version = "1.0.0", Main = Path.GetFileName(assemblyPath), Dependencies = []
                },
                Path = Path.GetDirectoryName(assemblyPath)! + Path.DirectorySeparatorChar, FullPath = assemblyPath
            };
            var plugin = new Plugin(info);
            var registry = _services.GetRequiredService<IActionRegistry>();
            var menu = _services.GetRequiredService<IExplorerContextMenuConfiger>();
            var configPath = KitopiaPaths.GetConfigFilePath(info.ToPlgString() + "#KitopiaEx.Config");
            var previousTypeNames = HostKitopia.TypeNames;
            var previousToolTips = HostKitopia.ToolTipConverters;
            var previousConverters = HostKitopia.JsonConverters;
            HostKitopia.TypeNames = new Dictionary<string, string>();
            HostKitopia.ToolTipConverters = new Dictionary<Type, Func<object, string>>();
            HostKitopia.JsonConverters = new Dictionary<Type, ICustomScenarioValueSerializer>();
            PluginOverall.InitializeContextMenu();
            try
            {
                plugin.Load();
                plugin.Enable();
                var assembly = plugin.AssemblyLoadContext.Assembly;
                ((IPlugin)plugin.ServiceProvider!.GetRequiredService(assembly.GetType("KitopiaEx.KitopiaEx")!))
                    .OnOptionalDependenciesChanged(new() { ["kitopiaffmpeg"] = _services });
                var ids = new[] { "kitopiaex/image-compression", "kitopiaex/video-compression", "kitopiaex/batch-rename" };
                CollectionAssert.AreEquivalent(ids, registry.GetActions(ActionSurface.Explorer)
                    .Select(action => action.Definition.Id).ToArray());
                CollectionAssert.AreEquivalent(ids.Select(id => StartupArgumentManager.GenerateActionCmd(id, "{all}")).ToArray(),
                    menu.GetAllMenuItems().Select(item => item.Arguments).ToArray());
                foreach (var entry in menu.GetAllMenuItems())
                {
                    Assert.AreEqual(Path.Combine(AppContext.BaseDirectory, "Kitopia.Desktop.exe"), entry.Command);
                    Assert.AreEqual(entry.Command, entry.Icon);
                }

                // These windows belong to the collectible plugin, not the test assembly's KitopiaEx copy.
                Window? Current(string typeName) => (Window?)assembly.GetType(typeName)!
                    .GetProperty("Current", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
                string[] Paths(Window window) => ((IEnumerable)window.DataContext!.GetType()
                    .GetProperty("Items")!.GetValue(window.DataContext)!).Cast<object>()
                    .Select(item => (string)item.GetType().GetProperty("SourcePath")!.GetValue(item)!).ToArray();

                var paths = new[] { CreateImage("first photo.png"), CreateImage("第二张图片.png") };
                await MqttManager.ProcessLocalArgs(["-action-id:" + ids[0], "-value:" + paths[0], paths[1]]);
                var imageWindow = Current("KitopiaEx.ImageCompression.ImageCompressionWindow");
                Assert.IsNotNull(imageWindow);
                CollectionAssert.AreEquivalent(paths, Paths(imageWindow));

                var videoPath = Path.Combine(_directory, "sample video.mp4");
                File.WriteAllBytes(videoPath, [0]);
                await MqttManager.ProcessLocalArgs(["-action-id:" + ids[1], "-value:" + videoPath]);
                var videoWindow = Current("KitopiaEx.VideoCompression.VideoCompressionWindow");
                Assert.IsNotNull(videoWindow);
                CollectionAssert.AreEqual(new[] { videoPath }, Paths(videoWindow));

                var document = Path.Combine(_directory, "第二个文件 with spaces.html");
                await File.WriteAllTextAsync(document, "document");
                await MqttManager.ProcessLocalArgs(["-action-id:" + ids[2], "-value:" + paths[0], document]);
                var renameWindow = Current("KitopiaEx.BatchRename.BatchRenameWindow");
                Assert.IsNotNull(renameWindow);
                CollectionAssert.AreEquivalent(new[] { paths[0], document }, Paths(renameWindow));
                await MqttManager.ProcessLocalArgs(["-action-id:" + ids[2], "-value:" + document]);
                Assert.AreSame(renameWindow, Current("KitopiaEx.BatchRename.BatchRenameWindow"));
                Assert.HasCount(2, Paths(renameWindow));

                var unload = await plugin.UnloadAsync();
                Assert.IsTrue(unload.Succeeded);
                Dispatcher.UIThread.RunJobs();
                Assert.IsEmpty(registry.GetActions());
                Assert.IsEmpty(menu.GetAllMenuItems());
                Assert.IsNull(Current("KitopiaEx.ImageCompression.ImageCompressionWindow"));
                Assert.IsNull(Current("KitopiaEx.VideoCompression.VideoCompressionWindow"));
                Assert.IsNull(Current("KitopiaEx.BatchRename.BatchRenameWindow"));
                await Assert.ThrowsExactlyAsync<KeyNotFoundException>(() =>
                    MqttManager.ProcessLocalArgs(["-action-id:" + ids[0], "-value:" + paths[0]]));
            }
            finally
            {
                await plugin.UnloadAsync();
                HostKitopia.TypeNames = previousTypeNames;
                HostKitopia.ToolTipConverters = previousToolTips;
                HostKitopia.JsonConverters = previousConverters;
                File.Delete(configPath);
                File.Delete(configPath + ".bak");
            }
            return true;
        }, CancellationToken.None);
    }

    private string CreateImage(string name)
    {
        var path = Path.Combine(_directory, name);
        using var bitmap = new SKBitmap(64, 48);
        bitmap.Erase(new SKColor(180, 80, 30));
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(path);
        encoded.SaveTo(file);
        return path;
    }

    private sealed class MemoryContextMenu : IExplorerContextMenuConfiger
    {
        private readonly List<ContextMenuItem> _items = [];
        public bool OverwriteMenuItems(List<ContextMenuItem> items) { _items.Clear(); _items.AddRange(items); return true; }
        public bool AddMenuItem(ContextMenuItem item) { _items.Add(item); return true; }
        public bool RemoveMenuItem(string title) => _items.RemoveAll(item => item.Title == title) > 0;
        public bool RemoveMenuItem(ContextMenuItem item) => _items.Remove(item);
        public List<ContextMenuItem> GetAllMenuItems() => [.. _items];
    }
}
