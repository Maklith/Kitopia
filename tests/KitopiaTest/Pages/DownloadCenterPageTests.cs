using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Converter;
using Kitopia.Desktop.Features.Services.Downloads;
using Kitopia.Desktop.Features.ViewModel.Pages;
using Kitopia.Desktop.Pages;
using Kitopia.Desktop.Startup;
using Kitopia.Feature.Downloads;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace KitopiaTest.Pages;

[TestClass]
[DoNotParallelize]
public sealed class DownloadCenterPageTests
{
    public TestContext TestContext { get; set; } = null!;

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Kitopia.Desktop.App>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia();

    [TestMethod]
    public async Task DownloadsRoute_ResolvesPageAndUpdatesBulkControlsForMixedStates()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(DownloadCenterPageTests));
        await session.Dispatch(() =>
        {
            var previousServices = ServiceManager.Services;
            using var services = new ServiceCollection().AddDesktopUiAndScenarios().BuildServiceProvider();
            var window = new Window { Width = 390, Height = 620 };
            try
            {
                ServiceManager.Services = services;
                var page = new ViewLocator().Convert("downloads", typeof(UserControl), null, CultureInfo.InvariantCulture)
                    as DownloadCenterPage;
                Assert.IsNotNull(page);
                var vm = (DownloadCenterPageViewModel)page.DataContext!;
                var empty = page.FindControl<TextBlock>("EmptyStateText")!;
                var pause = page.FindControl<Button>("PauseAllButton")!;
                var resume = page.FindControl<Button>("ResumeAllButton")!;
                // Host the actual content independently of the application-wide download queue.
                var content = page.Content;
                page.Content = null;
                window.DataContext = vm;
                window.Content = content;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(empty.IsEffectivelyVisible);
                Assert.IsFalse(pause.IsEffectivelyEnabled);
                Assert.IsFalse(resume.IsEffectivelyEnabled);

                var first = CreateTask("client");
                first.SetState(DownloadState.Downloading);
                first.SetProgress(512, 1024, 256);
                var second = CreateTask("plugin");
                second.SetState(DownloadState.Paused);
                var queued = CreateTask("scenario");
                vm.UpdateTasks([first, second, queued]);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(empty.IsEffectivelyVisible);
                Assert.IsTrue(pause.IsEffectivelyEnabled);
                Assert.IsTrue(resume.IsEffectivelyEnabled);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                foreach (var button in window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
                {
                    var rect = new Avalonia.Rect(button.TranslatePoint(default, window)!.Value, button.Bounds.Size);
                    Assert.IsTrue(new Avalonia.Rect(window.Bounds.Size).Contains(rect), $"Button {rect} outside narrow window");
                }
                using var frame = window.CaptureRenderedFrame();
                Assert.IsNotNull(frame);
                var path = Path.Combine(TestContext.TestRunResultsDirectory!, "download-center.png");
                frame.Save(path);
                TestContext.AddResultFile(path);
                pause.Command!.Execute(null);
                Assert.AreEqual(DownloadState.Paused, first.State);
                Assert.IsFalse(pause.IsEffectivelyEnabled);
                resume.Command!.Execute(null);
                Assert.AreEqual(DownloadState.Downloading, first.State);
                Assert.AreEqual(DownloadState.Downloading, second.State);
                Assert.AreEqual(DownloadState.Queued, queued.State);
                Assert.IsFalse(resume.IsEffectivelyEnabled);
            }
            finally
            {
                window.Close();
                ServiceManager.Services = previousServices;
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task DownloadCard_UpdatesProgressAndActionsAndOnlyShowsVerifiedAfterCompletion()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(DownloadCenterPageTests));
        await session.Dispatch(() =>
        {
            var previousLanguage = Lang.Current.Language;
            var vm = new DownloadCenterPageViewModel();
            var task = CreateTask("plugin");
            task.SetState(DownloadState.Downloading);
            task.SetProgress(512, 1024, 256);
            vm.UpdateTasks([task]);
            var row = vm.Tasks.Single();
            var template = new DownloadCenterPage().FindControl<ItemsControl>("DownloadTasks")!.ItemTemplate;
            var cards = new ItemsControl { ItemsSource = vm.Tasks, ItemTemplate = template };
            var window = new Window { Width = 360, Height = 460, Content = cards };
            Button ActionButton(string name) => cards.GetVisualDescendants().OfType<Button>()
                .Single(button => button.IsEffectivelyVisible && Equals(button.Content, name));
            bool HasText(string text) => cards.GetVisualDescendants().OfType<TextBlock>()
                .Any(label => label.IsEffectivelyVisible && label.Text == text);
            try
            {
                Lang.Current.UseLanguage("en-US");
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var bar = cards.GetVisualDescendants().OfType<ProgressBar>().Single();
                Assert.AreEqual(50d, bar.Value);
                Assert.IsTrue(HasText("256 B/s"));
                ActionButton("Pause").Command!.Execute(null);
                Assert.AreEqual(DownloadState.Paused, task.State);
                ActionButton("Resume").Command!.Execute(null);
                Assert.AreEqual(DownloadState.Downloading, task.State);
                task.SetProgress(1024, 1024, 256);
                task.SetState(DownloadState.Verifying);
                vm.UpdateTasks([task]);
                Assert.AreSame(row, vm.Tasks.Single());
                Assert.IsTrue(bar.IsIndeterminate);
                Assert.IsTrue(HasText("Verifying"));
                Assert.IsFalse(HasText("Verified and complete"));
                task.SetState(DownloadState.Completed);
                vm.UpdateTasks([task]);
                Assert.AreEqual(100d, bar.Value);
                Assert.IsFalse(bar.IsIndeterminate);
                Assert.IsTrue(HasText("Verified and complete"));
                Assert.IsFalse(cards.GetVisualDescendants().OfType<Button>().Any(button => button.IsEffectivelyVisible));
                Lang.Current.UseLanguage("zh-CN");
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(HasText("已验证并完成"));
                var failed = CreateTask("scenario");
                failed.SetState(DownloadState.Failed, "Checksum mismatch");
                vm.UpdateTasks([failed]);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(cards.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .Any(label => label.IsEffectivelyVisible && label.Text == "Checksum mismatch"));
                var queued = CreateTask("client");
                vm.UpdateTasks([queued]);
                Dispatcher.UIThread.RunJobs();
                ActionButton("取消").Command!.Execute(null);
                Assert.IsTrue(queued.CancellationToken.IsCancellationRequested);
            }
            finally
            {
                window.Close();
                Lang.Current.UseLanguage(previousLanguage);
            }
        }, CancellationToken.None);
    }

    private static DownloadTask CreateTask(string kind) => new(new ArtifactManifest(
        Guid.NewGuid(), kind, "1.0.0", 1, "any", $"{kind}.zip", 1024, new string('a', 64), DateTimeOffset.UtcNow), $"{kind}.zip");
}
