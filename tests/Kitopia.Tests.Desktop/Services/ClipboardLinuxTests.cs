using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Kitopia.Desktop.Platform.Linux;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using Window = Avalonia.Controls.Window;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class ClipboardLinuxTests
{
    [TestMethod]
    public Task Resolve_WithoutDesktopLifetime_DoesNotRequireAWindow() => HeadlessTest.RunAsync(async () =>
    {
        using var services = new ServiceCollection().AddTransient<IClipboardService, ClipboardLinux>()
            .BuildServiceProvider();
        var service = services.GetRequiredService<IClipboardService>();
        Assert.IsFalse(service.HasText());
        Assert.IsNull(service.GetText());
        Assert.IsFalse(service.SetText("not copied"));
        Assert.IsFalse(service.HasFiles());
        Assert.AreEqual(0, service.GetFiles().Count);
        Assert.IsFalse(service.HasImage());
        Assert.IsNull(service.GetImage());
        Assert.IsFalse(await service.SetImageAsync(default));
    });

    [TestMethod]
    public Task SetText_FromWorker_RoundTripsOnUiAndWorkerThreads() => HeadlessTest.RunAsync(async () =>
    {
        var window = new Window();
        try
        {
            window.Show();
            var service = new ClipboardLinux(window.Clipboard);
            const string text = "Kitopia 剪贴板\n第二行";
            Assert.IsTrue(await Task.Run(() => service.SetText(text)));
            Assert.IsTrue(service.HasText());
            Assert.AreEqual(text, service.GetText());
            Assert.IsFalse(service.HasImage());
            Assert.IsFalse(service.HasFiles());
            await window.Clipboard!.SetTextAsync("replacement");
            Assert.AreEqual("replacement", await Task.Run(service.GetText));
            await window.Clipboard!.ClearAsync();
            Assert.IsFalse(service.HasText());
            Assert.IsNull(service.GetText());
        }
        finally
        {
            window.Close();
        }
    });

    [TestMethod]
    public Task GetFiles_LocalFilesAndFolders_PreservesPathsInOrder() => HeadlessTest.RunAsync(async () =>
    {
        var window = new Window();
        try
        {
            window.Show();
            var path = typeof(ClipboardLinuxTests).Assembly.Location;
            var directory = Path.GetDirectoryName(path)!;
            using var file = await window.StorageProvider.TryGetFileFromPathAsync(path);
            using var folder = await window.StorageProvider.TryGetFolderFromPathAsync(directory);
            Assert.IsNotNull(file);
            Assert.IsNotNull(folder);
            await window.Clipboard!.SetFilesAsync([file, folder]);
            var service = new ClipboardLinux(window.Clipboard);
            Assert.IsTrue(service.HasFiles());
            var paths = service.GetFiles();
            Assert.AreEqual(2, paths.Count);
            Assert.AreEqual(path, paths[0]);
            Assert.AreEqual(directory, Path.TrimEndingDirectorySeparator(paths[1]));
        }
        finally
        {
            window.Close();
        }
    });

    [TestMethod]
    public Task SetImageAsync_CallerReleasesPixels_ClipboardRetainsImage() => HeadlessTest.RunAsync(async () =>
    {
        var window = new Window();
        try
        {
            window.Show();
            var service = new ClipboardLinux(window.Clipboard);
            using (var source = new Mat(2, 3, MatType.CV_8UC4, new Scalar(17, 83, 129, 255)))
            {
                source.Set(0, 0, new Vec4b(0, 0, 0, 0));
                Assert.IsTrue(await service.SetImageAsync(new ScreenCaptureResult { Source = source }));
                Assert.IsFalse(source.IsDisposed);
            }
            Assert.IsTrue(service.HasImage());
            Assert.IsFalse(await service.SetImageAsync(default));
            using var image = service.GetImage();
            Assert.IsNotNull(image);
            Assert.AreEqual(2, image.Rows);
            Assert.AreEqual(3, image.Cols);
            Assert.AreEqual(MatType.CV_8UC4, image.Type());
            Assert.AreEqual(new Vec4b(0, 0, 0, 0), image.At<Vec4b>(0, 0));
            Assert.AreEqual(new Vec4b(17, 83, 129, 255), image.At<Vec4b>(1, 2));
        }
        finally
        {
            window.Close();
        }
    });
}
