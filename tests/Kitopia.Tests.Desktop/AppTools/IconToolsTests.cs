using System.Diagnostics;
using Avalonia;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Platform.Windows;
using Kitopia.Desktop.Platform.Windows.AppTools;
using PluginCore;
using Vanara.PInvoke;

namespace KitopiaTest.AppTools;

[TestClass]
[DoNotParallelize]
public sealed class IconToolsTests
{
    [TestMethod]
    public void GetIconFromImageList_ReturnedIcon_RemainsUsableAfterNativeHandleIsReleased()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Shell icons require Windows.");
            return;
        }

        using var icon = IconTools.GetIconFromImageList(Environment.SystemDirectory);
        Assert.IsNotNull(icon);
        using var bitmap = icon.ToBitmap();
        Assert.IsTrue(bitmap.Width > 0 && bitmap.Height > 0);
    }

    [TestMethod]
    public async Task LoadIconBitmap_UncachedWindowsSources_ReleaseUserAndGdiObjects()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Icon handle accounting requires Windows.");
            return;
        }

        await HeadlessTest.RunAsync(() =>
        {
            var root = Directory.CreateTempSubdirectory("Kitopia-IconTools-");
            try
            {
                var image = Path.Combine(root.FullName, "image.png");
                var console = Path.Combine(root.FullName, "console.msc");
                var shell = Path.Combine(Environment.SystemDirectory, "shell32.dll");
                var pe = typeof(Kitopia.Desktop.App).Assembly.Location;
                using var process = Process.GetCurrentProcess();
                using var probe = System.Drawing.Icon.ExtractIcon(shell, 0, 48);
                Assert.IsNotNull(probe);
                Assert.IsTrue(User32.GetGuiResources(process.Handle, User32.GR.GR_USEROBJECTS) > 0,
                    "The USER counter must see a live HICON.");

                // Failed decodes must not keep the files open or prevent a later successful load.
                File.WriteAllText(image, "invalid image");
                File.WriteAllText(console, "<MMC_ConsoleFile>");
                Assert.IsNull(IconTools.LoadIconBitmap(image, image));
                Assert.IsNull(IconTools.LoadIconBitmap(console, console));
                using (var source = new System.Drawing.Bitmap(96, 32))
                    source.Save(image, System.Drawing.Imaging.ImageFormat.Png);
                File.WriteAllText(console, """
                    <MMC_ConsoleFile><VisualAttributes><Icon File="shell32.dll" Index="0" /></VisualAttributes></MMC_ConsoleFile>
                    """);

                CheckBalance("PNG", () => IconTools.LoadIconBitmap(image, image));
                CheckBalance("MSC", () => IconTools.LoadIconBitmap(console, console));
                CheckBalance("indexed DLL", () => IconTools.LoadIconBitmap(shell + ",0", shell));
                CheckBalance("PE fallback", () => IconTools.GetIconByPe(pe));
                CheckBalance("image list", () => IconTools.LoadIconBitmap(root.FullName, root.FullName));

                void CheckBalance(string name, Func<Avalonia.Media.Imaging.Bitmap?> load)
                {
                    // Load below the shared cache so each iteration really acquires and releases its resources.
                    void LoadOnce()
                    {
                        using var bitmap = load();
                        Assert.IsNotNull(bitmap, name);
                        Assert.AreEqual(new PixelSize(64, 64), bitmap.PixelSize, name);
                    }

                    LoadOnce();
                    var user = User32.GetGuiResources(process.Handle, User32.GR.GR_USEROBJECTS);
                    var gdi = User32.GetGuiResources(process.Handle, User32.GR.GR_GDIOBJECTS);
                    for (var i = 0; i < 16; i++) LoadOnce();
                    Assert.IsTrue(User32.GetGuiResources(process.Handle, User32.GR.GR_USEROBJECTS) <= user + 2,
                        $"{name} retained USER objects after repeated extraction.");
                    Assert.IsTrue(User32.GetGuiResources(process.Handle, User32.GR.GR_GDIOBJECTS) <= gdi + 2,
                        $"{name} retained GDI objects after repeated extraction.");
                }
            }
            finally
            {
                root.Delete(true);
            }

            return Task.CompletedTask;
        }, HeadlessTest.Profile.Icons);
    }

    [TestMethod]
    public async Task ScenarioIcon_LoadsFromUserDataAndRefreshesAfterReplacement()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var scenario = new Kitopia.Desktop.Features.CustomScenario.CustomScenario();
            var path = KitopiaPaths.GetCustomScenarioIconPath(scenario.Uuid);
            using var broken = new Kitopia.Desktop.Features.CustomScenario.CustomScenario();
            var brokenPath = KitopiaPaths.GetCustomScenarioIconPath(broken.Uuid);
            var service = new AppToolService();
            try
            {
                File.WriteAllText(brokenPath, "invalid image");
                service.LoadIcon(broken);
                async Task ReplaceAndLoad(int height)
                {
                    using var bitmap = new SkiaSharp.SKBitmap(64, height);
                    bitmap.Erase(SkiaSharp.SKColors.Green);
                    using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                    File.WriteAllBytes(path, png.AsSpan());
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(height));
                    scenario.Icon = null;
                    var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    scenario.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(scenario.Icon) && scenario.Icon != null) loaded.TrySetResult();
                    };
                    service.LoadIcon(scenario);
                    await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.AreEqual(new PixelSize(64, height), scenario.Icon!.PixelSize);
                }
                await ReplaceAndLoad(64);
                Assert.IsNull(broken.Icon);
                await ReplaceAndLoad(32);
                var search = new SearchViewItem
                {
                    ItemDisplayName = "Scenario", OnlyKey = "scenario:" + scenario.Uuid, FileType = FileType.自定义情景
                };
                service.LoadIcon(search);
                Assert.AreSame(scenario.Icon, search.Icon);
            }
            finally
            {
                File.Delete(path);
                File.Delete(brokenPath);
            }
        }, HeadlessTest.Profile.Icons);
    }

    [TestMethod]
    [DataRow("folder", false)]
    [DataRow("文件夹_📁_𠀀", false)]
    [DataRow("已删除的文件夹_📁", true)]
    public async Task LoadIcon_FolderPath_LoadsAndCachesIcon(string folderName, bool deleteBeforeLoading)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Shell icons require Windows.");
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"Kitopia-IconTools-{Guid.NewGuid():N}");
        var path = Path.Combine(root, folderName);
        Directory.CreateDirectory(path);
        if (deleteBeforeLoading) Directory.Delete(path);
        try
        {
            await HeadlessTest.RunAsync(async () =>
            {
                var service = new AppToolService();
                var item = new SearchViewItem { ItemDisplayName = folderName, OnlyKey = path, FileType = FileType.文件夹 };
                var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                item.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(SearchViewItem.Icon) && item.Icon != null)
                        loaded.TrySetResult();
                };
                service.LoadIcon(item);
                await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsNotNull(item.Icon);
                Assert.AreEqual(new PixelSize(64, 64), item.Icon.PixelSize);

                var cachedItem = new SearchViewItem { ItemDisplayName = folderName, OnlyKey = path, FileType = FileType.文件夹 };
                service.LoadIcon(cachedItem);
                Assert.AreSame(item.Icon, cachedItem.Icon);
                Dispatcher.UIThread.RunJobs();
                Assert.AreSame(item.Icon, cachedItem.Icon);
            }, HeadlessTest.Profile.Icons);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
