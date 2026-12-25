using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Features.Utils.ImageTools;
using Kitopia.Desktop.Controls.Capture;
using Kitopia.Desktop.SDKs;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.ExMethod;
using PluginCore.Notifications;
using Serilog;
using Ursa.Controls;
using Math = System.Math;
using MouseButton = Avalonia.Input.MouseButton;
using Point = Avalonia.Point;
using Rect = Avalonia.Rect;
using Size = Avalonia.Size;
using Window = Avalonia.Controls.Window;

namespace Kitopia.Desktop.Windows;

public partial class ScreenCaptureWindow : Window
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<ScreenCaptureWindow>();
    private WindowInfo _currentWindowInfo;
    private Point _pointerStartPoint;
    private readonly ScreenCaptureInfo _screenCaptureInfo;
    private Point _startPoint;
    private readonly List<WindowInfo> _windowInfos;
    private readonly List<ScreenCaptureInfo> _screens;
    private bool _isAddingTool;
    private bool _isFinished;

    private Button? _lastTool;
    private CaptureToolBase? _currentCaptureControl;

    private SelectionState _currentSelectionState = SelectionState.None;

    private 截图工具 _currentTool = 截图工具.无;
    public readonly Stack<ScreenCaptureRedoInfo> RedoStack = new();
    private RenderTargetBitmap? _renderTargetBitmap;
    private bool _selectBytesMode;
    private Action<ScreenCaptureResult>? _selectBytesModeAction;
    private Action? _selectBytesModeCancelAction;
    private bool _selectMode;
    private Action<ScreenCaptureInfo>? _selectModeAction;

    private readonly int _pixelWidth;
    private readonly int _pixelHeight;
    private readonly int _combinedMinX;
    private readonly int _combinedMinY;
    private readonly WriteableBitmap? _magnifierBmp;
    private const int MagnifierSize = 11; // 11x11 grid

    public ScreenCaptureWindow(IEnumerable<ScreenCaptureResult> screenCaptureResults)
    {
        InitializeComponent();
        RecordingToolbar.IsVisible = ServiceManager.Services.GetService<IScreenRecordingService>() is not null;
        AddHandler(KeyDownEvent, OnKeyDownTunnel, RoutingStrategies.Tunnel);
        _windowInfos = ServiceManager.Services.GetRequiredService<IScreenCaptureManager>().GetAllWindowInfo();
        var results = screenCaptureResults.ToList();
        _screens = results.Select(r => r.Info).ToList();

        try
        {
            if (results.Count > 0 && results.All(r => r.Info.ScreenInfo.HasValue))
            {
                var minX = results.Min(r => r.Info.ScreenInfo!.Value.X);
                var minY = results.Min(r => r.Info.ScreenInfo!.Value.Y);
                _combinedMinX = minX;
                _combinedMinY = minY;
                var width = results.Max(r => r.Info.ScreenInfo!.Value.X + r.Info.ScreenInfo!.Value.Width) - minX;
                var height = results.Max(r => r.Info.ScreenInfo!.Value.Y + r.Info.ScreenInfo!.Value.Height) - minY;

                if (width > 0 && height > 0)
                {
                    using var combinedMat = new Mat(height, width, MatType.CV_8UC4, Scalar.All(0));
                    foreach (var result in results)
                    {
                        if (result.Source is not { IsDisposed: false }) continue;
                        var x = result.Info.ScreenInfo!.Value.X;
                        var y = result.Info.ScreenInfo!.Value.Y;
                        if (x - minX >= 0 && y - minY >= 0 && x + result.Source.Width <= width && y + result.Source.Height <= height)
                        {
                            using var roiMat = combinedMat[new OpenCvSharp.Rect(x - minX, y - minY, result.Source.Width, result.Source.Height)];
                            result.Source.CopyTo(roiMat);
                        }
                    }

                    Image.Source = combinedMat.ToAWriteableBitmap();
                    _pixelWidth = combinedMat.Width;
                    _pixelHeight = combinedMat.Height;
                    _screenCaptureInfo = new ScreenCaptureInfo
                    {
                        ScreenCaptureType = ScreenCaptureType.屏幕,
                        ScreenInfo = new PluginCore.Rect(minX, minY, width, height)
                    };
                    Position = new PixelPoint(minX, minY);
                    var scaling = Screens.Primary?.Scaling ?? 1.0;
                    Width = width / scaling;
                    Height = height / scaling;

                    _magnifierBmp = new WriteableBitmap(new PixelSize(MagnifierSize, MagnifierSize), new Vector(96, 96), PixelFormat.Bgra8888);
                    MagnifierImage.Source = _magnifierBmp;
                }
            }

            WindowState = WindowState.Normal;
            WindowDecorations = WindowDecorations.None;
            Background = new SolidColorBrush(Colors.Black);
            ShowInTaskbar = false;
            if (!Debugger.IsAttached) Topmost = true;
            CanResize = false;
            IsVisible = true;
            WeakReferenceMessenger.Default.Register<string, string>(this, "ScreenCapture", (_, message) =>
            {
                switch (message)
                {
                    case "Close":
                        Close();
                        break;
                    case "Selected":
                        _currentSelectionState = SelectionState.Selected;
                        Cursor?.Dispose();
                        Cursor = Cursor.Default;
                        break;
                }
            });
        }
        catch
        {
            ReleaseBitmaps();
            throw;
        }
    }

    private bool _isClosed;
    private bool _isLongCapturing;
    private bool _isWaitingForLongCaptureClick;
    private TaskCompletionSource<PixelPoint?>? _longCaptureClickTaskSource;
    private LongScreenshotProgressWindow? _longCaptureProgress;

    private async void RecordingSettingsConfirmed(ScreenRecordingSettings settings)
    {
        if (TryGetSelectedBitmapRect(out _, out var absoluteRect) == false) return;
        var recordingService = ServiceManager.Services.GetService<IScreenRecordingService>();
        if (recordingService is null) return;
        var captureInfo = GetSelectedScreenCaptureInfo();
        var selectionCenterX = absoluteRect.X + absoluteRect.Width / 2;
        var selectionCenterY = absoluteRect.Y + absoluteRect.Height / 2;
        var selectedScreen = _screens.FirstOrDefault(screen => screen.ScreenInfo is { } bounds &&
            selectionCenterX >= bounds.X && selectionCenterX < bounds.X + bounds.Width &&
            selectionCenterY >= bounds.Y && selectionCenterY < bounds.Y + bounds.Height);
        if (settings.Mode == ScreenRecordingMode.FullScreen)
        {
            if (selectedScreen.ScreenInfo is not { } fullScreenBounds)
            {
                ShowWindowNotice(Lang.Get("lang.kitopia.notice"),
                    Lang.Get("lang.kitopia.screen_recording_select_display"), PluginCore.Notifications.NotificationSeverity.Warning);
                return;
            }
            captureInfo = selectedScreen with
            {
                ScreenCaptureType = ScreenCaptureType.屏幕,
                RequestRect = new PluginCore.Rect(0, 0, fullScreenBounds.Width, fullScreenBounds.Height),
                WindowInfo = null
            };
        }
        if (settings.Mode == ScreenRecordingMode.Window)
        {
            var selectedWindow = _currentWindowInfo.Hwnd != IntPtr.Zero
                ? _currentWindowInfo
                : captureInfo.WindowInfo;
            if (selectedWindow is null || selectedWindow.Value.Hwnd == IntPtr.Zero)
            {
                ShowWindowNotice(Lang.Get("lang.kitopia.notice"),
                    Lang.Get("lang.kitopia.screen_recording_select_window"), PluginCore.Notifications.NotificationSeverity.Warning);
                return;
            }
            captureInfo = captureInfo with
            {
                ScreenCaptureType = ScreenCaptureType.窗口,
                WindowInfo = selectedWindow,
                RequestRect = selectedWindow.Value.Rect
            };
        }
        if (settings.Mode != ScreenRecordingMode.Window &&
            captureInfo is { ScreenInfo: { } screen, RequestRect: { } region } &&
            (region.X < 0 || region.Y < 0 || (long)region.X + region.Width > screen.Width ||
             (long)region.Y + region.Height > screen.Height))
        {
            ShowWindowNotice(Lang.Get("lang.kitopia.notice"),
                Lang.Get("lang.kitopia.screen_recording_region_must_fit_display"), PluginCore.Notifications.NotificationSeverity.Warning);
            return;
        }
        using var cancellation = new CancellationTokenSource();
        var clock = new Stopwatch();
        Task? recordingTask = null;
        var showRegionBorder = settings.Mode == ScreenRecordingMode.Region;
        ScreenRecordingBorderWindow? border = null;
        ScreenRecordingControllerWindow? controller = null;
        Exception? failure = null;
        try
        {
            Hide();
            clock.Start();
            nint? borderHandle = null;
            if (showRegionBorder)
            {
                border = new ScreenRecordingBorderWindow(captureInfo);
                border.Show();
                borderHandle = border.TryGetPlatformHandle()?.Handle ??
                    throw new InvalidOperationException("The recording region outline could not be initialized.");
                recordingService.ConfigureClickThroughOverlay(borderHandle.Value);
            }
            controller = new ScreenRecordingControllerWindow(captureInfo, clock, async () =>
            {
                cancellation.Cancel();
                if (recordingTask is null) return;
                try { await recordingTask; }
                catch (OperationCanceledException) { }
                catch { }
            }, recordingService);
            controller.Show();
            var controllerHandle = controller.TryGetPlatformHandle()?.Handle ??
                throw new InvalidOperationException("The recording controls could not be initialized.");
            var excludedWindowHandles = new List<nint> { controllerHandle };
            if (borderHandle is { } handle) excludedWindowHandles.Add(handle);
            recordingTask = recordingService.RecordAsync(captureInfo, settings, excludedWindowHandles,
                () => Dispatcher.UIThread.Post(Close), cancellation.Token);
            await recordingTask;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception) { failure = exception; }
        finally
        {
            controller?.Close();
            border?.Close();
            clock.Stop();
            if (!_isClosed)
            {
                Show();
                Activate();
            }
        }

        if (failure is not null)
        {
            Logger.Error(failure, "屏幕录制失败");
            ServiceManager.Services.GetService<PluginCore.Notifications.INotificationService>()?.NotifyAsync(Lang.Get("lang.kitopia.error"),
                Lang.Get("lang.kitopia.screen_recording_failed"), PluginCore.Notifications.NotificationSeverity.Error);
        }
        else if (File.Exists(settings.OutputPath))
        {
            ServiceManager.Services.GetRequiredService<PluginCore.Notifications.INotificationService>()?.NotifyAsync(new PluginCore.Notifications.NotificationMessage
            {
                Title = Lang.Get("lang.kitopia.success"),
                Body = Lang.Get("lang.kitopia.screen_recording_saved"),
                Severity = PluginCore.Notifications.NotificationSeverity.Success,
                OnClick = () => ServiceManager.Services.GetRequiredService<IDesktopShell>()
                    .OpenFolderAndSelect(settings.OutputPath)
            });
        }
    }

    private async void LongCaptureButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_isLongCapturing || ServiceManager.Services.GetRequiredService<IScreenCaptureManager>() is not IScrollingScreenCapture capture)
            return;
        var captureInfo = GetSelectedScreenCaptureInfo();
        if (captureInfo.RequestRect is not { Width: > 0, Height: > 0 } ||
            !TryGetSelectedBitmapRect(out _, out var absoluteRect))
        {
            ShowWindowNotice(Lang.Get("lang.kitopia.notice"),
                Lang.Get("lang.kitopia.select_a_region_first"), PluginCore.Notifications.NotificationSeverity.Warning);
            return;
        }

        _isLongCapturing = true;
        Mat? accumulator = null;
        LongScreenshotProgressWindow? progress = null;
        using var stop = new CancellationTokenSource();
        try
        {
            ToolBar.IsVisible = false;
            LongCaptureTooltip.IsVisible = true;
            _isWaitingForLongCaptureClick = true;
            _longCaptureClickTaskSource = new TaskCompletionSource<PixelPoint?>();
            var confirmedAt = await _longCaptureClickTaskSource.Task;
            _isWaitingForLongCaptureClick = false;
            LongCaptureTooltip.IsVisible = false;
            if (confirmedAt is null || _isClosed) return;

            using var finish = new CancellationTokenSource();
            var manual = 0;
            Hide();
            var input = capture.WatchInput(absoluteRect, confirmedAt.Value.X, confirmedAt.Value.Y, () =>
            {
                if (Interlocked.Exchange(ref manual, 1) != 0) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (progress is { Completion.IsCompleted: false }) progress.ShowManualScrollHint();
                });
            }, () =>
            {
                Interlocked.Exchange(ref manual, 1);
                Dispatcher.UIThread.Post(() =>
                {
                    if (stop.IsCancellationRequested || !_isLongCapturing || _isClosed) return;
                    if (progress is { Completion.IsCompleted: false }) progress.Close();
                    stop.Cancel();
                });
            });
            using var inputSubscription = input?.Subscription;

            await Task.Delay(150);
            if (_isClosed || stop.IsCancellationRequested) return;

            var scrollStep = input?.ScrollDown;
            progress = _longCaptureProgress = new LongScreenshotProgressWindow();
            var selection = new PixelRect(absoluteRect.X, absoluteRect.Y, absoluteRect.Width, absoluteRect.Height);
            var fitsOutside = progress.TryPositionOutside(selection, confirmedAt.Value);
            progress.Show();
            var excluded = progress.TryGetPlatformHandle() is { } handle && capture.TryExcludeWindowFromCapture(handle.Handle);
            if (excluded) progress.EnableDragging();
            if (!fitsOutside && !excluded)
            {
                ShowWindowNotice(Lang.Get("lang.kitopia.notice"),
                    Lang.Get("lang.kitopia.scrolling_screenshot_no_preview_space"), PluginCore.Notifications.NotificationSeverity.Warning);
                return;
            }

            var scrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            var previewVersion = 0;
            var processingFrame = 0;
            var versionAtScroll = -1;
            var unchangedScrolls = 0;
            var scrolls = 0;
            scrollTimer.Tick += (_, _) =>
            {
                if (_isClosed || progress.Completion.IsCompleted || Volatile.Read(ref manual) != 0 || scrollStep is null)
                {
                    scrollTimer.Stop();
                    return;
                }

                if (Volatile.Read(ref processingFrame) != 0) return;

                if (scrolls == 50 || (unchangedScrolls == 1 && previewVersion == versionAtScroll))
                {
                    scrollTimer.Stop();
                    progress.ShowAutoScrollHint(paused: true);
                    return;
                }

                try
                {
                    if (!scrollStep())
                    {
                        progress.ShowAutoScrollHint(paused: true);
                        return;
                    }
                }
                catch (Exception exception)
                {
                    Logger.Warning(exception, "自动滚动失败，长截图切换为手动滚动");
                    Interlocked.Exchange(ref manual, 1);
                    scrollTimer.Stop();
                    progress.ShowManualScrollHint();
                    return;
                }

                progress.ShowAutoScrollHint(paused: false);
                unchangedScrolls = previewVersion == versionAtScroll ? unchangedScrolls + 1 : 0;
                versionAtScroll = previewVersion;
                scrolls++;
            };
            if (scrollStep is null || Volatile.Read(ref manual) != 0) progress.ShowManualScrollHint();

            var capturing = capture.CaptureAsync(captureInfo, frame =>
            {
                if (stop.IsCancellationRequested || frame.Empty()) return;
                Volatile.Write(ref processingFrame, 1);
                try
                {
                    if (accumulator is null) accumulator = frame.Clone();
                    else if (!ImageStitcher.TryAppend(accumulator, frame)) return;

                    var image = accumulator;
                    Dispatcher.UIThread.Invoke(() =>
                    {
                        if (progress.Completion.IsCompleted) return;
                        progress.UpdateImage(image);
                        previewVersion++;
                        if (!scrollTimer.IsEnabled && scrollStep is not null && scrolls < 50 && Volatile.Read(ref manual) == 0)
                            scrollTimer.Start();
                    });
                }
                finally
                {
                    Volatile.Write(ref processingFrame, 0);
                }
            }, finish.Token, stop.Token);
            bool finishing;
            try
            {
                if (await Task.WhenAny(progress.Completion, capturing) == capturing)
                {
                    await capturing;
                    throw new InvalidOperationException("The scrolling capture session ended unexpectedly.");
                }

                finishing = await progress.Completion;
                if (finishing && !_isClosed)
                {
                    finish.Cancel();
                    await capturing;
                    finishing = !stop.IsCancellationRequested;
                }
            }
            finally
            {
                scrollTimer.Stop();
                stop.Cancel();
                try { await capturing; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }

            if (!finishing || _isClosed) return;
            if (accumulator is null)
            {
                ShowWindowNotice(Lang.Get("lang.kitopia.error"),
                    Lang.Get("lang.kitopia.initial_capture_failed"), PluginCore.Notifications.NotificationSeverity.Error);
                return;
            }
            var copied = await ServiceManager.Services.GetRequiredService<IClipboardService>()
                .SetImageAsync(new ScreenCaptureResult { Info = captureInfo, Source = accumulator });
            if (!copied)
            {
                ShowWindowNotice(Lang.Get("lang.kitopia.screenshot_failed"),
                    Lang.Get("lang.kitopia.unable_to_copy_to_clipboard"), PluginCore.Notifications.NotificationSeverity.Error);
                return;
            }

            if (!_isClosed) Close();
            WeakReferenceMessenger.Default.Send<string, string>("Close", "ScreenCapture");
            ServiceManager.Services.GetService<PluginCore.Notifications.INotificationService>()?.NotifyAsync(Lang.Get("lang.kitopia.success"),
                Lang.Get("lang.kitopia.scrolling_screenshot_copied_to_clipboard"), PluginCore.Notifications.NotificationSeverity.Success);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.Error(ex, "长截图发生异常");
            if (!_isClosed)
                ShowWindowNotice(Lang.Get("lang.kitopia.error"),
                    Lang.Format("lang.kitopia.messages.scrolling_screenshot_failed_value", ex.Message), PluginCore.Notifications.NotificationSeverity.Error);
        }
        finally
        {
            stop.Cancel();
            if (progress is { Completion.IsCompleted: false }) progress.Close();
            _longCaptureProgress = null;
            accumulator?.Dispose();
            _longCaptureClickTaskSource = null;
            _isWaitingForLongCaptureClick = false;
            _isLongCapturing = false;
            if (!_isClosed && !_isFinished)
            {
                LongCaptureTooltip.IsVisible = false;
                ToolBar.IsVisible = true;
                if (!IsVisible) Show();
            }
        }
    }

    public void SetToSelectMode(Action<ScreenCaptureInfo> selectModeAction)
    {
        _selectMode = true;
        this._selectModeAction = selectModeAction;
    }

    public void SetToSelectBytesMode(Action<ScreenCaptureResult> selectBytesModeAction,
        Action selectBytesModeCancelAction)
    {
        _selectBytesMode = true;
        this._selectBytesModeAction = selectBytesModeAction;
        this._selectBytesModeCancelAction = selectBytesModeCancelAction;
    }


    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        ColorPicker.PaletteColors =
        [
            Colors.Red,
            Colors.Yellow,
            Colors.Purple,
            Colors.Orange,
            Colors.Gray,
            Colors.Black,
            Colors.White,
            Colors.Pink,
            Colors.Cyan,
            Colors.Lime,
            Colors.Violet,
            Colors.Aqua,
            Colors.Gold,
            Colors.Chartreuse,
            Colors.Chocolate,
            Colors.Coral,
            Colors.CornflowerBlue,
            Colors.DeepSkyBlue,
            Colors.Fuchsia,
            Colors.Goldenrod,
            Colors.GreenYellow,
            Colors.HotPink,
            Colors.LawnGreen
        ];
        ColorPicker.Color = Colors.Red;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        SelectBox.LocationOrSizeChanged += LocationOrSizeChanged;
        StrokeWidth.ValueChanged += StrokeWidthOnValueChanged;
        StrokeWidth2.ValueChanged += StrokeWidth2OnValueChanged;

    }

    private void StrokeWidth2OnValueChanged(object? sender, ValueChangedEventArgs<int> e) {
        StrokeWidth.Value = (double)e.NewValue! ;
    }


    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        SelectBox.LocationOrSizeChanged -= LocationOrSizeChanged;
        StrokeWidth.ValueChanged -= StrokeWidthOnValueChanged;
        StrokeWidth2.ValueChanged -= StrokeWidth2OnValueChanged;
        _longCaptureClickTaskSource?.TrySetResult(null);
        if (_longCaptureProgress is { Completion.IsCompleted: false } progress) progress.Close();
        ReleaseBitmaps();
        WeakReferenceMessenger.Default.Unregister<string, string>(this, "ScreenCapture");

        if (_selectBytesMode && !_isFinished) _selectBytesModeCancelAction?.Invoke();

        base.OnClosed(e);
    }

    private void ReleaseBitmaps()
    {
        var imageBitmap = Image.Source as Bitmap;
        Image.Source = null;
        imageBitmap?.Dispose();
        var mosaicBitmap = MosaicImage.Source as Bitmap;
        MosaicImage.Source = null;
        MosaicImage.OpacityMask = null;
        mosaicBitmap?.Dispose();
        MagnifierImage.Source = null;
        _magnifierBmp?.Dispose();
        _renderTargetBitmap?.Dispose();
        _renderTargetBitmap = null;
    }



    private void UpdateBrushCursor()
    {
        if (_currentSelectionState != SelectionState.Selected) return;

        if (_currentTool is 截图工具.马赛克 or 截图工具.批准)
        {
            var scaling = 1.0;
            var screen = Screens.ScreenFromPoint(Position);
            if (screen != null) scaling = screen.Scaling;

            // 画笔真实直径
            double diameter = StrokeWidth.Value + (_currentTool == 截图工具.马赛克 ? 5 : 0);
            // 光标边框厚度
            double cursorStrokeThickness = 2;
            
            // 为了防止边框被裁剪，逻辑边界需要比真实直径大一个边框厚度（因为 Stroke 是居中绘制的）
            double logicalSize = diameter + cursorStrokeThickness;
            
            var pixelSize = (int)Math.Round(logicalSize * scaling, MidpointRounding.AwayFromZero);
            if (pixelSize < 1) pixelSize = 1;

            var renderTargetBitmap = new RenderTargetBitmap(new PixelSize(pixelSize, pixelSize), new Vector(96 * scaling, 96 * scaling));
            var ellipse = new Ellipse
            {
                Stroke = new SolidColorBrush(ColorPicker.Color),
                StrokeThickness = cursorStrokeThickness,
                Width = diameter,
                Height = diameter
            };

            // 测量和排列使用逻辑总大小，这样圆形就能居中且边框完全保留
            ellipse.Measure(new Size(logicalSize, logicalSize));
            ellipse.Arrange(new Rect(new Point(0, 0), new Size(logicalSize, logicalSize)));
            renderTargetBitmap.Render(ellipse);
            
            SelectBox.Cursor?.Dispose();
            SelectBox.Cursor = new Cursor(renderTargetBitmap, new PixelPoint(pixelSize / 2, pixelSize / 2));
        }
        else
        {
            SelectBox.Cursor?.Dispose();
            SelectBox.Cursor = new Cursor(StandardCursorType.SizeAll);
        }
    }

    private void StrokeWidthOnValueChanged(object? sender, RangeBaseValueChangedEventArgs valueChangedEventArgs)
    {
        var newValue = valueChangedEventArgs.NewValue;

        if (_currentTool == 截图工具.马赛克)
        {
            MosaicCanvas.StrokeThickness = 5 + newValue;
            _renderTargetBitmap?.Render(MosaicCanvas);
        }
        
        UpdateBrushCursor();
    }

    private void LocationOrSizeChanged(object? sender, LocationOrSizeChangedEventArgs locationOrSizeChangedEventArgs)
    {
        UpdateSelectBox();
        UpdateToolBar();
    }

    private void OnKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isWaitingForLongCaptureClick)
        {
            e.Handled = true;
            _longCaptureClickTaskSource?.TrySetResult(null);
            return;
        }
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
        if (_isFinished || _isLongCapturing || _isWaitingForLongCaptureClick) return;
        if (_currentSelectionState is not (SelectionState.Selected or SelectionState.WindowSelecting)) return;
        if (!SelectBox.IsVisible || !TryGetSelectedBitmapRect(out _, out _)) return;

        if (e.Source is Visual source && source.FindAncestorOfType<TextBox>(includeSelf: true) is not null) return;
        if (FocusManager?.GetFocusedElement() is Visual focused
            && focused.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        if (FocusManager?.GetFocusedElement() is Visual focusedElement
            && (focusedElement.FindAncestorOfType<TextBox>(includeSelf: true) is not null || TopLevel.GetTopLevel(focusedElement) != this))
            return;

        e.Handled = true;
        FinnishCapture();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape)
        {
            if (_currentSelectionState == SelectionState.Selected)
            {
                if (Redo()) return;
                WeakReferenceMessenger.Default.Send<string, string>("Close", "ScreenCapture");
            }

            WeakReferenceMessenger.Default.Send<string, string>("Close", "ScreenCapture");
        }

        if (e.Key == Key.B) WindowState = WindowState.Maximized;

        if (e.Key == Key.C)
        {
             if (ColorInspector.IsVisible)
             {
                 var hex = ColorHex.Text;
                 if (!string.IsNullOrEmpty(hex))
                 {
                     ServiceManager.Services.GetService<IClipboardService>()?.SetText(hex);
                     ShowWindowNotice(Lang.Get("lang.kitopia.copied_successfully"), Lang.Format("lang.kitopia.messages.copied_hex_value", hex), PluginCore.Notifications.NotificationSeverity.Success);
                     e.Handled = true;
                     return;
                 }
             }
             else 
             {
                 WindowState = WindowState.Normal;
             }
        }
        
        if (ColorInspector.IsVisible)
        {
            if (e.Key == Key.R)
            {
                var rgb = ColorRgb.Text?.Replace("RGB: ", "");
                if (!string.IsNullOrEmpty(rgb))
                {
                    ServiceManager.Services.GetService<IClipboardService>()?.SetText(rgb);
                    ShowWindowNotice(Lang.Get("lang.kitopia.copied_successfully"), Lang.Format("lang.kitopia.messages.copied_rgb_value", rgb), PluginCore.Notifications.NotificationSeverity.Success);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.H)
            {
                var hsv = ColorHsv.Text?.Replace("HSV: ", "");
                if (!string.IsNullOrEmpty(hsv))
                {
                    ServiceManager.Services.GetService<IClipboardService>()?.SetText(hsv);
                    ShowWindowNotice(Lang.Get("lang.kitopia.copied_successfully"), Lang.Format("lang.kitopia.messages.copied_hsv_value", hsv), PluginCore.Notifications.NotificationSeverity.Success);
                     e.Handled = true;
                }
            }
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_currentSelectionState is SelectionState.Pressed or SelectionState.MoveSelecting)
        {
            _currentSelectionState = SelectionState.None;
            SelectBox.ContentRect = new Rect(_pointerStartPoint, new Size(0, 0));
            SelectBox.IsVisible = false;
            UpdateSelectBox();
        }
    }

    private void CompletedSelection()
    {
        if (_currentSelectionState == SelectionState.Selected) return;
        if (_currentSelectionState == SelectionState.MoveSelecting) _startPoint = _pointerStartPoint;
        _currentSelectionState = SelectionState.Selected;
        var selectionRect = SelectBox.ContentRect;
        SelectBox.ContentRect = new Rect(selectionRect.Position,
            new Size(Math.Max(1, selectionRect.Width), Math.Max(1, selectionRect.Height)));

        SelectBox.IsVisible = true;
        SelectBox.IsHitTestVisible = true;
        SelectBox.ShowDragThumbs = true;
        if (Cursor?.ToString() != "Default")
        {
            Cursor?.Dispose();
            Cursor = Cursor.Default;
        }

        WeakReferenceMessenger.Default.Send<string, string>("Selected", "ScreenCapture");
        UpdateSelectBox();

        if (ConfigManger.Config.截图直接复制到剪贴板) {
            FinnishCapture();
            _ = ServiceManager.Services.GetService<PluginCore.Notifications.INotificationService>()?.NotifyAsync(Lang.Get("lang.kitopia.screenshot"), Lang.Get("lang.kitopia.copied_to_clipboard_notice"), PluginCore.Notifications.NotificationSeverity.Success);
        }
        else if (_selectBytesMode || _selectMode) {
            FinnishCapture();
        }
        else
            UpdateToolBar();
    }

    private void ConfirmLongCapture(PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed &&
            TryGetSelectedBitmapRect(out _, out var rect))
        {
            var point = this.PointToScreen(e.GetPosition(this));
            if (new PixelRect(rect.X, rect.Y, rect.Width, rect.Height).Contains(point))
                _longCaptureClickTaskSource?.TrySetResult(point);
        }
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        var updateKind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (_isWaitingForLongCaptureClick)
        {
            ConfirmLongCapture(e);
            return;
        }

        if (_currentSelectionState == SelectionState.Selected) return;
        if (updateKind == PointerUpdateKind.LeftButtonPressed)
        {
            _currentSelectionState = SelectionState.Pressed;
            _pointerStartPoint = e.GetPosition(this);
            SelectBox.ContentRect = new Rect(_pointerStartPoint, new Size(0, 0));
            SelectBox.IsVisible = true;
            ColorInspector.IsVisible = false;
            UpdateSelectBox();
            Cursor?.Dispose();
            Cursor = new Cursor(StandardCursorType.Cross);
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (TryHandleRightButtonReleased(e))
            return;

        if (e.InitialPressMouseButton != MouseButton.Left ||
            _currentSelectionState is not (SelectionState.Pressed or SelectionState.MoveSelecting) ||
            e.Pointer.Captured != this)
            return;

        if (_currentSelectionState == SelectionState.Pressed)
            SelectWindow(e);
        else
            SelectBox.ContentRect = new Rect(_pointerStartPoint, e.GetPosition(this)).Normalize();

        e.Handled = true;
        CompletedSelection();
        if (e.Pointer.Captured == this)
            e.Pointer.Capture(null);
    }

    private bool IsRightClickIgnoredSource(object? source)
    {
        if (source is not Visual visual) return false;
        if (TopLevel.GetTopLevel(visual) != this) return true;
        return visual == ToolBar ||
               ToolBar.IsVisualAncestorOf(visual) ||
               visual.FindAncestorOfType<TextBox>(includeSelf: true) is not null;
    }

    private bool TryHandleRightButtonReleased(PointerEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.RightButtonReleased)
            return false;
        if (_isFinished || IsRightClickIgnoredSource(e.Source))
            return false;

        if (_isWaitingForLongCaptureClick)
        {
            _isWaitingForLongCaptureClick = false;
            LongCaptureTooltip.IsVisible = false;
            _longCaptureClickTaskSource?.TrySetResult(null);
            e.Handled = true;
            return true;
        }

        if (_isLongCapturing) return true;

        switch (_currentSelectionState)
        {
            case SelectionState.Selected:
            case SelectionState.Pressed:
            case SelectionState.MoveSelecting:
                ResetSelection(e);
                if (e.Pointer.Captured is not null)
                    e.Pointer.Capture(null);
                e.Handled = true;
                return true;
            case SelectionState.None:
            case SelectionState.WindowSelecting:
                e.Handled = true;
                WeakReferenceMessenger.Default.Send<string, string>("Close", "ScreenCapture");
                return true;
            default:
                return false;
        }
    }

    private void ResetSelection(PointerEventArgs e)
    {
        _isAddingTool = false;
        _currentCaptureControl = null;
        _lastTool?.Classes.Remove("Selected");
        _lastTool = null;
        _currentTool = 截图工具.无;

        Canvas.Children.Clear();
        RedoStack.Clear();
        MosaicCanvas.Points.Clear();
        if (MosaicImage.Source is Bitmap mosaicBitmap)
        {
            mosaicBitmap.Dispose();
            MosaicImage.Source = null;
        }
        MosaicImage.OpacityMask = null;
        _renderTargetBitmap?.Dispose();
        _renderTargetBitmap = null;

        ToolBar.IsVisible = false;
        SelectBox.IsHitTestVisible = false;
        SelectBox.ShowDragThumbs = false;
        if (!ReferenceEquals(SelectBox.Cursor, Cursor.Default))
        {
            SelectBox.Cursor?.Dispose();
            SelectBox.Cursor = Cursor.Default;
        }
        if (!ReferenceEquals(Cursor, Cursor.Default) && Cursor?.ToString() != "Default")
        {
            Cursor?.Dispose();
            Cursor = Cursor.Default;
        }

        _currentSelectionState = SelectionState.WindowSelecting;
        SelectWindow(e);
        UpdateColorInspector(e.GetPosition(this));
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        if (_currentSelectionState is SelectionState.Pressed or SelectionState.MoveSelecting or SelectionState.Selected)
            return;
        
        _currentSelectionState = SelectionState.WindowSelecting;
        SelectWindow(e);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);

        if (_currentSelectionState != SelectionState.None) return;

        if (_currentSelectionState != SelectionState.Selected) _currentSelectionState = SelectionState.None;

        SelectBox.Width = 0;
        SelectBox.Height = 0;
        SelectBox.IsVisible = false;
        UpdateSelectBox();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        if (TryHandleRightButtonReleased(e))
            return;

        UpdateColorInspector(e.GetPosition(this));
        
        if (_isWaitingForLongCaptureClick)
        {
            var pos = e.GetPosition(this);
            LongCaptureTooltip.SetValue(Canvas.LeftProperty, pos.X + 15);
            LongCaptureTooltip.SetValue(Canvas.TopProperty, pos.Y + 15);
            return;
        }

        if (_currentSelectionState == SelectionState.Selected) return;

        if (_currentSelectionState == SelectionState.None) _currentSelectionState = SelectionState.WindowSelecting;
        var position = e.GetPosition(this);

        if (e.Properties.IsLeftButtonPressed && e.Pointer.Captured == this &&
            _currentSelectionState is SelectionState.Pressed or SelectionState.MoveSelecting)
        {
            var delta = position - _pointerStartPoint;
            var tapSize = this.GetPlatformSettings()?.GetTapSize(e.Pointer.Type) ?? new Size(4, 4);
            if (Math.Abs(delta.X) >= tapSize.Width || Math.Abs(delta.Y) >= tapSize.Height)
                _currentSelectionState = SelectionState.MoveSelecting;

            SelectBox.ContentRect = new Rect(_pointerStartPoint, position).Normalize();
            _currentWindowInfo = new WindowInfo();
            UpdateSelectBox();
        }

        if (_currentSelectionState == SelectionState.WindowSelecting) SelectWindow(e);
    }

    private void SelectWindow(PointerEventArgs e)
    {
        var currentPoint = e.GetCurrentPoint(this);
        var pixelPoint = this.PointToScreen(currentPoint.Position);
        var positionX = pixelPoint.X;
        var positionY = pixelPoint.Y;

        var windowInfoList = _windowInfos.Where(windowInfo => positionX >= windowInfo.Rect.X && positionX <= windowInfo.Rect.X + windowInfo.Rect.Width &&
                                                     positionY >= windowInfo.Rect.Y && positionY <= windowInfo.Rect.Y + windowInfo.Rect.Height)
            .OrderBy(windowInfo => windowInfo.ZIndex).ToList();
        
        Rect targetRectPhysical;

        if (windowInfoList.Count == 0)
        {
            // Fallback: Check which screen we are on
            var screen = _screens.FirstOrDefault(s => s.ScreenInfo.HasValue&&positionX >= s.ScreenInfo.Value.X && 
                                                      positionX < s.ScreenInfo.Value.X + s.ScreenInfo.Value.Width &&
                                                      positionY >= s.ScreenInfo.Value.Y && positionY < s.ScreenInfo.Value.Y + s.ScreenInfo.Value.Height);

            if (!screen.Equals(default)&&screen.ScreenInfo.HasValue)
            {
                // Found a screen
                targetRectPhysical = new Rect(screen.ScreenInfo.Value.X, screen.ScreenInfo.Value.Y, screen.ScreenInfo.Value.Width, screen.ScreenInfo.Value.Height);
                _currentWindowInfo = new WindowInfo(); // No specific window
            }
            else
            {
                // Fallback to full canvas if no screen matches (unlikely if strictly inside bounds)
                _currentWindowInfo = new WindowInfo();
                SelectBox.ContentRect = new Rect(Bounds.Size);
                SelectBox.IsVisible = true;
                UpdateSelectBox();
                return;
            }
        }
        else
        {
            var windowInfo = windowInfoList.First();
            _currentWindowInfo = windowInfo;
            targetRectPhysical = new Rect(windowInfo.Rect.X, windowInfo.Rect.Y, windowInfo.Rect.Width, windowInfo.Rect.Height);
        }
        
        // Convert Physical Rect back to Logical coordinates for SelectBox
        var topLeft = this.PointToClient(new PixelPoint((int)targetRectPhysical.X, (int)targetRectPhysical.Y));
        var bottomRight = this.PointToClient(new PixelPoint((int)(targetRectPhysical.X + targetRectPhysical.Width), (int)(targetRectPhysical.Y + targetRectPhysical.Height)));

        // Handle negative coordinates or off-canvas mapping if necessary, though PointToClient should handle it relative to window origin
        SelectBox.ContentRect = new Rect(topLeft, bottomRight).Normalize();

        SelectBox.IsVisible = true;
        UpdateSelectBox();
    }


    private void SelectBox_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var updateKind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (_isWaitingForLongCaptureClick)
        {
            ConfirmLongCapture(e);
            return;
        }

        if (updateKind != PointerUpdateKind.LeftButtonPressed)
            return;

        foreach (var canvasChild in Canvas.Children)
            if (canvasChild is CaptureToolBase draggableResizeableControl)
                draggableResizeableControl.IsSelected = false;

        SelectBox.IsSelected = true;
        if (!(StrokeWidth.Value > 1)) StrokeWidth.Value = 1;

        switch (_currentTool)
        {
            case 截图工具.无:
            {
                return;
            }
            case 截图工具.矩形:
            {
                var position = e.GetPosition(Canvas);
                _startPoint = position;
                var dragger = new DraggableResizeableControl
                {
                    IsSelected = true,
                    ContentRect = new Rect(position, new Size(0, 0))
                };
                var rectangle = new Rectangle();
                dragger.Content = rectangle;

                rectangle.Stroke = new SolidColorBrush(ColorPicker.Color);
                rectangle.StrokeThickness = StrokeWidth.Value;

                Canvas.Children.Add(dragger);
                _isAddingTool = true;
                _currentCaptureControl = dragger;

                dragger.Focus();
                break;
            }
            case 截图工具.圆形:
            {
                var position = e.GetPosition(Canvas);
                _startPoint = position;
                var dragger = new DraggableResizeableControl
                {
                    ContentRect = new Rect(position, new Size(0, 0))
                };
                var rectangle = new Ellipse();
                dragger.Content = rectangle;
                dragger.IsSelected = true;
                rectangle.Stroke = new SolidColorBrush(ColorPicker.Color);
                rectangle.StrokeThickness = StrokeWidth.Value;

                Canvas.Children.Add(dragger);
                _isAddingTool = true;
                _currentCaptureControl = dragger;
                dragger.Focus();
                break;
            }
            case 截图工具.箭头:
            {
                var position = e.GetPosition(this);
                _startPoint = position;
                var dragger = new DraggableArrowControl
                {
                    IsSelected = true,
                    Source = position,
                    Target = position,
                    Stroke = new SolidColorBrush(ColorPicker.Color),
                    Fill = new SolidColorBrush(ColorPicker.Color),
                    StrokeThickness = StrokeWidth.Value,
                    Width = Width,
                    Height = Height
                };
                dragger.ArrowSize = new Size(8 * dragger.StrokeThickness, 8 * dragger.StrokeThickness);
                Canvas.Children.Add(dragger);
                _isAddingTool = true;
                _currentCaptureControl = dragger;
                dragger.Focus();
                break;
            }
            case 截图工具.批准:
            {
                var position = e.GetPosition(this);
                _startPoint = position;

                var rectangle = new PenCaptureTool();
                rectangle.Points.Add(position);
                rectangle.StrokeThickness = StrokeWidth.Value;
                rectangle.Stroke = new SolidColorBrush(ColorPicker.Color);
                rectangle.Fill = new SolidColorBrush(ColorPicker.Color);
                rectangle.Width = Width;
                rectangle.Height = Height;
                Canvas.Children.Add(rectangle);
                _isAddingTool = true;
                _currentCaptureControl = rectangle;
                rectangle.Focus();
                break;
            }
            case 截图工具.文本:
            {
                var position = e.GetPosition(this);
                _startPoint = position;
                var dragger = new TextCaptureTool
                {
                    IsRedoing = true,
                    _dragTransform =
                    {
                        X = position.X,
                        Y = position.Y
                    },
                    IsSelected = true,
                    Foreground = new SolidColorBrush(ColorPicker.Color),
                    Text = Lang.Get("lang.kitopia.text_1"),
                    FontSize = 13 + StrokeWidth.Value
                };


                Canvas.Children.Add(dragger);
                _isAddingTool = true;
                _currentCaptureControl = dragger;
                dragger.Focus();
                break;
            }
            case 截图工具.马赛克:
            {
                var position = e.GetPosition(this);
                if (MosaicImage.Source is null)
                    Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (Image.Source is WriteableBitmap writeableBitmap)
                            unsafe
                            {
                                var source = new PixelRect(0, 0, (int)writeableBitmap.Size.Width,
                                    (int)writeableBitmap.Size.Height);
                                var bytes = new byte[source.Width * source.Height * 4];
                                fixed (byte* p = bytes)
                                {
                                    if (writeableBitmap.Format != null)
                                        writeableBitmap.CopyPixels(source, (IntPtr)p,
                                            source.Width * source.Height * 4,
                                            ((source.Width * writeableBitmap.Format.Value.BitsPerPixel + 31) &
                                             ~31) >>
                                            3);
                                }

                                var process = GaussianBlur1.GaussianBlur(bytes, source.Width,
                                    source.Height, ConfigManger.Config.GaussianBlurRadius);
                                var writeableBitmap2 = new WriteableBitmap(
                                    new PixelSize(source.Width, source.Height),
                                    new Vector(96, 96), PixelFormat.Bgra8888);
                                using (var l = writeableBitmap2.Lock())
                                {
                                    for (var r = 0; r < source.Height; r++)
                                        Marshal.Copy(process, r * source.Width * 4,
                                            new IntPtr(l.Address.ToInt64() + r * l.RowBytes),
                                            source.Width * 4);
                                }

                                MosaicImage.Source = writeableBitmap2;
                            }

                        _renderTargetBitmap = new RenderTargetBitmap(new PixelSize((int)Width, (int)Height),
                            new Vector(96, 96));

                        var brush = new ImageBrush(_renderTargetBitmap);
                        MosaicImage.OpacityMask = brush;
                        _renderTargetBitmap?.Render(MosaicCanvas);
                    });
                _startPoint = position;
                RedoStack.Push(new ScreenCaptureRedoInfo
                {
                    EditType = ScreenCaptureEditType.移动,
                    Type = 截图工具.马赛克,
                    Points = new List<Point> { position }
                });
                MosaicCanvas.Points.Add(position);
                MosaicCanvas.StrokeThickness = 5 + StrokeWidth.Value;
                _isAddingTool = true;

                break;
            }
        }

        e.Handled = true;
    }

    private void SelectBox_OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isWaitingForLongCaptureClick)
        {
            var pos = e.GetPosition(this);
            LongCaptureTooltip.SetValue(Canvas.LeftProperty, pos.X + 15);
            LongCaptureTooltip.SetValue(Canvas.TopProperty, pos.Y + 15);
            return;
        }

        if (_currentSelectionState == SelectionState.Selected)
        {
            if (!(StrokeWidth.Value > 1)) StrokeWidth.Value = 1;

            switch (_currentTool)
            {
                case 截图工具.无:
                {
                    if (SelectBox.Cursor?.ToString() != "SizeAll")
                    {
                        SelectBox.Cursor?.Dispose();
                        SelectBox.Cursor = new Cursor(StandardCursorType.SizeAll);
                    }

                    break;
                }
                case 截图工具.马赛克:
                case 截图工具.批准:
                {
                    UpdateBrushCursor();
                    break;
                }
                default:
                {
                    if (SelectBox.Cursor?.ToString() != "Cross")
                    {
                        SelectBox.Cursor?.Dispose();
                        SelectBox.Cursor = new Cursor(StandardCursorType.Cross);
                    }

                    break;
                }
            }
        }

        if (!_isAddingTool) return;

        if (_currentTool == 截图工具.文本) return;

        if (_currentTool == 截图工具.箭头)
        {
            if (_currentCaptureControl is DraggableArrowControl arrow)
                arrow.Target = e.GetPosition(this);
        }
        else if (_currentTool == 截图工具.批准)
        {
            if (_currentCaptureControl is PenCaptureTool pen)
                pen.Points.Add(e.GetPosition(this));
        }
        else if (_currentTool == 截图工具.马赛克)
        {
            if (RedoStack.TryPeek(out var result))
            {
                if (result.Type != 截图工具.马赛克)
                    RedoStack.Push(new ScreenCaptureRedoInfo
                    {
                        EditType = ScreenCaptureEditType.移动,
                        Type = 截图工具.马赛克,
                        Points = new List<Point> { e.GetPosition(this) }
                    });
                else
                    RedoStack.Peek()
                        .Points?.Add(e.GetPosition(this));
            }
            else
            {
                RedoStack.Push(new ScreenCaptureRedoInfo
                {
                    EditType = ScreenCaptureEditType.移动,
                    Type = 截图工具.马赛克,
                    Points = new List<Point> { e.GetPosition(this) }
                });
            }


            MosaicCanvas.Points.Add(e.GetPosition(this));
            _renderTargetBitmap?.Render(MosaicCanvas);
        }
        else if (_currentCaptureControl is DraggableResizeableControl dragControl)
        {
            dragControl.ContentRect = new Rect(_startPoint, e.GetPosition(Canvas)).Normalize();
        }

        e.Handled = true;
    }

    private void SelectBox_OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Left && _isAddingTool)
        {
            if (_currentTool != 截图工具.马赛克 && _currentCaptureControl != null)
                RedoStack.Push(new ScreenCaptureRedoInfo
                {
                    Type = _currentTool,
                    Target = _currentCaptureControl,
                    EditType = ScreenCaptureEditType.添加,
                    StartPoint = _startPoint,
                    Size = _currentCaptureControl.DesiredSize,
                    Points = null
                });

            if (_currentTool == 截图工具.马赛克)
            {
                if (RedoStack.TryPeek(out var result))
                {
                    if (result.Type != 截图工具.马赛克)
                        RedoStack.Push(new ScreenCaptureRedoInfo
                        {
                            EditType = ScreenCaptureEditType.移动,
                            Type = 截图工具.马赛克,
                            Points = new List<Point> { e.GetPosition(this) }
                        });
                }
                else
                {
                    RedoStack.Push(new ScreenCaptureRedoInfo
                    {
                        EditType = ScreenCaptureEditType.移动,
                        Type = 截图工具.马赛克,
                        Points = new List<Point> { e.GetPosition(this) }
                    });
                }


                MosaicCanvas.Points.Add(new Point(-1, -1));

                _renderTargetBitmap?.Render(MosaicCanvas);
            }

            _isAddingTool = false;
            e.Handled = true;
        }
    }

    private void SelectBox_OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_isAddingTool)
        {
            if (_currentTool != 截图工具.马赛克 && _currentCaptureControl != null)
                RedoStack.Push(new ScreenCaptureRedoInfo
                {
                    Type = _currentTool,
                    Target = _currentCaptureControl,
                    EditType = ScreenCaptureEditType.添加,
                    StartPoint = _startPoint,
                    Size = _currentCaptureControl.DesiredSize,
                    Points = null
                });

            if (_currentTool == 截图工具.马赛克)
            {
                if (RedoStack.TryPeek(out var result))
                    if (result.Type == 截图工具.马赛克)
                        RedoStack.Peek()
                            .Points?.Add(new Point(-1, -1));


                MosaicCanvas.Points.Add(new Point(-1, -1));
                _renderTargetBitmap?.Render(MosaicCanvas);
            }

            _isAddingTool = false;
            e.Handled = true;
        }
    }


    private void UpdateSelectBox()
    {
        var selectionRect = SelectBox.ContentRect;
        var fullScreenRect = new RectangleGeometry
        {
            Rect = new Rect(0, 0, Bounds.Width, Bounds.Height)
        };
        var selectionGeometry = new RectangleGeometry
        {
            Rect = selectionRect
        };


        var combinedGeometry = new CombinedGeometry
        {
            Geometry1 = fullScreenRect,
            Geometry2 = selectionGeometry,
            GeometryCombineMode = GeometryCombineMode.Exclude
        };

        Rectangle.Clip = combinedGeometry;
        Rectangle.InvalidateVisual();
        //Console.WriteLine("SelectBox: " + SelectBox._dragTransform.X + ", " + SelectBox._dragTransform.Y + ", " + SelectBox.Width + ", " + SelectBox.Height);
    }

    private void UpdateToolBar()
    {
        var selectionRect = SelectBox.ContentRect;
        ToolBar.IsVisible = true;
        ToolBar.Measure(Bounds.Size);
        var margin = 5.0;
        var toolBarWidth = ToolBar.DesiredSize.Width;
        var toolBarHeight = ToolBar.DesiredSize.Height;

        var selCenterLogical = new Point(selectionRect.X + selectionRect.Width / 2,
                                         selectionRect.Y + selectionRect.Height / 2);
        var selCenterPhysical = this.PointToScreen(selCenterLogical);
        var targetScreen = Screens.ScreenFromPoint(selCenterPhysical);

        double minXLogical, minYLogical, maxXLogical, maxYLogical;

        if (targetScreen != null)
        {
            var topLeftLogical = this.PointToClient(new PixelPoint(targetScreen.Bounds.X, targetScreen.Bounds.Y));
            var bottomRightLogical = this.PointToClient(new PixelPoint(targetScreen.Bounds.X + targetScreen.Bounds.Width,
                targetScreen.Bounds.Y + targetScreen.Bounds.Height));
            minXLogical = Math.Min(topLeftLogical.X, bottomRightLogical.X);
            minYLogical = Math.Min(topLeftLogical.Y, bottomRightLogical.Y);
            maxXLogical = Math.Max(topLeftLogical.X, bottomRightLogical.X);
            maxYLogical = Math.Max(topLeftLogical.Y, bottomRightLogical.Y);
        }
        else
        {
            minXLogical = 0;
            minYLogical = 0;
            maxXLogical = Bounds.Width;
            maxYLogical = Bounds.Height;
        }

        var left = selectionRect.X + selectionRect.Width + margin;
        var top = selectionRect.Y + selectionRect.Height + margin;

        if (left + toolBarWidth + margin > maxXLogical)
        {
            left = maxXLogical - toolBarWidth - margin;
        }
        if (left < minXLogical + margin) left = minXLogical + margin;

        if (top + toolBarHeight + margin > maxYLogical)
        {
            var topAbove = selectionRect.Y - toolBarHeight - margin;
            if (topAbove >= minYLogical + margin)
            {
                top = topAbove;
            }
            else
            {
                top = maxYLogical - toolBarHeight - margin;
            }
        }
        if (top < minYLogical + margin) top = minYLogical + margin;

        if (left + toolBarWidth > Bounds.Width) left = Math.Max(0, Bounds.Width - toolBarWidth);
        if (top + toolBarHeight > Bounds.Height) top = Math.Max(0, Bounds.Height - toolBarHeight);
        if (left < 0) left = 0;
        if (top < 0) top = 0;

        ToolBar.SetValue(Canvas.LeftProperty, left);
        ToolBar.SetValue(Canvas.TopProperty, top);
    }

    private void Rectangle_OnPointerEntered(object? sender, PointerEventArgs e)
    {
        if (_currentSelectionState == SelectionState.Selected)
            if (Cursor?.ToString() != "Default")
            {
                Cursor?.Dispose();
                Cursor = Cursor.Default;
            }
    }


    private void UpdateColorInspector(Point p)
    {
        if (Image.Source is not WriteableBitmap sourceBitmap || ColorInspector == null || _pixelWidth == 0 || _pixelHeight == 0) return;
        
        // Don't show if selecting
        if (_currentSelectionState != SelectionState.None && _currentSelectionState != SelectionState.WindowSelecting) 
        {
             ColorInspector.IsVisible = false;
             return;
        }

        var imagePoint = this.TranslatePoint(p, Image);
        if (imagePoint == null || Image.Bounds.Width <= 0 || Image.Bounds.Height <= 0)
        {
            ColorInspector.IsVisible = false;
            return;
        }

        int centerX = (int)(imagePoint.Value.X * _pixelWidth / Image.Bounds.Width);
        int centerY = (int)(imagePoint.Value.Y * _pixelHeight / Image.Bounds.Height);

        if (centerX < 0 || centerX >= _pixelWidth || centerY < 0 || centerY >= _pixelHeight) 
        {
             ColorInspector.IsVisible = false;
             return;
        }
        
        byte red;
        byte green;
        byte blue;
        using (var sourceBuffer = sourceBitmap.Lock())
        {
            unsafe
            {
                var sourcePixels = (byte*)sourceBuffer.Address;
                var centerIndex = centerY * sourceBuffer.RowBytes + centerX * 4;
                blue = sourcePixels[centerIndex];
                green = sourcePixels[centerIndex + 1];
                red = sourcePixels[centerIndex + 2];

                if (_magnifierBmp != null)
                {
                    using var magnifierBuffer = _magnifierBmp.Lock();
                    byte* targetPixels = (byte*)magnifierBuffer.Address;
                    int halfSize = MagnifierSize / 2;

                    for (int y = 0; y < MagnifierSize; y++)
                    {
                        for (int x = 0; x < MagnifierSize; x++)
                        {
                            int sampleX = centerX + (x - halfSize);
                            int sampleY = centerY + (y - halfSize);
                            uint pixelValue = 0xFF000000;

                            if (sampleX >= 0 && sampleX < _pixelWidth && sampleY >= 0 && sampleY < _pixelHeight)
                            {
                                int sourceIndex = sampleY * sourceBuffer.RowBytes + sampleX * 4;
                                byte pixelBlue = sourcePixels[sourceIndex];
                                byte pixelGreen = sourcePixels[sourceIndex + 1];
                                byte pixelRed = sourcePixels[sourceIndex + 2];
                                pixelValue = (uint)(pixelBlue | (pixelGreen << 8) | (pixelRed << 16) | (255 << 24));
                            }

                            int targetIndex = y * magnifierBuffer.RowBytes + x * 4;
                            targetPixels[targetIndex] = (byte)pixelValue;
                            targetPixels[targetIndex + 1] = (byte)(pixelValue >> 8);
                            targetPixels[targetIndex + 2] = (byte)(pixelValue >> 16);
                            targetPixels[targetIndex + 3] = (byte)(pixelValue >> 24);
                        }
                    }
                }
            }
        }

        var color = Color.FromRgb(red, green, blue);
        ColorPreview.Background = new SolidColorBrush(color);
        ColorHex.Text = $"#{red:X2}{green:X2}{blue:X2}";
        ColorRgb.Text = $"RGB: {red}, {green}, {blue}";

        var hsv = color.ToHsv();
        ColorHsv.Text = $"HSV: {hsv.H:F0}, {hsv.S:F2}, {hsv.V:F2}";

        if (_magnifierBmp != null)
            MagnifierImage.InvalidateVisual();
        
        // Position popup
        const double popupOffset = 20;
        ColorInspector.Measure(Bounds.Size);
        double inspectorWidth = ColorInspector.DesiredSize.Width;
        double inspectorHeight = ColorInspector.DesiredSize.Height;

        var pointerPhysical = this.PointToScreen(p);
        var targetScreen = Screens.ScreenFromPoint(pointerPhysical);
        double minXLogical = 0;
        double minYLogical = 0;
        double maxXLogical = Bounds.Width;
        double maxYLogical = Bounds.Height;

        if (targetScreen != null)
        {
            var topLeftLogical = this.PointToClient(new PixelPoint(targetScreen.Bounds.X, targetScreen.Bounds.Y));
            var bottomRightLogical = this.PointToClient(new PixelPoint(
                targetScreen.Bounds.X + targetScreen.Bounds.Width,
                targetScreen.Bounds.Y + targetScreen.Bounds.Height));
            minXLogical = Math.Min(topLeftLogical.X, bottomRightLogical.X);
            minYLogical = Math.Min(topLeftLogical.Y, bottomRightLogical.Y);
            maxXLogical = Math.Max(topLeftLogical.X, bottomRightLogical.X);
            maxYLogical = Math.Max(topLeftLogical.Y, bottomRightLogical.Y);
        }

        double popupX = p.X + popupOffset;
        double popupY = p.Y + popupOffset;

        if (popupX + inspectorWidth > maxXLogical) popupX = p.X - inspectorWidth - popupOffset;
        if (popupY + inspectorHeight > maxYLogical) popupY = p.Y - inspectorHeight - popupOffset;

        popupX = Math.Clamp(popupX, minXLogical, Math.Max(minXLogical, maxXLogical - inspectorWidth));
        popupY = Math.Clamp(popupY, minYLogical, Math.Max(minYLogical, maxYLogical - inspectorHeight));

        Canvas.SetLeft(ColorInspector, popupX);
        Canvas.SetTop(ColorInspector, popupY);
        ColorInspector.IsVisible = true;
    }

    private void SaveToClipboard_Click(object? sender, RoutedEventArgs e)
    {
        FinnishCapture();
    }

    private bool TryGetSelectedBitmapRect(out PixelRect cropRect, out PluginCore.Rect absoluteRect)
    {
        cropRect = default;
        absoluteRect = default;

        if (Image.Source is not Bitmap bitmap || !_screenCaptureInfo.ScreenInfo.HasValue)
            return false;

        var selectionRect = SelectBox.ContentRect;
        var start = this.PointToScreen(new Point(selectionRect.X, selectionRect.Y));
        var end = this.PointToScreen(new Point(selectionRect.X + selectionRect.Width, selectionRect.Y + selectionRect.Height));

        int absLeft = Math.Min(start.X, end.X);
        int absTop = Math.Min(start.Y, end.Y);
        int absRight = Math.Max(start.X, end.X);
        int absBottom = Math.Max(start.Y, end.Y);

        int combinedLeft = _combinedMinX;
        int combinedTop = _combinedMinY;
        int combinedRight = combinedLeft + bitmap.PixelSize.Width;
        int combinedBottom = combinedTop + bitmap.PixelSize.Height;

        int clampedLeft = Math.Clamp(absLeft, combinedLeft, combinedRight);
        int clampedTop = Math.Clamp(absTop, combinedTop, combinedBottom);
        int clampedRight = Math.Clamp(absRight, combinedLeft, combinedRight);
        int clampedBottom = Math.Clamp(absBottom, combinedTop, combinedBottom);

        int width = clampedRight - clampedLeft;
        int height = clampedBottom - clampedTop;
        if (width <= 0 || height <= 0)
            return false;

        int bitmapX = clampedLeft - combinedLeft;
        int bitmapY = clampedTop - combinedTop;

        cropRect = new PixelRect(bitmapX, bitmapY, width, height);
        absoluteRect = new PluginCore.Rect(clampedLeft, clampedTop, width, height);
        return true;
    }

    private ScreenCaptureInfo GetSelectedScreenCaptureInfo()
    {
        if (TryGetSelectedBitmapRect(out _, out var absoluteRect))
        {
            if (_selectMode && _currentWindowInfo.Hwnd != IntPtr.Zero)
            {
                int absX = absoluteRect.X;
                int absY = absoluteRect.Y;
            
                var targetScreen = _screens.FirstOrDefault(s => 
                    s.ScreenInfo != null &&
                    absX >= s.ScreenInfo.Value.X && absX < s.ScreenInfo.Value.X + s.ScreenInfo.Value.Width &&
                    absY >= s.ScreenInfo.Value.Y && absY < s.ScreenInfo.Value.Y + s.ScreenInfo.Value.Height);
                return new ScreenCaptureInfo
                {
                    ScreenCaptureType = ScreenCaptureType.窗口,
                    ScreenInfo = targetScreen.ScreenInfo,
                    WindowInfo = _currentWindowInfo,
                    RequestRect = _currentWindowInfo.Rect
                };
            }
            
            // Logic to map to specific screen (copied from FinnishCapture)
            if (_screenCaptureInfo.ScreenInfo != null) {
                int absX = absoluteRect.X;
                int absY = absoluteRect.Y;
            
                var targetScreen = _screens.FirstOrDefault(s => 
                    s.ScreenInfo != null &&
                    absX >= s.ScreenInfo.Value.X && absX < s.ScreenInfo.Value.X + s.ScreenInfo.Value.Width &&
                    absY >= s.ScreenInfo.Value.Y && absY < s.ScreenInfo.Value.Y + s.ScreenInfo.Value.Height);

                if (targetScreen.Equals(default))
                {
                    return new ScreenCaptureInfo
                    {
                        RequestRect = absoluteRect,
                        ScreenInfo = _screenCaptureInfo.ScreenInfo
                    };
                }
                if (targetScreen.ScreenInfo != null) {
                    int relX = absX - targetScreen.ScreenInfo.Value.X;
                    int relY = absY - targetScreen.ScreenInfo.Value.Y;
                    
                    return new ScreenCaptureInfo
                    {
                        ScreenCaptureType = ScreenCaptureType.屏幕,
                        RequestRect = new PluginCore.Rect(relX, relY, absoluteRect.Width, absoluteRect.Height),
                        ScreenInfo = targetScreen.ScreenInfo
                    };
                }
            }
        }
        return new ScreenCaptureInfo();
    }

    private void FinnishCapture()
    {
        try
        {
            if (Image.Source is not Bitmap bitmap || !TryGetSelectedBitmapRect(out var cropRect, out _))
                return;

            var info = GetSelectedScreenCaptureInfo();
            if (_selectMode)
            {
                _selectModeAction?.Invoke(info);
                _isFinished = true;
                return;
            }

            foreach (var canvasChild in Canvas.Children)
                if (canvasChild is CaptureToolBase draggableResizeableControl)
                    draggableResizeableControl.IsSelected = false;
            SelectBox.IsVisible = false;
            Rectangle.IsVisible = false;
            ColorInspector.IsVisible = false;
            ToolBar.IsVisible = false;
            var content = (Control)Content!;
            // Keep the selection and annotations in their displayed logical coordinates.
            using var renderTargetBitmap = new RenderTargetBitmap(bitmap.PixelSize,
                new Vector(96 * bitmap.PixelSize.Width / content.Bounds.Width,
                    96 * bitmap.PixelSize.Height / content.Bounds.Height));
            renderTargetBitmap.Render(content);

            Mat? ownedMat = new Mat(cropRect.Height, cropRect.Width, MatType.CV_8UC4);
            try
            {
                unsafe
                {
                    renderTargetBitmap.CopyPixels(cropRect,
                        (IntPtr)ownedMat.DataPointer,
                        cropRect.Width * cropRect.Height * 4,
                        ((cropRect.Width * PixelFormat.Rgba8888.BitsPerPixel + 31) & ~31) >> 3);
                }
                var result = new ScreenCaptureResult { Info = info, Source = ownedMat };
                if (_selectBytesMode)
                {
                    if (_selectBytesModeAction is not { } receiveImage) return;
                    // Selection callers own the image once it is delivered.
                    ownedMat = null;
                    receiveImage(result);
                }
                else
                {
                    ownedMat = null;
                    _ = CopyCaptureToClipboardAsync(result);
                }
                _isFinished = true;
            }
            finally
            {
                ownedMat?.Dispose();
            }
        }
        finally
        {
            Close();
            WeakReferenceMessenger.Default.Send<string, string>("Close", "ScreenCapture");
        }
    }

    private static async Task CopyCaptureToClipboardAsync(ScreenCaptureResult result)
    {
        using (result.Source)
        {
            try
            {
                if (await ServiceManager.Services.GetRequiredService<IClipboardService>().SetImageAsync(result))
                    return;
            }
            catch (Exception exception)
            {
                Logger.Error(exception, "复制截图到剪贴板失败");
            }
        }

        _ = ServiceManager.Services?.GetService<PluginCore.Notifications.INotificationService>()?.NotifyAsync(
            Lang.Get("lang.kitopia.screenshot_failed"),
            Lang.Get("lang.kitopia.unable_to_copy_to_clipboard"),
            PluginCore.Notifications.NotificationSeverity.Error);
    }

    private void ShowWindowNotice(string title, string body, PluginCore.Notifications.NotificationSeverity severity)
    {
        var message = new PluginCore.Notifications.NotificationMessage
        {
            Title = title,
            Body = body,
            Severity = severity,
            Duration = PluginCore.Notifications.NotificationMessage.GetDefaultDuration(severity)
        };
        if (IsVisible && ServiceManager.Services?.GetService<IWindowFeedbackService>() is { } feedback)
        {
            feedback.Show(this, message);
            return;
        }
        _ = ServiceManager.Services?.GetService<PluginCore.Notifications.INotificationService>()?.NotifyAsync(message);
    }

    private void Close_Click(object? sender, RoutedEventArgs e)
    {
        WeakReferenceMessenger.Default.Send<string, string>("Close", "ScreenCapture");
        Close();
    }

    private void RectangleButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_lastTool is not null) _lastTool.Classes.Remove("Selected");

        if (_currentTool != 截图工具.矩形)
        {
            _currentTool = 截图工具.矩形;
            if (sender is not Button button) return;
            _lastTool = button;
            _lastTool.Classes.Add("Selected");
        }
        else
        {
            _currentTool = 截图工具.无;
        }
    }


    private void CircleButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_lastTool is not null) _lastTool.Classes.Remove("Selected");

        if (_currentTool != 截图工具.圆形)
        {
            _currentTool = 截图工具.圆形;
            if (sender is not Button button) return;
            _lastTool = button;
            _lastTool.Classes.Add("Selected");
        }
        else
        {
            _currentTool = 截图工具.无;
        }
    }

    private void ArrowButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _lastTool?.Classes.Remove("Selected");

        if (_currentTool != 截图工具.箭头)
        {
            _currentTool = 截图工具.箭头;
            if (sender is not Button button) return;
            _lastTool = button;
            _lastTool.Classes.Add("Selected");
        }
        else
        {
            _currentTool = 截图工具.无;
        }
    }

    private void TextButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _lastTool?.Classes.Remove("Selected");

        if (_currentTool != 截图工具.文本)
        {
            _currentTool = 截图工具.文本;
            if (sender is not Button button) return;
            _lastTool = button;
            _lastTool.Classes.Add("Selected");
        }
        else
        {
            _currentTool = 截图工具.无;
        }
    }

    private void CommentButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _lastTool?.Classes.Remove("Selected");

        if (_currentTool != 截图工具.批准)
        {
            _currentTool = 截图工具.批准;
            if (sender is not Button button) return;
            _lastTool = button;
            _lastTool.Classes.Add("Selected");
        }
        else
        {
            _currentTool = 截图工具.无;
        }
    }

    private void MosaicButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_lastTool is not null) _lastTool.Classes.Remove("Selected");

        if (_currentTool != 截图工具.马赛克)
        {
            _currentTool = 截图工具.马赛克;
            if (sender is not Button button) return;
            _lastTool = button;
            _lastTool.Classes.Add("Selected");
        }
        else
        {
            _currentTool = 截图工具.无;
        }
    }


    private void RedoButton_OnClick(object? sender, RoutedEventArgs e)
    {
        Redo();
    }

    private bool Redo()
    {
        if (RedoStack.TryPop(out var item))
        {
            switch (item.EditType)
            {
                case ScreenCaptureEditType.添加:
                {
                    if (item.Target is Control targetControl)
                        Canvas.Children.Remove(targetControl);
                    break;
                }
                case ScreenCaptureEditType.移动:
                {
                    switch (item.Type)
                    {
                        case 截图工具.矩形:
                        {
                            if (Equals(item.Target, SelectBox))
                            {
                                SelectBox._dragTransform.X = item.StartPoint.X;
                                SelectBox._dragTransform.Y = item.StartPoint.Y;
                                UpdateSelectBox();
                                UpdateToolBar();
                            }
                            else if (item.Target is DraggableResizeableControl draggable)
                            {
                                draggable._dragTransform.X = item.StartPoint.X;
                                draggable._dragTransform.Y = item.StartPoint.Y;
                            }

                            break;
                        }
                        case 截图工具.箭头:
                        {
                            if (item.Target is DraggableArrowControl arrow)
                            {
                                arrow.Source = item.Point1;
                                arrow.Target = item.Point2;
                            }

                            break;
                        }

                        case 截图工具.马赛克:
                        {
                            if (item.Points != null)
                            {
                                foreach (var resultPoint in item.Points) MosaicCanvas.Points.Remove(resultPoint);

                                item.Points.Clear();
                                item.Points = null;
                            }
                            _renderTargetBitmap?.Render(MosaicCanvas);
                            break;
                        }
                    }

                    break;
                }
                case ScreenCaptureEditType.调整大小:
                {
                    switch (item.Type)
                    {
                        case 截图工具.矩形:
                        {
                            if (Equals(item.Target, SelectBox))
                            {
                                SelectBox._dragTransform.X = item.StartPoint.X;
                                SelectBox._dragTransform.Y = item.StartPoint.Y;
                                SelectBox.Width = item.Size.Width;
                                SelectBox.Height = item.Size.Height;
                                UpdateSelectBox();
                                UpdateToolBar();
                            }
                            else if (item.Target is DraggableResizeableControl draggable)
                            {
                                draggable._dragTransform.X = item.StartPoint.X;
                                draggable._dragTransform.Y = item.StartPoint.Y;
                                draggable.Width = item.Size.Width;
                                draggable.Height = item.Size.Height;
                            }

                            break;
                        }
                        case 截图工具.文本:
                        {
                            if (item.Target is TextCaptureTool textTool)
                            {
                                textTool.IsRedoing = true;
                                textTool.Text = (string)item.Data;
                            }
                            break;
                        }
                    }

                    break;
                }
                case ScreenCaptureEditType.画笔:
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            return true;
        }

        return false;
    }

    private void ExButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _selectBytesMode = true;
        if (sender is Control { DataContext: IAction action })
        {
            _selectBytesModeAction = result => _ = ExecuteCaptureActionAsync(action, result);
        }
        FinnishCapture();
    }

    private static async Task ExecuteCaptureActionAsync(IAction action, ScreenCaptureResult result)
    {
        try
        {
            var values = new Dictionary<string, object?> { ["capture"] = result, ["image"] = result.Source };
            await ServiceManager.Services.GetRequiredService<IActionRegistry>()
                .ExecuteAsync(action.Definition.Id, new ActionContext(ActionOrigin.ScreenCapture, values));
        }
        catch (Exception exception)
        {
            _ = ServiceManager.Services?.GetService<PluginCore.Notifications.INotificationService>()?.NotifyAsync(
                Lang.Get("lang.kitopia.error"),
                Lang.Format("lang.kitopia.messages.an_error_occurred_value", exception.Message),
                PluginCore.Notifications.NotificationSeverity.Error);
        }
        finally
        {
            result.Source?.Dispose();
        }
    }

    private enum SelectionState
    {
        None,
        WindowSelecting,
        Pressed,
        MoveSelecting,
        Selected
    }
}
