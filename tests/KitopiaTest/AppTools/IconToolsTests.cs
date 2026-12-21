using Avalonia;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Platform.Windows;
using Kitopia.Desktop.Platform.Windows.AppTools;
using PluginCore;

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
