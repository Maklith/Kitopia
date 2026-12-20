using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.ViewModel.Pages;
using Kitopia.Desktop.Pages;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using Rect = Avalonia.Rect;

namespace KitopiaTest.Pages;

[TestClass]
[DoNotParallelize]
public sealed class DesktopPageLayoutTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Home_ResizesActionGroupsWithoutLosingCommands()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(MouseHotKeyTests));
        await session.Dispatch(() =>
        {
            using var services = new ServiceCollection().BuildServiceProvider();
            var registry = new ActionRegistry(services);
            foreach (var action in KitopiaActions.Create(services)) registry.Register(action);
            var model = new HomePageViewModel(registry);
            var page = new HomePage { DataContext = model };
            var window = new Window { Width = 380, Height = 720, Content = page };
            try
            {
                window.Show();
                foreach (var (width, columns) in new[] { (380, 1), (900, 2), (1200, 3), (1500, 4), (400, 1) })
                {
                    window.Width = width;
                    window.RequestedThemeVariant = columns == 3 ? ThemeVariant.Dark : ThemeVariant.Light;
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    var buttons = page.GetVisualDescendants().OfType<Button>().Where(b => b.CommandParameter is IAction).ToArray();
                    Assert.AreEqual(registry.GetActions(ActionSurface.Home).Count, buttons.Length);
                    Assert.AreEqual(columns, buttons.Select(b => b.TranslatePoint(default, page)!.Value.X).Distinct().Count());
                    foreach (var button in buttons)
                    {
                        Assert.AreSame(model.ExecuteActionCommand, button.Command);
                        Assert.AreSame(button.DataContext, button.CommandParameter);
                        var x = button.TranslatePoint(default, page)!.Value.X;
                        Assert.IsTrue(x >= 19 && x + button.Bounds.Width <= width - 19 && button.Bounds.Width >= 300);
                    }
                    if (width is not (380 or 1200)) continue;
                    using var frame = window.CaptureRenderedFrame();
                    Assert.IsNotNull(frame);
                    var path = Path.Combine(TestContext.TestRunResultsDirectory!, $"home-{width}.png");
                    frame.Save(path);
                    TestContext.AddResultFile(path);
                }
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [TestMethod]
    public async Task IndexStatus_StatisticsReflowAndMaintenanceActionsRemainReachable()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(MouseHotKeyTests));
        await session.Dispatch(() =>
        {
            using var index = new IndexService();
            using var model = new IndexStatusPageViewModel(index, null!, null!, null!)
            {
                Status = IndexStatusSnapshot.Empty with
                {
                    TotalEntries = 14528, ApplicationEntries = 128, DocumentEntries = 12000, ImageEntries = 2400,
                    TextVectorEntries = 8200, ImageVectorEntries = 1800, IsRebuilding = true,
                    TotalFileItems = 14400, CompletedFileItems = 10000, CurrentOperation = "lang.kitopia.indexing_files",
                    CurrentItem = @"D:\Documents\Kitopia\Design\Desktop\2026\December\Reports\Quarterly project summary.pdf"
                }
            };
            var page = new IndexStatusPage { DataContext = model };
            var scroll = (ScrollViewer)page.Content!;
            var window = new Window { Width = 380, Height = 380, Content = page };
            try
            {
                window.Show();
                foreach (var (width, columns) in new[] { (380, 2), (620, 3), (960, 6) })
                {
                    window.Width = width;
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    var counts = page.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("count")).ToArray();
                    Assert.HasCount(6, counts);
                    Assert.AreEqual(columns, counts.Select(t => t.TranslatePoint(default, page)!.Value.X).Distinct().Count());
                    Assert.AreEqual(0d, scroll.ScrollBarMaximum.X);
                    Assert.IsTrue(scroll.ScrollBarMaximum.Y > 0);
                    var progress = page.GetVisualDescendants().OfType<ProgressBar>().Single(p => p.Maximum == 14400);
                    Assert.AreEqual(10000d, progress.Value);
                    scroll.ScrollToEnd();
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    var actions = page.GetVisualDescendants().OfType<WrapPanel>().Single(p => p.Children.OfType<Button>().Count() == 4);
                    foreach (var button in actions.Children.OfType<Button>())
                    {
                        var rect = new Rect(button.TranslatePoint(default, page)!.Value, button.Bounds.Size);
                        Assert.IsTrue(new Rect(page.Bounds.Size).Contains(rect), $"Action {rect} outside {page.Bounds.Size}");
                        Assert.IsNotNull(button.Command);
                    }
                }
                window.Height = 800;
                scroll.ScrollToHome();
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                using var frame = window.CaptureRenderedFrame();
                Assert.IsNotNull(frame);
                var path = Path.Combine(TestContext.TestRunResultsDirectory!, "index-status.png");
                frame.Save(path);
                TestContext.AddResultFile(path);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }
}
