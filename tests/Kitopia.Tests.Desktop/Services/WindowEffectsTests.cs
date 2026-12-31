using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Services;
using Kitopia.Feature.Avalonia;
using Kitopia.Desktop.Windows;
using SkiaSharp;
#if WINDOWS
using Vanara.InteropServices;
using Vanara.PInvoke;
#endif

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class WindowEffectsTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task PageEntrance_InterruptAndFinish_DoNotRetainHosts() => HeadlessTest.RunAsync(async () =>
    {
        var previous = Motion.IsEnabled;
        var window = new Window { Width = 200, Height = 100 };
        var entrance = new PageEntrance(horizontal: true);
        try
        {
            Motion.IsEnabled = true;
            window.Show();
            var interrupted = Interrupt(window, entrance);
            var final = new Border { RenderTransform = new TranslateTransform() };
            window.Content = final;
            Dispatcher.UIThread.RunJobs();
            await entrance.PlayAsync(final, reverse: true).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.AreEqual(1d, final.Opacity);
            Assert.AreEqual(0d, ((TranslateTransform)final.RenderTransform!).X);
            Dispatcher.UIThread.RunJobs();
            GC.Collect();
            Assert.IsFalse(interrupted.IsAlive, "Cached forward and reverse animations must release the previous target.");
            Motion.IsEnabled = false;
            Assert.IsTrue(entrance.PlayAsync(final).IsCompletedSuccessfully);
            Assert.AreEqual(1d, final.Opacity);
            Assert.AreEqual(0d, ((TranslateTransform)final.RenderTransform!).X);
        }
        finally
        {
            Motion.IsEnabled = previous;
            entrance.Cancel();
            window.Close();
        }

        static WeakReference Interrupt(Window owner, PageEntrance entrance)
        {
            var transform = new TranslateTransform();
            var target = new Border { RenderTransform = transform };
            owner.Content = target;
            Dispatcher.UIThread.RunJobs();
            var forward = entrance.PlayAsync(target);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(target.Opacity < 1 && transform.X > 0);
            var backward = entrance.PlayAsync(target, reverse: true);
            Assert.IsTrue(forward.IsCompletedSuccessfully);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(target.Opacity < 1 && transform.X < 0);
            entrance.Cancel();
            Assert.IsTrue(backward.IsCompletedSuccessfully);
            Assert.AreEqual(1d, target.Opacity);
            Assert.AreEqual(0d, transform.X);
            owner.Content = null;
            return new WeakReference(target);
        }
    });

    [TestMethod]
    public Task CardGrid_UsesItsOwnWidthAcrossBreakpoints() => HeadlessTest.RunAsync(() =>
    {
        var grid = new Avalonia.Controls.Primitives.UniformGrid { Classes = { "kitopia-cards" } };
        for (var i = 0; i < 6; i++) grid.Children.Add(new Border { Height = 20 });
        var window = new Window { Content = grid, Width = 1600, Height = 300 };
        try
        {
            window.Show();
            foreach (var (width, expected) in new[] { (699, 1), (700, 2), (1060, 3), (1420, 4), (600, 1) })
            {
                grid.Width = width;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(expected, grid.Columns, $"width={width}");
                Assert.AreEqual(grid.Children[0].Bounds.Y, grid.Children[expected - 1].Bounds.Y);
                Assert.IsTrue(grid.Children[expected].Bounds.Y > grid.Children[0].Bounds.Y);
            }
        }
        finally { window.Close(); }
    });

    [TestMethod]
    public Task EntryMotion_UnmatchAndDetachCancelAndReleaseTargets() => HeadlessTest.RunAsync(() =>
    {
        var previous = Motion.IsEnabled;
        var window = new Window { Width = 200, Height = 100 };
        try
        {
            Motion.IsEnabled = true;
            window.Show();
            var unmatched = Interrupt(window, true);
            var detached = Interrupt(window, false);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            GC.Collect();
            Assert.IsFalse(unmatched.IsAlive);
            Assert.IsFalse(detached.IsAlive);
            GC.KeepAlive(window);
        }
        finally
        {
            Motion.IsEnabled = previous;
            window.Close();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference Interrupt(Window window, bool unmatch)
        {
            var target = new Border { Classes = { "kitopia-enter-up" } };
            window.Content = target;
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(target.Opacity < 1);
            if (unmatch) target.Classes.Remove("kitopia-enter-up");
            else window.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(1d, target.Opacity);
            window.Content = null;
            return new WeakReference(target);
        }
    });

    [TestMethod]
    public Task EntryMotion_OptedInTargets_AnimateWhenShown() => HeadlessTest.RunAsync(() =>
    {
        (Control Target, string Motion)[] targets =
        [
            (new Border(), "scale"), (new Border(), "up"), (new StackPanel(), "up"),
            (new StackPanel(), "slide-left"), (new StackPanel(), "fade"), (new Grid(), "fade"),
            (new TextBlock(), "fade"), (new SelectableTextBlock(), "fade"),
            (new TreeView(), "fade"), (new DataGrid(), "fade")
        ];
        var host = new StackPanel();
        var window = new Window { Content = host, Width = 400, Height = 400 };
        try
        {
            foreach (var (target, motion) in targets)
            {
                target.IsVisible = false;
                target.Classes.Add("kitopia-enter-" + motion);
                host.Children.Add(target);
            }
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var animated = new HashSet<Control>();
            foreach (var target in host.Children.Append(host))
            {
                target.PropertyChanged += (_, e) =>
                {
                    if (e.Property == Visual.OpacityProperty && target.Opacity < 1) animated.Add(target);
                };
                target.IsVisible = true;
            }
            for (var i = 0; i < 3; i++)
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
            }
            foreach (var (target, motion) in targets)
                Assert.IsTrue(animated.Contains(target), $"{target.GetType().Name}: {motion}");
            Assert.IsFalse(animated.Contains(host));
        }
        finally
        {
            window.Close();
        }
    });

#if WINDOWS
    [TestMethod]
    public async Task PowerBroadcast_OffStandardAndHighSavings_UpdatesExistingAndNewWindows()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var application = (Kitopia.Desktop.App)Application.Current!;
            var callback = typeof(Kitopia.Desktop.App).GetMethod("OnWindowPowerBroadcast", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var settingGuid = (Guid)typeof(Kitopia.Desktop.App).GetField("EnergySaverSettingGuid", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var window = new Window { Classes = { "acrylic" } };
            window.Show();
            try
            {
                foreach (var status in new uint[] { 0, 1, 0, 2, 0 })
                {
                    var setting = new User32.POWERBROADCAST_SETTING
                    {
                        PowerSetting = settingGuid,
                        DataLength = sizeof(uint),
                        Data = BitConverter.GetBytes(status)
                    };
                    using var payload = SafeCoTaskMemHandle.CreateFromStructure(setting);
                    object[] args = [IntPtr.Zero, (uint)User32.WindowMessage.WM_POWERBROADCAST,
                        (IntPtr)User32.PowerBroadcastType.PBT_POWERSETTINGCHANGE, payload.DangerousGetHandle(), false];
                    callback.Invoke(application, args);
                    Assert.IsFalse((bool)args[4], "Avalonia must still receive power messages.");
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreEqual(status == 0 ? 0.55 : 1.0, window.Background!.Opacity);
                    Assert.AreEqual(status == 0 ? WindowTransparencyLevel.AcrylicBlur : WindowTransparencyLevel.None,
                        window.TransparencyLevelHint.Single());

                    var reopened = new Window { Classes = { "acrylic" } };
                    reopened.Show();
                    try
                    {
                        Assert.AreEqual(window.Background.Opacity, reopened.Background!.Opacity);
                        Assert.AreEqual(window.TransparencyLevelHint.Single(), reopened.TransparencyLevelHint.Single());
                    }
                    finally
                    {
                        reopened.Close();
                    }

                    setting.PowerSetting = Guid.Empty;
                    setting.Data = BitConverter.GetBytes(status == 0 ? 1u : 0u);
                    using var unrelatedPayload = SafeCoTaskMemHandle.CreateFromStructure(setting);
                    args[3] = unrelatedPayload.DangerousGetHandle();
                    callback.Invoke(application, args);
                    Assert.AreEqual(status == 0 ? 0.55 : 1.0, window.Background.Opacity,
                        "Other power settings must not affect window backgrounds.");
                }
            }
            finally
            {
                window.Close();
            }
            return true;
        });
    }
#endif

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task WindowEffects_StartupAndRuntimeChanges_UseOpaqueThemeBackgroundWhenDisabled(bool dark, bool initiallyEnabled)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var application = (Kitopia.Desktop.App)Application.Current!;
            application.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var updateEffects = typeof(Kitopia.Desktop.App).GetMethod("SetWindowEffectsEnabled", BindingFlags.Instance | BindingFlags.NonPublic)!;
            updateEffects.Invoke(application, [initiallyEnabled]);
            var main = new MainWindow { Width = 900, Height = 600, WindowState = WindowState.Normal };
            main.Opened -= typeof(MainWindow).GetMethod("FirstOpenEventHandler", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<EventHandler>(main);
            main.Closing -= typeof(MainWindow).GetMethod("Window_OnClosing", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<EventHandler<WindowClosingEventArgs>>(main);
            var notification = new NotificationInboxWindow();
            try
            {
                main.Show();
                notification.Show();
                foreach (var enabled in new[] { initiallyEnabled, false, true, false })
                {
                    updateEffects.Invoke(application, [enabled]);
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsTrue(application.TryGetResource("SemiBackground0Color", application.ActualThemeVariant, out var resource));
                    var expectedColor = (Color)resource!;
                    foreach (var window in new Window[] { main, notification })
                    {
                        var background = window.Background as ISolidColorBrush;
                        Assert.IsNotNull(background);
                        Assert.AreEqual(expectedColor, background.Color);
                        Assert.AreEqual(enabled ? 0.55 : 1.0, background.Opacity);
                        Assert.AreEqual(enabled ? WindowTransparencyLevel.AcrylicBlur : WindowTransparencyLevel.None,
                            window.TransparencyLevelHint.Single());
                        var fallback = window.TransparencyBackgroundFallback as ISolidColorBrush;
                        Assert.IsNotNull(fallback);
                        Assert.AreEqual(expectedColor, fallback.Color);
                        Assert.AreEqual(1.0, fallback.Opacity);
                    }
                }

                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                using var frame = main.CaptureRenderedFrame();
                Assert.IsNotNull(frame);
                var screenshot = Path.Combine(TestContext.TestRunDirectory!, $"window-effects-{dark}-{initiallyEnabled}.png");
                frame.Save(screenshot, PngBitmapEncoderOptions.Default);
                TestContext.AddResultFile(screenshot);
                using var bitmap = SKBitmap.Decode(screenshot);
                var pixel = bitmap.GetPixel(2, 100);
                var color = ((ISolidColorBrush)main.Background!).Color;
                Assert.AreEqual(new SKColor(color.R, color.G, color.B, 255), pixel,
                    "The sidebar background must be fully opaque so a black compositor backdrop cannot darken it.");

                application.RequestedThemeVariant = dark ? ThemeVariant.Light : ThemeVariant.Dark;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(application.TryGetResource("SemiBackground0Color", application.ActualThemeVariant, out var changedResource));
                var changedColor = (Color)changedResource!;
                Assert.AreNotEqual(color, changedColor);
                Assert.AreEqual(changedColor, ((ISolidColorBrush)main.Background!).Color);
                Assert.AreEqual(1.0, main.Background!.Opacity);
            }
            finally
            {
                notification.ClosePermanently();
                main.Close();
            }
            return true;
        });
    }
}
