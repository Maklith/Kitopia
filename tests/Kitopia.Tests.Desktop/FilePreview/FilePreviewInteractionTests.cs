using System.ComponentModel;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Search.ViewModels;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Platform.Windows;
using Kitopia.Desktop.Windows;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Config;
using SkiaSharp;

namespace KitopiaTest;

[TestClass]
[DoNotParallelize]
public sealed class FilePreviewInteractionTests
{
    private string _directory = null!;
    private string _document = null!;
    private string _image = null!;
    private string _text = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Directory.CreateTempSubdirectory("Kitopia-preview-interaction-").FullName;
        _document = Path.Combine(_directory, "document.docx");
        _image = Path.Combine(_directory, "image.png");
        _text = Path.Combine(_directory, "text.txt");
        File.WriteAllBytes(_document, [1, 2, 3]);
        File.WriteAllText(_text, "Latest text preview");
        using var bitmap = new SKBitmap(160, 126);
        bitmap.Erase(new SKColor(34, 139, 88));
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(_image, encoded.ToArray());
    }

    [TestCleanup]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }

    [TestMethod]
    public async Task SetFilesAsync_BackgroundFormatChanges_ReplacesNativePreviewWithLatestContent()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var model = new MouseQuickWindowViewModel();
            var control = new FilePreviewControl { DataContext = model };
            var window = new Window { Content = control, Width = 640, Height = 480 };
            try
            {
                window.Show();
                await model.SetFilesAsync([_document]);
                Dispatcher.UIThread.RunJobs();
                var native = control.FindControl<ContentControl>("NativePreview")!;
                Assert.AreEqual(_document, ((NativeFilePreviewHost)native.Content!).FilePath);

                await Task.Run(() => model.SetFilesAsync([_image]));
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(native.Content);
                Assert.AreEqual(_image, model.SelectedPath);
                Assert.AreEqual(Path.GetFileName(_image), model.FileName);
                Assert.IsNotNull(model.PreviewImage);
                Assert.AreSame(model.PreviewImage, control.FindControl<Image>("ImagePreview")!.Source);
                Assert.IsFalse(model.IsLoading);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();

                await Task.Run(() => model.SetFilesAsync([_document]));
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(_document, ((NativeFilePreviewHost)native.Content!).FilePath);
                await Task.Run(() => model.SetFilesAsync([_text]));
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(native.Content);
                Assert.IsNull(model.PreviewImage);
                Assert.AreEqual("Latest text preview", model.PreviewText);
                Assert.IsFalse(model.IsLoading);
            }
            finally
            {
                control.DataContext = null;
                window.Close();
            }
            return true;
        });
    }

    [TestMethod]
    [DataRow(".webp", 90)]
    [DataRow(".WEBP", 100)]
    public async Task SetFilesAsync_WebpImage_UsesBuiltInImagePreview(string extension, int quality)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var path = Path.Combine(_directory, "image" + extension);
            var imageColor = new SKColor(34, 139, 88);
            using (var bitmap = new SKBitmap(160, 126))
            {
                bitmap.Erase(imageColor);
                bitmap.SetPixel(0, 0, SKColors.Transparent);
                using var image = SKImage.FromBitmap(bitmap);
                using var encoded = image.Encode(SKEncodedImageFormat.Webp, quality);
                File.WriteAllBytes(path, encoded.ToArray());
            }
            using var model = new MouseQuickWindowViewModel();
            var control = new FilePreviewControl { DataContext = model };
            var window = new Window { Content = control, Width = 640, Height = 480 };
            try
            {
                window.Show();
                await model.SetFilesAsync([path]);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNotNull(model.PreviewImage);
                Assert.AreEqual(new PixelSize(160, 126), model.PreviewImage.PixelSize);
                Assert.IsNull(model.NativePath);
                Assert.IsNull(model.Message);
                Assert.IsFalse(model.IsLoading);
                Assert.IsNull(control.FindControl<ContentControl>("NativePreview")!.Content);
                Assert.AreSame(model.PreviewImage, control.FindControl<Image>("ImagePreview")!.Source);
                Assert.IsTrue(control.FindControl<Slider>("ImageZoom")!.IsEffectivelyVisible);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                using var frame = window.CaptureRenderedFrame();
                Assert.IsNotNull(frame);
                using var stream = new MemoryStream();
                frame.Save(stream, PngBitmapEncoderOptions.Default);
                stream.Position = 0;
                using var rendered = SKBitmap.Decode(stream);
                var center = rendered.GetPixel(rendered.Width / 2, rendered.Height / 2);
                Assert.IsTrue(Math.Abs(center.Red - imageColor.Red) <= 3
                              && Math.Abs(center.Green - imageColor.Green) <= 3
                              && Math.Abs(center.Blue - imageColor.Blue) <= 3,
                    "The built-in preview must render the decoded WebP image.");
            }
            finally
            {
                control.DataContext = null;
                window.Close();
            }
            return true;
        });
    }

    [TestMethod]
    public async Task ToSearch_BackgroundInput_ClearsOldPreviewAndAllowsSelectionChangesOnUiThread()
    {
        ReactiveUI.Builder.RxAppBuilder.CreateReactiveUIBuilder().WithPlatformServices().BuildApp();
        await HeadlessTest.RunAsync(async () =>
        {
            var originalConfigs = ConfigManger.Configs;
            var originalServices = ServiceManager.Services;
            var identifiers = PluginOverall.SearchWindowInputDataIdentifies.ToArray();
            var analyzers = PluginOverall.SearchWindowInputDataAnalyzers.ToArray();
            ConfigManger.Configs = new Dictionary<string, ConfigBase>
            {
                ["KitopiaConfig"] = new KitopiaConfig { useEverythingForIndexing = false, enableSemanticSearch = false }
            };
            PluginOverall.SearchWindowInputDataIdentifies.Clear();
            PluginOverall.SearchWindowInputDataAnalyzers.Clear();
            PluginOverall.SearchWindowInputDataIdentifies["Kitopia"] = [];
            PluginOverall.SearchWindowInputDataAnalyzers["Kitopia"] = [];
            using var index = new IndexService();
            typeof(IndexService).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(index, new IndexVectorStore(Path.Combine(_directory, "index.db")));
            using var services = new ServiceCollection().AddSingleton<IIndexService>(index).BuildServiceProvider();
            ServiceManager.Services = services;
            var model = new SearchWindowViewModel(index, DispatchProxy.Create<IIndexMaintenanceService, PreviewWindowServicesProxy>(),
                DispatchProxy.Create<ISearchItemTool, PreviewWindowServicesProxy>());
            var control = new FilePreviewControl { DataContext = model.FilePreview };
            var window = new Window { Content = control, Width = 640, Height = 480 };
            try
            {
                Dispatcher.UIThread.RunJobs();
                window.Show();
                var document = new SearchViewItem
                {
                    OnlyKey = _document, ItemDisplayName = Path.GetFileName(_document), FileType = (FileType)2
                };
                var image = new SearchViewItem
                {
                    OnlyKey = _image, ItemDisplayName = Path.GetFileName(_image), FileType = FileType.图像
                };
                model.IsPreviewMode = true;
                model.SelectedItem = document;
                await model.FilePreview.SetFilesAsync([_document]);
                Dispatcher.UIThread.RunJobs();
                var native = control.FindControl<ContentControl>("NativePreview")!;
                Assert.IsNotNull(native.Content);
                var updatesOnUiThread = true;
                model.PropertyChanged += (_, _) => updatesOnUiThread &= Dispatcher.UIThread.CheckAccess();

                var previewCleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                PropertyChangedEventHandler previewHandler = (_, _) =>
                {
                    if (!model.IsPreviewMode) previewCleared.TrySetResult();
                };
                model.PropertyChanged += previewHandler;
                try
                {
                    await Task.Run(() => model.ToSearch("d"));
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (!previewCleared.Task.IsCompleted && DateTime.UtcNow < deadline)
                    {
                        Dispatcher.UIThread.RunJobs();
                        if (!previewCleared.Task.IsCompleted) await Task.Delay(10);
                    }
                    Dispatcher.UIThread.RunJobs();
                }
                finally
                {
                    model.PropertyChanged -= previewHandler;
                }
                Assert.IsTrue(updatesOnUiThread);
                Assert.IsFalse(model.IsPreviewMode);
                Assert.AreNotSame(document, model.SelectedItem);
                Assert.AreEqual("", model.FilePreview.SelectedPath);
                Assert.IsNull(native.Content);

                model.ToSearch(null);
                Dispatcher.UIThread.RunJobs();
                model.IsPreviewMode = true;
                foreach (var item in new[] { image, document, image, document, image })
                {
                    var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    PropertyChangedEventHandler changed = (_, _) =>
                    {
                        if (model.FilePreview.SelectedPath == item.OnlyKey
                            && (model.FilePreview.NativePath == item.OnlyKey || model.FilePreview.PreviewImage is not null))
                            loaded.TrySetResult();
                    };
                    model.FilePreview.PropertyChanged += changed;
                    try
                    {
                        model.ClickItem(item);
                        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        Dispatcher.UIThread.RunJobs();
                        Assert.AreSame(item, model.SelectedItem);
                        Assert.AreEqual(item.OnlyKey, model.FilePreview.SelectedPath);
                        if (ReferenceEquals(item, image))
                        {
                            Assert.IsNull(native.Content);
                            Assert.AreSame(model.FilePreview.PreviewImage, control.FindControl<Image>("ImagePreview")!.Source);
                        }
                        else Assert.AreEqual(_document, ((NativeFilePreviewHost)native.Content!).FilePath);
                    }
                    finally
                    {
                        model.FilePreview.PropertyChanged -= changed;
                    }
                }
            }
            finally
            {
                try
                {
                    model.ToSearch(null);
                    Dispatcher.UIThread.RunJobs();
                    control.DataContext = null;
                    model.FilePreview.Dispose();
                    window.Close();
                }
                finally
                {
                    ServiceManager.Services = originalServices;
                    ConfigManger.Configs = originalConfigs;
                    PluginOverall.SearchWindowInputDataIdentifies.Clear();
                    PluginOverall.SearchWindowInputDataAnalyzers.Clear();
                    foreach (var pair in identifiers) PluginOverall.SearchWindowInputDataIdentifies[pair.Key] = pair.Value;
                    foreach (var pair in analyzers) PluginOverall.SearchWindowInputDataAnalyzers[pair.Key] = pair.Value;
                }
            }
            return true;
        });
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(20)]
    public async Task SearchWindow_PreviewMode_ContainsPortraitImageAndNativePreviewBetweenHeaderAndFooter(int resultCount)
    {
        ReactiveUI.Builder.RxAppBuilder.CreateReactiveUIBuilder().WithPlatformServices().BuildApp();
        {
            await HeadlessTest.RunAsync(async () =>
            {
                var originalConfigs = ConfigManger.Configs;
                var originalServices = ServiceManager.Services;
                var identifiers = PluginOverall.SearchWindowInputDataIdentifies.ToArray();
                var analyzers = PluginOverall.SearchWindowInputDataAnalyzers.ToArray();
                ConfigManger.Configs = new Dictionary<string, ConfigBase>
                {
                    ["KitopiaConfig"] = new KitopiaConfig { useEverythingForIndexing = false }
                };
                PluginOverall.SearchWindowInputDataIdentifies.Clear();
                PluginOverall.SearchWindowInputDataAnalyzers.Clear();
                PluginOverall.SearchWindowInputDataIdentifies["Kitopia"] = [];
                PluginOverall.SearchWindowInputDataAnalyzers["Kitopia"] = [];
                using var services = new ServiceCollection()
                    .AddSingleton(DispatchProxy.Create<IWindowTool, PreviewWindowServicesProxy>())
                    .AddSingleton(DispatchProxy.Create<IAppToolService, PreviewWindowServicesProxy>())
                    .BuildServiceProvider();
                ServiceManager.Services = services;
                var model = new SearchWindowViewModel(DispatchProxy.Create<IIndexService, PreviewWindowServicesProxy>(),
                    DispatchProxy.Create<IIndexMaintenanceService, PreviewWindowServicesProxy>(),
                    DispatchProxy.Create<ISearchItemTool, PreviewWindowServicesProxy>());
                var window = new SearchWindow { DataContext = model };
                window.Closing -= typeof(SearchWindow).GetMethod("Window_OnClosing", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .CreateDelegate<EventHandler<WindowClosingEventArgs>>(window);
                try
                {
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsTrue(window.Bounds.Height < window.MaxHeight);
                    using (var bitmap = new SKBitmap(720, 1280))
                    {
                        bitmap.Erase(new SKColor(34, 139, 88));
                        using var image = SKImage.FromBitmap(bitmap);
                        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
                        File.WriteAllBytes(_image, encoded.ToArray());
                    }
                    model.Items.AddRange(Enumerable.Range(0, resultCount).Select(index => new SearchViewItem
                    {
                        OnlyKey = index == 0 ? _image : _text + index,
                        ItemDisplayName = index == 0 ? "Portrait image" : $"Search result {index}",
                        FileType = FileType.图像
                    }));
                    model.FileTypes.Add(new FileTypeFilter { FileType = FileType.图像, IsChecked = true });
                    model.ShowFileTypeFilter = true;
                    model.DirectorySearchPath = Path.GetDirectoryName(_image);
                    model.IsPreviewMode = true;
                    model.SelectedItem = model.Items[0];
                    await model.FilePreview.SetFilesAsync([_image]);
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Dispatcher.UIThread.RunJobs();

                    Assert.AreEqual(960, window.Bounds.Width);
                    Assert.IsGreaterThan(0, window.Bounds.Height);
                    var screen = window.Screens.ScreenFromWindow(window)!;
                    Assert.IsTrue(screen.WorkingArea.Contains(new PixelRect(window.Position,
                        PixelSize.FromSize(window.Bounds.Size, screen.Scaling))));
                    var preview = window.FindControl<FilePreviewControl>("FilePreviewSurface")!;
                    var layout = (Grid)preview.Parent!.Parent!.Parent!;
                    var header = layout.Children.Single(child => Grid.GetRow(child) == 0);
                    var footer = layout.Children.Single(child => Grid.GetRow(child) == 2);
                    Assert.IsGreaterThan(0, preview.Bounds.Height);
                    Assert.IsTrue(preview.TranslatePoint(default, layout)!.Value.Y >= header.Bounds.Bottom,
                        "The preview must start below the search header.");
                    Assert.IsTrue(preview.TranslatePoint(new Point(0, preview.Bounds.Height), layout)!.Value.Y <= footer.Bounds.Top,
                        "The preview must end above the file details.");
                    var viewport = preview.FindControl<Grid>("ImageViewport")!;
                    var imagePreview = preview.FindControl<Image>("ImagePreview")!;
                    Assert.IsTrue(imagePreview.Bounds.Height <= preview.Bounds.Height);
                    Assert.AreEqual(viewport.Bounds.Height, imagePreview.Bounds.Height);

                    var zoom = preview.FindControl<Slider>("ImageZoom")!;
                    foreach (var scale in new[] { 1d, 4d })
                    {
                        zoom.Value = scale;
                        Dispatcher.UIThread.RunJobs();
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        Assert.IsGreaterThan(0, viewport.Bounds.Width);
                        Assert.IsGreaterThan(0, viewport.Bounds.Height);
                        Assert.IsTrue(imagePreview.Bounds.Height <= preview.Bounds.Height);
                    }

                    await model.FilePreview.SetFilesAsync([_document]);
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Dispatcher.UIThread.RunJobs();
                    var native = (NativeFilePreviewHost)preview.FindControl<ContentControl>("NativePreview")!.Content!;
                    Assert.IsGreaterThan(0, native.Bounds.Height);
                    Assert.IsTrue(native.TranslatePoint(default, layout)!.Value.Y >= header.Bounds.Bottom);
                    Assert.IsTrue(native.TranslatePoint(new Point(0, native.Bounds.Height), layout)!.Value.Y <= footer.Bounds.Top);

                    model.IsPreviewMode = false;
                    model.Items.Clear();
                    model.SelectedItem = null;
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsTrue(window.Bounds.Height < window.MaxHeight,
                        "The search window must shrink again after leaving preview mode.");
                    Assert.AreEqual(screen.WorkingArea.Y + screen.WorkingArea.Height / 4, window.Position.Y,
                        "The search window must return to its default vertical position after shrinking.");
                }
                finally
                {
                    try
                    {
                        window.DataContext = null;
                        model.FilePreview.Dispose();
                        window.Close();
                    }
                    finally
                    {
                        ServiceManager.Services = originalServices;
                        ConfigManger.Configs = originalConfigs;
                        PluginOverall.SearchWindowInputDataIdentifies.Clear();
                        PluginOverall.SearchWindowInputDataAnalyzers.Clear();
                        foreach (var pair in identifiers) PluginOverall.SearchWindowInputDataIdentifies[pair.Key] = pair.Value;
                        foreach (var pair in analyzers) PluginOverall.SearchWindowInputDataAnalyzers[pair.Key] = pair.Value;
                    }
                }
                return true;
            });
        }
    }

    [TestMethod]
    public Task LongText_RendersViewportAndCopiesAcrossUnrealizedLines() =>
        HeadlessTest.RunAsync(async () =>
        {
            var text = string.Join(Environment.NewLine, Enumerable.Range(1, 640)
                .Select(i => $"{i}\t中文🌲 https://example.org/ {new string('x', 90)}"));
            File.WriteAllText(_text, text);
            using var model = new MouseQuickWindowViewModel();
            var control = new FilePreviewControl { DataContext = model };
            var window = new Window { Content = control, Width = 640, Height = 480 };
            try
            {
                window.Show();
                await model.SetFilesAsync([_text]);
                Dispatcher.UIThread.RunJobs();
                var block = control.FindControl<SelectableTextBlock>("TextPreview")!;
                var viewport = control.FindControl<ScrollViewer>("TextViewport")!;
                Assert.AreEqual(text, block.Text);
                Assert.IsTrue(block.TextLayout.TextLines.Count is > 0 and < 128);
                Assert.IsTrue(block.TextLayout.Height >= viewport.Viewport.Height);
                Assert.IsTrue(block.Focus());
                window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, "a");
                window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "c");
                Assert.AreEqual(text, await window.Clipboard!.TryGetTextAsync());
                Assert.IsTrue(block.TextLayout.TextLines.Count < 128);
                viewport.Offset = new Vector(0, 100 * block.LineHeight);
                viewport.UpdateLayout();
                Assert.IsTrue(block.TextLayout.Height >= viewport.Offset.Y + viewport.Viewport.Height);
                Assert.IsTrue(block.TextLayout.TextLines.Count < 640);
                viewport.ScrollToEnd();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(block.TextLayout.TextLines.Count > 640);
                Assert.AreEqual(viewport.Extent.Height, viewport.Offset.Y + viewport.Viewport.Height, 1);
                var last = block.TextLayout.TextLines[^1];
                Assert.AreEqual(text.Length, last.FirstTextSourceIndex + last.Length);
            }
            finally
            {
                control.DataContext = null;
                window.Close();
            }
        });

    [TestMethod]
    public Task LongText_SameExtentFileSwitch_FillsTallViewportWithoutScrolling() =>
        HeadlessTest.RunAsync(async () =>
        {
            var second = Path.Combine(_directory, "second.txt");
            File.WriteAllText(_text, string.Concat(Enumerable.Repeat("first\n", 640)));
            File.WriteAllText(second, string.Concat(Enumerable.Repeat("second\n", 640)));
            using var model = new MouseQuickWindowViewModel();
            var control = new FilePreviewControl { DataContext = model, Height = 1900 };
            var window = new Window { Content = control, Width = 640, Height = 1900 };
            try
            {
                window.Show();
                await model.SetFilesAsync([_text, second]);
                Dispatcher.UIThread.RunJobs();
                var block = control.FindControl<SelectableTextBlock>("TextPreview")!;
                var viewport = control.FindControl<ScrollViewer>("TextViewport")!;
                var extent = viewport.Extent;
                Assert.IsGreaterThan(64 * block.LineHeight, viewport.Viewport.Height);
                Assert.IsTrue(block.TextLayout.Height >= viewport.Viewport.Height);
                await model.NextCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                Assert.StartsWith("second", block.Text!);
                Assert.AreEqual(extent, viewport.Extent);
                Assert.AreEqual(0d, viewport.Offset.Y);
                Assert.IsTrue(block.TextLayout.Height >= viewport.Viewport.Height);
                Assert.IsTrue(block.TextLayout.TextLines.Count < 640);
            }
            finally
            {
                control.DataContext = null;
                window.Close();
            }
        });

    [TestMethod]
    public Task LongText_WithFocus_PreservesQuickWindowNavigationAndShortText() =>
        HeadlessTest.RunAsync(async () =>
        {
            var path = Path.Combine(_directory, "long.txt");
            File.WriteAllText(path, string.Concat(Enumerable.Repeat("sample text\n", 640)));
            var model = new MouseQuickWindowViewModel();
            var window = new MouseQuickWindow { DataContext = model };
            try
            {
                window.Show();
                await model.SetFilesAsync([path, _text]);
                Dispatcher.UIThread.RunJobs();
                var block = window.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
                var viewport = block.FindAncestorOfType<ScrollViewer>()!;
                viewport.ScrollToEnd();
                Dispatcher.UIThread.RunJobs();
                Assert.IsGreaterThan(0d, viewport.Offset.Y);
                viewport.ScrollToHome();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0d, viewport.Offset.Y);
                viewport.PageDown();
                Dispatcher.UIThread.RunJobs();
                Assert.IsGreaterThan(0d, viewport.Offset.Y);
                Assert.IsTrue(block.Focus());
                window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
                Assert.IsNotNull(model.NextCommand.ExecutionTask);
                await model.NextCommand.ExecutionTask;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(_text, model.SelectedPath);
                Assert.AreEqual("Latest text preview", block.Text);
                Assert.AreEqual(0d, viewport.Offset.Y);
                Assert.AreEqual(0d, block.MinHeight);
                await model.PreviousCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0d, viewport.Offset.Y);
                Assert.IsTrue(block.TextLayout.TextLines.Count < 128);
                Assert.IsTrue(block.Focus());
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Assert.IsFalse(window.IsVisible);
            }
            finally
            {
                if (window.IsVisible) window.Close();
            }
        });

    [TestMethod]
    public Task FilePreviewControl_LargeArchive_RealizesOnlyVisibleRowsAndOpensLastFolder() =>
        HeadlessTest.RunAsync(async () =>
        {
            var path = Path.Combine(_directory, "folders.zip");
            using (var archive = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
            {
                for (var i = 0; i < 500; i++) archive.CreateEntry($"folder-{i}/child.txt");
            }

            using var model = new MouseQuickWindowViewModel();
            var control = new FilePreviewControl { DataContext = model };
            var window = new Window { Content = control, Width = 640, Height = 480 };
            try
            {
                window.Show();
                await model.SetFilesAsync([path]);
                Dispatcher.UIThread.RunJobs();
                var list = control.FindControl<ItemsControl>("EntriesList")!;
                Assert.AreEqual(500, list.ItemCount);
                Assert.IsNotNull(list.ContainerFromIndex(0));
                Assert.IsNull(list.ContainerFromIndex(499));
                list.ScrollIntoView(499);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(list.GetRealizedContainers().Count() < list.ItemCount);
                var last = list.ContainerFromIndex(499);
                Assert.IsNotNull(last);
                var button = last.GetVisualDescendants().OfType<Button>().Single();
                Assert.AreSame(model.OpenEntryCommand, button.Command);
                Assert.AreSame(model.Entries![499], button.CommandParameter);
                await model.OpenEntryCommand.ExecuteAsync(model.Entries[499]);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("child.txt", model.Entries!.Single().Name);
                Assert.IsNotNull(list.ContainerFromIndex(0));
            }
            finally
            {
                control.DataContext = null;
                window.Close();
            }
        });

    [TestMethod]
    public async Task FilePreviewControl_FolderAndZipNavigation_OpensSubfolderAndNavigatesUp()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var gb18030 = System.Text.Encoding.GetEncoding("GB18030");
            var archivePath = Path.Combine(_directory, "B站【大鱼DIY】3D打印机_朱雀V1.04全套资料.zip");
            using (var archive = System.IO.Compression.ZipFile.Open(archivePath, System.IO.Compression.ZipArchiveMode.Create, gb18030))
            {
                using var stream = archive.CreateEntry("B站【大鱼DIY】3D打印机_朱雀V1.04全套资料/打印件/损坏预览图.png").Open();
                stream.Write([0, 1, 2]);
            }

            using var model = new MouseQuickWindowViewModel();
            var control = new FilePreviewControl { DataContext = model };
            var window = new Window { Content = control, Width = 640, Height = 480 };
            try
            {
                window.Show();
                await model.SetFilesAsync([archivePath]);
                Dispatcher.UIThread.RunJobs();

                var navBar = control.FindControl<Border>("NavigationBar")!;
                var navUpButton = control.FindControl<Button>("NavigateUpButton")!;
                var openButton = control.FindControl<Button>("OpenUnsupportedFileButton")!;
                var confirmExtractButton = control.FindControl<Button>("ConfirmArchiveExtractButton")!;
                var dontAskCheckBox = control.FindControl<CheckBox>("DontAskArchiveExtractCheckBox")!;
                Assert.IsTrue(navBar.IsEffectivelyVisible);
                Assert.IsNotNull(model.Entries);
                Assert.AreEqual("B站【大鱼DIY】3D打印机_朱雀V1.04全套资料", model.Entries[0].Name);

                await model.OpenEntryCommand.ExecuteAsync(model.Entries[0]);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNotNull(model.Entries);
                Assert.AreEqual("打印件", model.Entries[0].Name);

                await model.OpenEntryCommand.ExecuteAsync(model.Entries[0]);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNotNull(model.Entries);
                Assert.AreEqual("损坏预览图.png", model.Entries[0].Name);

                await model.OpenEntryCommand.ExecuteAsync(model.Entries[0]);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(model.IsArchiveExtractPromptVisible);
                Assert.IsTrue(confirmExtractButton.IsEffectivelyVisible);
                Assert.IsTrue(dontAskCheckBox.IsEffectivelyVisible);
                Assert.IsFalse(openButton.IsEffectivelyVisible);

                await model.ConfirmArchiveExtractCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(model.IsArchiveExtractPromptVisible);
                Assert.IsNotNull(model.Message);
                Assert.IsTrue(openButton.IsEffectivelyVisible);
                Assert.AreSame(model.OpenFileCommand, openButton.Command);
                Assert.IsTrue(File.Exists(model.SelectedPath));

                await model.NavigateUpCommand.ExecuteAsync(null);
                await model.NavigateUpCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNotNull(model.Entries);
                Assert.AreEqual("打印件", model.Entries[0].Name);

                navUpButton.Command!.Execute(null);
                Dispatcher.UIThread.RunJobs();
                for (var attempt = 0; attempt < 20 && model.Entries?.FirstOrDefault()?.Name != "B站【大鱼DIY】3D打印机_朱雀V1.04全套资料"; attempt++)
                {
                    await Task.Delay(25);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.IsNotNull(model.Entries);
                Assert.AreEqual("B站【大鱼DIY】3D打印机_朱雀V1.04全套资料", model.Entries[0].Name);
            }
            finally
            {
                control.DataContext = null;
                window.Close();
            }
            return true;
        });
    }

    private class PreviewWindowServicesProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod!.Name switch
        {
            nameof(IWindowTool.MoveWindowToMouseScreenCenter) or nameof(IWindowTool.SetForegroundWindow)
                or nameof(IAppToolService.LoadIcon) => null,
            _ => throw new NotSupportedException(targetMethod.Name)
        };
    }
}
