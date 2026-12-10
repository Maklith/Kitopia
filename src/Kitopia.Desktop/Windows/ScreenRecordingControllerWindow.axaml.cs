using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using PluginCore;

namespace Kitopia.Desktop.Windows;

public partial class ScreenRecordingControllerWindow : Window
{
    private bool _stopRequested;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock;
    private readonly Func<Task> _stop;

    public ScreenRecordingControllerWindow(ScreenCaptureInfo captureInfo, Stopwatch clock, Func<Task> stop)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(stop);
        InitializeComponent();
        PositionNearCapture(captureInfo);
        _clock = clock;
        _stop = stop;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => ElapsedText.Text = _clock.Elapsed.ToString(@"hh\:mm\:ss");
        _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            if (!_stopRequested) _ = _stop();
        };
    }

    private void PositionNearCapture(ScreenCaptureInfo captureInfo)
    {
        if (captureInfo.ScreenInfo is not { Width: > 0, Height: > 0 } screenInfo)
            throw new ArgumentException("The recording region has no display bounds.", nameof(captureInfo));
        var request = captureInfo.ScreenCaptureType == ScreenCaptureType.窗口 && captureInfo.WindowInfo is { } windowInfo
            ? windowInfo.Rect
            : captureInfo.RequestRect;
        var x = request is { Width: > 0, Height: > 0 } ? request.Value.X : 0;
        var y = request is { Width: > 0, Height: > 0 } ? request.Value.Y : 0;
        var width = request is { Width: > 0, Height: > 0 } ? request.Value.Width : screenInfo.Width;
        var height = request is { Width: > 0, Height: > 0 } ? request.Value.Height : screenInfo.Height;
        if (captureInfo.ScreenCaptureType != ScreenCaptureType.窗口)
        {
            x = Math.Clamp(x, 0, screenInfo.Width - 1) + screenInfo.X;
            y = Math.Clamp(y, 0, screenInfo.Height - 1) + screenInfo.Y;
            width = Math.Clamp(width, 1, screenInfo.Width - (x - screenInfo.X));
            height = Math.Clamp(height, 1, screenInfo.Height - (y - screenInfo.Y));
        }
        var region = new PixelRect(x, y, width, height);
        var screen = Screens.ScreenFromPoint(new PixelPoint(region.X, region.Y));
        var scale = screen?.Scaling ?? 1.0;
        var toolbarWidth = 320d;
        var toolbarHeight = 72d;
        var workingArea = screen?.WorkingArea;
        if (workingArea is { } availableArea)
        {
            toolbarWidth = Math.Min(toolbarWidth, availableArea.Width / scale);
            toolbarHeight = Math.Min(toolbarHeight, availableArea.Height / scale);
            Width = toolbarWidth;
            Height = toolbarHeight;
        }
        var toolbarX = region.X + Math.Max(0, (region.Width / scale - toolbarWidth) / 2);
        var aboveY = region.Y - toolbarHeight * scale;
        var belowY = region.Bottom;
        var toolbarY = aboveY >= (workingArea?.Y ?? int.MinValue)
            ? aboveY
            : belowY;
        if (workingArea is { } bounds)
        {
            toolbarX = Math.Clamp(toolbarX, bounds.X, Math.Max(bounds.X, bounds.Right - toolbarWidth * scale));
            toolbarY = Math.Clamp(toolbarY, bounds.Y, Math.Max(bounds.Y, bounds.Bottom - toolbarHeight * scale));
        }
        Position = new PixelPoint((int)toolbarX, (int)toolbarY);
    }

    private async void StopButton_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        StopButton.IsEnabled = false;
        _stopRequested = true;
        _clock.Stop();
        await _stop();
        Close();
    }
}
