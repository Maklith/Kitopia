using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using PluginCore;
using Vanara.PInvoke;

namespace Kitopia.Desktop.Windows;

public partial class ScreenRecordingBorderWindow : Window
{
    private readonly IntPtr _targetWindowHandle;
    private DispatcherTimer? _windowBoundsTimer;

    public ScreenRecordingBorderWindow(ScreenCaptureInfo captureInfo)
    {
        InitializeComponent();
        if (captureInfo.ScreenCaptureType == ScreenCaptureType.窗口 && captureInfo.WindowInfo is { } targetWindow)
            _targetWindowHandle = targetWindow.Hwnd;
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
            x = Math.Clamp(x, 0, screenInfo.Width - 1);
            y = Math.Clamp(y, 0, screenInfo.Height - 1);
            width = Math.Clamp(width, 1, screenInfo.Width - x);
            height = Math.Clamp(height, 1, screenInfo.Height - y);
            x += screenInfo.X;
            y += screenInfo.Y;
        }
        var region = new PixelRect(x, y, width, height);
        var screen = Screens.ScreenFromPoint(new PixelPoint(region.X, region.Y));
        var scale = screen?.Scaling ?? 1.0;
        Position = new PixelPoint(region.X, region.Y);
        Width = Math.Max(1, region.Width / scale);
        Height = Math.Max(1, region.Height / scale);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (TryGetPlatformHandle()?.Handle is not { } handle) return;
        var style = User32.GetWindowLong(handle, User32.WindowLongFlags.GWL_EXSTYLE);
        var clickThroughStyle = style | (int)User32.WindowStylesEx.WS_EX_TRANSPARENT |
            (int)User32.WindowStylesEx.WS_EX_TOOLWINDOW | (int)User32.WindowStylesEx.WS_EX_LAYERED;
        User32.SetWindowLong(handle, User32.WindowLongFlags.GWL_EXSTYLE, clickThroughStyle);
        if (_targetWindowHandle != IntPtr.Zero)
        {
            UpdateWindowBounds();
            _windowBoundsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _windowBoundsTimer.Tick += (_, _) => UpdateWindowBounds();
            _windowBoundsTimer.Start();
        }
        if (User32.GetWindowLong(handle, User32.WindowLongFlags.GWL_EXSTYLE) != clickThroughStyle)
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error(),
                "Unable to enable click-through recording outline.");
        if (!User32.SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0,
            User32.SetWindowPosFlags.SWP_NOMOVE | User32.SetWindowPosFlags.SWP_NOSIZE |
            User32.SetWindowPosFlags.SWP_NOZORDER | User32.SetWindowPosFlags.SWP_FRAMECHANGED |
            User32.SetWindowPosFlags.SWP_NOACTIVATE))
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error(),
                "Unable to refresh click-through recording outline style.");
    }

    private void UpdateWindowBounds()
    {
        if (!User32.IsWindow(_targetWindowHandle))
        {
            Close();
            return;
        }
        if (!User32.IsWindowVisible(_targetWindowHandle) || User32.IsIconic(_targetWindowHandle))
        {
            IsVisible = false;
            return;
        }
        if (!IsVisible) IsVisible = true;
        User32.GetWindowRect(_targetWindowHandle, out var rect);
        var screen = Screens.ScreenFromPoint(new PixelPoint(rect.left, rect.top));
        var scale = screen?.Scaling ?? 1.0;
        Position = new PixelPoint(rect.left, rect.top);
        Width = Math.Max(1, rect.Width / scale);
        Height = Math.Max(1, rect.Height / scale);
    }

    protected override void OnClosed(EventArgs e)
    {
        _windowBoundsTimer?.Stop();
        base.OnClosed(e);
    }
}
