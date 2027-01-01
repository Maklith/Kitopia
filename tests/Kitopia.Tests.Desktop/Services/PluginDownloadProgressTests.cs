using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.UI.UiControls.Plugin;
using Kitopia.Desktop.Features.ViewModel.Pages.plugin;
using Kitopia.Desktop.Pages;
using Kitopia.Feature.Localization;
using PluginCore;
using Rect = Avalonia.Rect;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class PluginDownloadProgressTests
{
    [TestMethod]
    [DataRow(480, 1, false)]
    [DataRow(900, 2, false)]
    [DataRow(480, 1, true)]
    [DataRow(900, 2, true)]
    [DataRow(1200, 3, false)]
    [DataRow(1500, 4, true)]
    public async Task MarketPluginCard_DownloadProgress_StaysInsideCardAndSeparatesStatusText(int width, int columns, bool dark)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var items = new List<PluginInfoUiHelper>();
            for (var index = 0; index < Math.Max(2, columns); index++)
            {
                var online = new OnlinePluginInfo
                {
                    NameSign = "layout_" + Guid.NewGuid().ToString("N"),
                    Name = index == 0 ? "Onnx CUDA推理环境" : "Onnx OpenVino推理环境",
                    LastVersion = "1.0.0", DescriptionShort = "官方拓展插件，提供推理环境",
                    AuthorNickname = index == 0 ? "Maklith with a long author name" : "Maklith",
                    DownloadCounts = 123456789, AvailablePlatforms = ["windows"],
                    Updatetime = new DateTime(2026, 10, 4)
                };
                items.Add(new PluginInfoUiHelper
                {
                    PluginBaseInfo = online.ToPluginBaseInfo(), OnlinePluginInfo = online, IsLocal = false,
                    AuthorName = online.AuthorNickname,
                    Icon = new WriteableBitmap(new PixelSize(1, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul),
                    AuthorAvatar = new WriteableBitmap(new PixelSize(1, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul)
                });
            }
            var progress = new PluginDownloadProgress(items[0].PluginBaseInfo, "1.0.0", 55, 100);
            PluginManager.ReportDownloadProgress(progress);
            var page = new MarketPage();
            // Populate the toolbar without creating the market VM, which starts a network request.
            var tabs = page.GetLogicalDescendants().OfType<TabStrip>().Single();
            tabs.ItemsSource = new[] { Lang.Get("lang.kitopia.plugins"), Lang.Get("lang.kitopia.scenarios"), Lang.Get("lang.kitopia.my_scenarios") };
            tabs.SelectedIndex = 0;
            var platform = page.GetLogicalDescendants().OfType<ComboBox>().Single();
            platform.ItemsSource = new[] { new Kitopia.Desktop.Features.ViewModel.Pages.PlatformOption(Lang.Get("lang.kitopia.all_platforms"), "") };
            platform.SelectedIndex = 0;
            var cards = page.FindControl<ItemsControl>("PluginCards")!;
            cards.ItemsSource = items;
            var window = new Window
            {
                Width = width, Height = columns == 1 ? 760 : 500,
                RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light,
                Background = new SolidColorBrush(Color.Parse(dark ? "#181818" : "#F5F6F8")),
                Content = page
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();

                var search = page.GetLogicalDescendants().OfType<TextBox>().Single(t => t.IsEffectivelyVisible);
                var tabBounds = new Rect(tabs.TranslatePoint(default, page)!.Value, tabs.Bounds.Size);
                var searchBounds = new Rect(search.TranslatePoint(default, page)!.Value, search.Bounds.Size);
                var filterBounds = new Rect(platform.TranslatePoint(default, page)!.Value, platform.Bounds.Size);
                Assert.IsTrue(searchBounds.Width > 160 && filterBounds.Width >= 200);
                Assert.IsFalse(tabBounds.Intersects(searchBounds) || tabBounds.Intersects(filterBounds) || searchBounds.Intersects(filterBounds));
                var pluginCards = cards.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "MarketPluginCard").ToArray();
                Assert.AreEqual(items.Count, pluginCards.Length);
                Assert.AreEqual(columns, pluginCards.Select(b => b.TranslatePoint(default, cards)!.Value.X).Distinct().Count());
                foreach (var pluginCard in pluginCards)
                {
                    var bounds = new Rect(pluginCard.TranslatePoint(default, page)!.Value, pluginCard.Bounds.Size);
                    Assert.IsTrue(new Rect(page.Bounds.Size).Contains(bounds), $"Card {bounds} exceeds page {page.Bounds.Size}.");
                    Assert.AreEqual((cards.Bounds.Width - (columns - 1) * 12) / columns, bounds.Width, 1d);
                }

                var bar = cards.GetVisualDescendants().OfType<ProgressBar>().Single(control => control.IsEffectivelyVisible);
                var card = bar.GetVisualAncestors().OfType<Border>().Single(control => control.Name == "MarketPluginCard");
                Assert.AreSame(items[0], card.DataContext);
                Assert.AreEqual(0.35, card.Background!.Opacity);
                var barBounds = new Rect(bar.TranslatePoint(default, card)!.Value, bar.Bounds.Size);
                Assert.IsTrue(new Rect(card.Bounds.Size).Contains(barBounds), $"Progress bounds {barBounds} exceed card bounds {card.Bounds.Size}; MinWidth={bar.MinWidth}.");
                Assert.IsTrue(bar.Bounds.Width > 0 && bar.Bounds.Height is > 0 and <= 4);
                var status = card.GetVisualDescendants().OfType<TextBlock>().Single(control => control.Text == items[0].Download!.StatusText);
                var statusBounds = new Rect(status.TranslatePoint(default, card)!.Value, status.Bounds.Size);
                Assert.IsFalse(statusBounds.Intersects(barBounds), "Status text must not overlay the progress track.");
                var author = card.GetVisualDescendants().OfType<TextBlock>().Single(control => control.Text == items[0].AuthorName);
                var authorBounds = new Rect(author.TranslatePoint(default, card)!.Value, author.Bounds.Size);
                Assert.IsFalse(authorBounds.Intersects(statusBounds));
                var downloadCount = card.GetVisualDescendants().OfType<TextBlock>().Single(control => control.Text == items[0].DownloadCountText);
                var countBounds = new Rect(downloadCount.TranslatePoint(default, card)!.Value, downloadCount.Bounds.Size);
                var version = card.GetVisualDescendants().OfType<TextBlock>().Single(control => control.Text == items[0].VersionAndDateText);
                var versionBounds = new Rect(version.TranslatePoint(default, card)!.Value, version.Bounds.Size);
                Assert.AreEqual(versionBounds.Top, countBounds.Top);
                Assert.IsTrue(versionBounds.Right <= countBounds.Left);
                Assert.IsTrue(new Rect(card.Bounds.Size).Contains(versionBounds));
                Assert.IsTrue(new Rect(card.Bounds.Size).Contains(authorBounds));
                Assert.IsTrue(countBounds.Bottom <= Math.Min(authorBounds.Top, statusBounds.Top));
                Assert.IsTrue(new Rect(card.Bounds.Size).Contains(countBounds));
                Assert.IsTrue(new Rect(card.Bounds.Size).Contains(statusBounds));
                Assert.IsTrue(bar.Foreground is ISolidColorBrush fill && fill.Color == Color.Parse(dark ? "#4CC2FF" : "#0064FA"));

                foreach (var next in new[]
                         {
                             progress with { DownloadedBytes = 0 },
                             progress with { DownloadedBytes = 1048576000, TotalBytes = null },
                             progress with { DownloadedBytes = 100, IsInstalling = true }
                         })
                {
                    PluginManager.ReportDownloadProgress(next);
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreEqual(barBounds, new Rect(bar.TranslatePoint(default, card)!.Value, bar.Bounds.Size));
                    var nextStatusBounds = new Rect(status.TranslatePoint(default, card)!.Value, status.Bounds.Size);
                    Assert.IsTrue(new Rect(card.Bounds.Size).Contains(nextStatusBounds));
                    Assert.IsFalse(nextStatusBounds.Intersects(barBounds));
                    Assert.IsFalse(nextStatusBounds.Intersects(authorBounds));
                }
            }
            finally
            {
                try { window.Close(); }
                finally
                {
                    PluginManager.ReportDownloadProgress(progress with { IsDownloading = false });
                    foreach (var item in items) item.Dispose();
                }
            }
        });
    }

    [TestMethod]
    public async Task DownloadProgress_RecreatedPages_ObserveActiveDownloadAndRemoveFailedInstallation()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var info = new PluginBaseInfo
            {
                NameSign = "progress_" + Guid.NewGuid().ToString("N"), Name = "Progress test",
                Version = "1.0.0", Description = "Download test"
            };
            var progress = new PluginDownloadProgress(info, "1.0.0", 25, 100);
            using var marketItem = new PluginInfoUiHelper { PluginBaseInfo = info };
            var originalPage = new PluginManagerPageViewModel();
            PluginManagerPageViewModel? reopenedPage = null;
            try
            {
                PluginManager.ReportDownloadProgress(progress);
                Assert.IsTrue(marketItem.IsDownloading);
                Assert.AreEqual(25d, marketItem.Download!.Percentage);
                Assert.AreEqual(1, originalPage.Items.Count(item => item.PluginBaseInfo.NameSign == info.NameSign));

                using var recreatedMarketItem = new PluginInfoUiHelper { PluginBaseInfo = info };
                reopenedPage = new PluginManagerPageViewModel();
                var reopenedDetail = new PluginDetailViewModel(recreatedMarketItem);
                var localItem = reopenedPage.Items.Single(item => item.PluginBaseInfo.NameSign == info.NameSign);
                Assert.IsNull(localItem.PluginLocalInfo);
                Assert.IsTrue(localItem.IsDownloading);
                Assert.AreEqual(25d, reopenedDetail.PluginInfo!.Download!.Percentage);
                Assert.IsFalse(localItem.CanRemove);
                Assert.IsFalse(localItem.CanSwitch);

                progress = progress with { DownloadedBytes = 75 };
                PluginManager.ReportDownloadProgress(progress);
                Assert.AreEqual(75d, marketItem.Download!.Percentage);
                Assert.AreEqual(75d, localItem.Download!.Percentage);
                Assert.AreEqual(75d, recreatedMarketItem.Download!.Percentage);

                progress = progress with { DownloadedBytes = 100, IsInstalling = true };
                PluginManager.ReportDownloadProgress(progress);
                Assert.AreEqual(100d, recreatedMarketItem.Download!.Percentage);
                Assert.IsTrue(localItem.Download!.IsInstalling);
                Assert.IsFalse(string.IsNullOrWhiteSpace(localItem.Download!.StatusText));

                PluginManager.ReportDownloadProgress(progress with { IsDownloading = false });
                Assert.IsFalse(marketItem.IsDownloading);
                Assert.IsNull(recreatedMarketItem.Download);
                Assert.IsFalse(originalPage.Items.Any(item => item.PluginBaseInfo.NameSign == info.NameSign));
                Assert.IsFalse(reopenedPage.Items.Any(item => item.PluginBaseInfo.NameSign == info.NameSign));
            }
            finally
            {
                PluginManager.ReportDownloadProgress(progress with { IsDownloading = false });
                WeakReferenceMessenger.Default.UnregisterAll(originalPage);
                foreach (var item in originalPage.Items) item.Dispose();
                if (reopenedPage is not null)
                {
                    WeakReferenceMessenger.Default.UnregisterAll(reopenedPage);
                    foreach (var item in reopenedPage.Items) item.Dispose();
                }
            }
        });
    }

    [TestMethod]
    [DataRow(400, 1, false)]
    [DataRow(900, 2, false)]
    [DataRow(900, 2, true)]
    [DataRow(1200, 3, false)]
    [DataRow(1500, 4, true)]
    public async Task PluginManagerPage_ResizesCardsAndKeepsDownloadAndFailureActionsSeparate(int width, int columns, bool dark)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var installed = new[]
            {
                new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "capture", Name = "Capture Tools",
                    Version = "1.4.0", Description = "截图标注、长截图与录屏工具。",
                    OptionalDependencies = new() { ["kitopiaffmpeg"] = "[1.0.0,2.0.0)" } } },
                new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "index", Name = "文档索引与全文搜索",
                    Version = "2.0.1", Description = "检索本地文档内容，在搜索窗口中快速定位匹配项。" } },
                new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "translate", Name = "Translate",
                    Version = "1.2.3", Description = "翻译选中的文本。" }, LoadFailed = true, LoadFailedReason = "缺少语言资源。" }
            };
            var progress = new PluginDownloadProgress(new PluginBaseInfo { NameSign = "media", Name = "Media Tools",
                Version = "1.1.0", Description = "视频转换、音频提取与文件压缩。" }, "1.1.0", 62, 100);
            var field = typeof(PluginManager).GetField("AllPluginInfos", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var previous = field.GetValue(null);
            var window = new Window { Width = width, Height = columns == 1 ? 1000 : 560,
                RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light,
                Background = new SolidColorBrush(Color.Parse(dark ? "#181818" : "#F5F6F8")) };
            PluginManagerPageViewModel? manager = null;
            try
            {
                field.SetValue(null, installed);
                PluginManager.ReportDownloadProgress(progress);
                manager = new PluginManagerPageViewModel();
                foreach (var item in manager.Items)
                {
                    item.OnlinePluginInfo = new OnlinePluginInfo
                    {
                        AvailablePlatforms = ["win-x64", "win-arm64"], AverageRating = 4.8,
                        RatingCount = item.PluginBaseInfo.NameSign == "capture" ? 27 : 0
                    };
                    item.AuthorName = "Kitopia";
                    item.Icon = new WriteableBitmap(new PixelSize(1, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                    item.AuthorAvatar = new WriteableBitmap(new PixelSize(1, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                    item.CanUpdate = item.PluginBaseInfo.NameSign == "capture";
                    item.CanUpdateVersion = "1.5.0";
                }
                var page = new PluginManagerPage { DataContext = manager };
                window.Content = page;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();

                var cards = page.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "PluginCard").ToArray();
                Assert.AreEqual(4, cards.Length);
                Assert.AreEqual(columns, cards.Select(card => card.TranslatePoint(default, page)!.Value.X).Distinct().Count());
                foreach (var card in cards)
                {
                    var cardBounds = new Rect(card.TranslatePoint(default, page)!.Value, card.Bounds.Size);
                    if (columns == 1)
                        Assert.IsTrue(cardBounds.Left >= 0 && cardBounds.Right <= page.Bounds.Width,
                            $"Card {cardBounds} overflows page width {page.Bounds.Width}.");
                    else
                        Assert.IsTrue(new Rect(page.Bounds.Size).Contains(cardBounds),
                            $"Card {cardBounds} exceeds page {page.Bounds.Size}.");
                    var item = (PluginInfoUiHelper)card.DataContext!;
                    var buttons = card.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
                    Assert.AreEqual(item.CanRemove, buttons.Any(b => b.Command == manager.DeleteCommand));
                    Assert.AreEqual(item.CanUpdate == true, buttons.Any(b => b.Command == manager.UpdateCommand));
                    if (item.CanUpdate == true)
                    {
                        var version = buttons.Single(b => ToolTip.GetTip(b) as string == item.CanUpdateVersion);
                        Assert.AreSame(manager.ShowPluginDetailCommand, version.Command);
                        Assert.AreSame(item, version.CommandParameter);
                    }
                    Assert.AreEqual(item.CanSwitch && item.PluginLocalInfo?.LoadFailed != true, buttons.Any(b => b.Command == manager.SwitchCommand));
                    Assert.AreEqual(item.IsDownloading, card.GetVisualDescendants().OfType<ProgressBar>().Any(b => b.IsEffectivelyVisible));
                }
            }
            finally
            {
                try { window.Close(); }
                finally
                {
                    if (manager is not null)
                    {
                        WeakReferenceMessenger.Default.UnregisterAll(manager);
                        foreach (var item in manager.Items) item.Dispose();
                    }
                    field.SetValue(null, previous);
                    PluginManager.ReportDownloadProgress(progress with { IsDownloading = false });
                }
            }
        });
    }

    [TestMethod]
    public async Task PluginManagerPage_UninstalledDownload_ShowsProgressAndUpdatesUnknownSize()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var info = new PluginBaseInfo
            {
                NameSign = "progress_" + Guid.NewGuid().ToString("N"), Name = "Progress test",
                Version = "1.0.0", Description = "Download test"
            };
            var progress = new PluginDownloadProgress(info, "1.0.0", 25, 100);
            PluginManager.ReportDownloadProgress(progress);
            var viewModel = new PluginManagerPageViewModel();
            var item = viewModel.Items.Single(item => item.PluginBaseInfo.NameSign == info.NameSign);
            item.OnlinePluginInfo = new OnlinePluginInfo { NameSign = info.NameSign, Name = info.Name, LastVersion = info.Version };
            item.AuthorName = "Test author";
            item.Icon = new WriteableBitmap(new PixelSize(1, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            item.AuthorAvatar = new WriteableBitmap(new PixelSize(1, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            var page = new PluginManagerPage { DataContext = viewModel };
            var window = new Window { Width = 850, Height = 500, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var bar = page.GetVisualDescendants().OfType<ProgressBar>().Single(control => control.IsEffectivelyVisible);
                Assert.AreEqual(25d, bar.Value);
                Assert.IsFalse(bar.IsIndeterminate);
                Assert.IsTrue(bar.IsEffectivelyEnabled);
                Assert.IsTrue(bar.Bounds.Width > 0);
                var initialStatus = item.Download!.StatusText;
                Assert.IsFalse(string.IsNullOrWhiteSpace(initialStatus));
                Assert.IsTrue(page.GetVisualDescendants().OfType<TextBlock>().Any(control => control.IsEffectivelyVisible && control.Text == initialStatus));
                Assert.IsFalse(page.GetVisualDescendants().OfType<Button>().Any(control => control.IsEffectivelyVisible &&
                    (control.Command == viewModel.DeleteCommand || control.Command == viewModel.ToPluginSettingPageCommand || control.Command == viewModel.UpdateCommand)));
                Assert.IsFalse(page.GetVisualDescendants().OfType<Grid>().Any(control => control.IsEffectivelyVisible && control.Classes.Contains("load-error")),
                    "A download without local installation info must not show failure overlays.");
                Assert.IsFalse(page.GetVisualDescendants().OfType<Button>().Any(control => control.IsEffectivelyVisible && control.Command == viewModel.RestartAppCommand));

                PluginManager.ReportDownloadProgress(progress with { DownloadedBytes = 1048576, TotalBytes = null });
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(bar.IsIndeterminate);
                var indeterminateStatus = item.Download!.StatusText;
                Assert.IsFalse(string.IsNullOrWhiteSpace(indeterminateStatus));
                Assert.AreNotEqual(initialStatus, indeterminateStatus);
                Assert.IsTrue(page.GetVisualDescendants().OfType<TextBlock>().Any(control => control.IsEffectivelyVisible && control.Text == indeterminateStatus));

                var localInfo = new PluginLocalInfo { PluginBaseInfo = info, LoadFailedReason = "Test failure" };
                item.PluginLocalInfo = localInfo;
                var installedPage = new PluginManagerPage { DataContext = viewModel };
                window.Content = installedPage;
                Dispatcher.UIThread.RunJobs();
                var loadFailure = installedPage.GetVisualDescendants().OfType<Grid>()
                    .Single(control => control.Classes.Contains("load-error"));
                var unloadFailure = ((Panel)loadFailure.Parent!).Children.OfType<Grid>()
                    .Single(control => control.GetVisualDescendants().OfType<Button>().Any(button => button.Command == viewModel.RestartAppCommand));
                Assert.IsFalse(unloadFailure.IsEffectivelyVisible);
                Assert.IsFalse(loadFailure.IsEffectivelyVisible);

                localInfo.UnloadFailed = true;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(unloadFailure.IsEffectivelyVisible);
                Assert.IsFalse(loadFailure.IsEffectivelyVisible);
                localInfo.UnloadFailed = false;
                localInfo.LoadFailedReason = "Cannot load plugin\nMissing dependency\nRequired version: 2.0\nInstalled version: 1.0";
                localInfo.LoadFailed = true;
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(unloadFailure.IsEffectivelyVisible);
                Assert.IsTrue(loadFailure.IsEffectivelyVisible);
                var reason = installedPage.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .Single(text => text.Text == localInfo.LoadFailedReason);
                Assert.IsTrue(reason.IsEffectivelyVisible && reason.IsEffectivelyEnabled);
                Assert.IsTrue(reason.TextLayout.TextLines.Count >= 4);
                item.PluginLocalInfo = null;

                item.Description = "Download test";
                item.VersionDetails =
                [
                    new VersionDetail
                    {
                        Id = 1,
                        Version = info.Version,
                        AvailablePlatforms = [PluginNetworkService.GetCurrentRuntimeIdentifier()],
                        CanDownload = true
                    }
                ];
                var detailViewModel = new PluginDetailViewModel(item);
                var detail = new PluginDetail { DataContext = detailViewModel };
                window.Content = detail;
                Dispatcher.UIThread.RunJobs();
                var detailBar = detail.GetVisualDescendants().OfType<ProgressBar>().Single(control => control.IsEffectivelyVisible);
                Assert.IsTrue(detailBar.IsIndeterminate);
                Assert.IsFalse(detail.GetVisualDescendants().OfType<Button>().Any(control => control.IsEffectivelyVisible && control.Command == detailViewModel.InstallVersionCommand));

                PluginManager.ReportDownloadProgress(progress with { DownloadedBytes = 50 });
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(50d, detailBar.Value);
                Assert.IsFalse(detailBar.IsIndeterminate);

                PluginManager.ReportDownloadProgress(progress with { IsDownloading = false });
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(detail.GetVisualDescendants().OfType<Button>().Any(control => control.IsEffectivelyVisible && control.Command == detailViewModel.InstallVersionCommand));
                Assert.IsFalse(detailBar.IsEffectivelyVisible);
            }
            finally
            {
                try { window.Close(); }
                finally
                {
                    PluginManager.ReportDownloadProgress(progress with { IsDownloading = false });
                    WeakReferenceMessenger.Default.UnregisterAll(viewModel);
                    foreach (var existing in viewModel.Items) existing.Dispose();
                }
            }
        });
    }

    [TestMethod]
    public async Task PluginDetail_OverlaySizeFollowsHostNotLoadedContent()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var host = new Ursa.Controls.OverlayDialogHost { HostId = "PluginDetailTest", IsAnimationDisabled = true };
            var window = new Window { Width = 1280, Height = 840, Content = host };
            using var item = new PluginInfoUiHelper
            {
                PluginBaseInfo = new PluginBaseInfo { Name = "Capture Tools", NameSign = "capture", Version = "1.0.0" },
                Description = "截图和标注工具。", AuthorName = "Kitopia", IsLocal = false, VersionDetails = [],
                AuthorAvatar = new WriteableBitmap(new PixelSize(1, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul)
            };
            var model = new PluginDetailViewModel(item);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var completion = Ursa.Controls.OverlayDialog.ShowCustomAsync<PluginDetail, PluginDetailViewModel, object>(
                    model, host.HostId, new Ursa.Controls.OverlayDialogOptions
                    {
                        CanLightDismiss = true, CanDragMove = false, IsCloseButtonVisible = false
                    });
                Dispatcher.UIThread.RunJobs();
                var detail = host.GetVisualDescendants().OfType<PluginDetail>().Single();
                var body = detail.GetVisualDescendants().OfType<ScrollViewer>().First();
                Rect DialogBounds() => new(detail.TranslatePoint(default, host)!.Value, detail.Bounds.Size);
                void Capture(string state)
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }

                Capture("short");
                var original = DialogBounds();
                Assert.AreEqual(new Size(800, 600), original.Size);
                Assert.AreEqual(host.Bounds.Size.Width / 2, original.Center.X, 1);
                Assert.AreEqual(host.Bounds.Size.Height / 2, original.Center.Y, 1);

                item.VersionDetails = Enumerable.Range(1, 12).Select(i => new VersionDetail
                {
                    Id = i, Version = $"1.0.{i}", Detail = "更新截图功能并改善兼容性。",
                    AvailablePlatforms = [PluginNetworkService.GetCurrentRuntimeIdentifier()], CanDownload = true
                }).ToList();
                Dispatcher.UIThread.RunJobs();
                Capture("versions");
                Assert.AreEqual(original, DialogBounds());
                Assert.IsTrue(body.Extent.Height > body.Viewport.Height);

                window.Width = 480;
                window.Height = 420;
                Dispatcher.UIThread.RunJobs();
                var compact = DialogBounds();
                Assert.AreEqual(new Rect(host.Bounds.Size).Deflate(20), compact);
                body.ScrollToEnd();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(body.Offset.Y > 0);
                Assert.AreEqual(compact, DialogBounds());
                Capture("compact");
                window.Width = 1280;
                window.Height = 840;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(original, DialogBounds());
                window.Width = 480;
                window.Height = 420;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(compact, DialogBounds());
                var close = detail.FindControl<Button>("CloseButton")!;
                var point = close.TranslatePoint(new Rect(close.Bounds.Size).Center, window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                await completion.WaitAsync(TimeSpan.FromSeconds(3));
            }
            finally
            {
                window.Close();
            }
            return true;
        });
    }

    [TestMethod]
    public async Task PluginDetail_IncompatibleRelease_HidesInstallButtonAndBlocksInstall()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var currentRid = PluginNetworkService.GetCurrentRuntimeIdentifier();
            var incompatibleRid = currentRid == "win-arm64" ? "win-x64" : "win-arm64";
            var info = new PluginBaseInfo
            {
                NameSign = "arch_" + Guid.NewGuid().ToString("N"),
                Name = "Architecture test",
                Version = "1.0.0",
                Description = "Architecture compatibility test"
            };
            var incompatibleRelease = new VersionDetail
            {
                Id = 1,
                Version = "1.0.0",
                AvailablePlatforms = [incompatibleRid],
                CanDownload = true
            };
            var compatibleRelease = new VersionDetail
            {
                Id = 2,
                Version = "0.9.0",
                AvailablePlatforms = [currentRid],
                CanDownload = true
            };
            using var item = new PluginInfoUiHelper
            {
                PluginBaseInfo = info,
                VersionDetails = [incompatibleRelease, compatibleRelease]
            };
            var detailViewModel = new PluginDetailViewModel(item);
            var detail = new PluginDetail { DataContext = detailViewModel };
            var marketPage = new MarketPage();
            var window = new Window { Width = 900, Height = 640, Content = detail };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var installButtons = detail.GetVisualDescendants().OfType<Button>()
                    .Where(control => control.IsEffectivelyVisible && control.Command == detailViewModel.InstallVersionCommand)
                    .ToList();
                Assert.HasCount(1, installButtons);
                Assert.AreSame(compatibleRelease, installButtons[0].CommandParameter);

                await detailViewModel.InstallVersionCommand.ExecuteAsync(incompatibleRelease);
                Assert.IsFalse(detailViewModel.IsInstalling);

                window.Content = marketPage;
                Dispatcher.UIThread.RunJobs();
                var platformComboBox = marketPage.GetVisualDescendants().OfType<ComboBox>().Single();
                Assert.IsGreaterThanOrEqualTo(200d, platformComboBox.MinWidth);
                Assert.IsTrue(double.IsNaN(platformComboBox.Width));
            }
            finally
            {
                window.Close();
            }
            return true;
        });
    }
}
