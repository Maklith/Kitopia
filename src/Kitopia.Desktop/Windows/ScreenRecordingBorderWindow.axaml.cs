using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using PluginCore;

namespace Kitopia.Desktop.Windows;

internal partial class ScreenRecordingBorderWindow : Window
{
    public ScreenRecordingBorderWindow(ScreenCaptureInfo captureInfo)
    {
        InitializeComponent();
        if (captureInfo.ScreenInfo is not { Width: > 0, Height: > 0 } screenInfo)
            throw new ArgumentException("The recording region has no display bounds.", nameof(captureInfo));
        if (captureInfo.RequestRect is not { Width: > 0, Height: > 0 } request)
            throw new ArgumentException("The recording region is empty.", nameof(captureInfo));

        var x = Math.Clamp(request.X, 0, screenInfo.Width - 1) + screenInfo.X;
        var y = Math.Clamp(request.Y, 0, screenInfo.Height - 1) + screenInfo.Y;
        var width = Math.Clamp(request.Width, 1, screenInfo.Width - (x - screenInfo.X));
        var height = Math.Clamp(request.Height, 1, screenInfo.Height - (y - screenInfo.Y));
        var screen = Screens.ScreenFromPoint(new PixelPoint(x, y));
        var scale = screen?.Scaling ?? 1.0;
        Position = new PixelPoint(x, y);
        Width = Math.Max(1, width / scale);
        Height = Math.Max(1, height / scale);
    }
}
