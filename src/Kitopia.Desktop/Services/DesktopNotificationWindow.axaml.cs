using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Vanara.PInvoke;

namespace Kitopia.Desktop.Services;

public partial class DesktopNotificationWindow : Window
{
    private PixelRect? _appliedRegion;
    private bool _regionUpdatePending;

    public DesktopNotificationWindow()
    {
        InitializeComponent();
        NotificationItems.SizeChanged += (_, _) => QueueRegionUpdate();
        NotificationScrollViewer.ScrollChanged += (_, _) => QueueRegionUpdate();
        ScalingChanged += (_, _) => QueueRegionUpdate();

        // Moving or clipping the HWND in IsVisibleChanged can feed its default size back into the first layout.
        Opened += (_, _) =>
        {
            Reposition();
            ScrollToLatest();
            _appliedRegion = null;
            UpdateWindowRegionToCards();
        };
        SizeChanged += (_, _) =>
        {
            if (IsVisible)
            {
                Reposition();
                QueueRegionUpdate();
            }
        };
    }

    public void Reposition()
    {
        User32.GetCursorPos(out var pos);
        var screen = Screens.ScreenFromPoint(new PixelPoint(pos.X, pos.Y)) ?? Screens.Primary;
        if (screen is null)
        {
            return;
        }

        var margin = 10;
        var workingArea = screen.WorkingArea;
        var width = Math.Max(1, (int)Math.Ceiling((Bounds.Width > 0 ? Bounds.Width : Width) * RenderScaling));
        var height = Math.Max(1, (int)Math.Ceiling((Bounds.Height > 0 ? Bounds.Height : Height) * RenderScaling));

        var targetX = workingArea.Right - width - margin;
        var targetY = workingArea.Bottom - height - margin;

        var minX = workingArea.X + margin;
        var minY = workingArea.Y + margin;
        var maxX = Math.Max(minX, workingArea.Right - width - margin);
        var maxY = Math.Max(minY, workingArea.Bottom - height - margin);

        Position = new PixelPoint(Math.Clamp(targetX, minX, maxX), Math.Clamp(targetY, minY, maxY));
    }

    public void ScrollToLatest()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible) NotificationScrollViewer.ScrollToEnd();
        }, DispatcherPriority.Background);
    }

    private void QueueRegionUpdate()
    {
        if (!IsVisible || _regionUpdatePending || !OperatingSystem.IsWindows()) return;
        _regionUpdatePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _regionUpdatePending = false;
            UpdateWindowRegionToCards();
        }, DispatcherPriority.Loaded);
    }

    private void UpdateWindowRegionToCards()
    {
        if (!IsVisible || !OperatingSystem.IsWindows() || TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == IntPtr.Zero)
            return;

        // The full-width cards form a contiguous stack. Its layout bounds include the margins
        // and stay fixed during the small render-only entrance translation.
        var bounds = default(PixelRect);
        if (NotificationItems.ItemCount > 0 && NotificationItems.Bounds is { Width: > 0, Height: > 0 } stack &&
            NotificationItems.TranslatePoint(default, this) is { } origin)
        {
            var padded = new Rect(origin, stack.Size).Inflate(12).Intersect(new Rect(Bounds.Size));
            bounds = PixelRect.FromRect(padded, RenderScaling);
        }

        if (_appliedRegion == bounds) return;
        var region = Gdi32.CreateRectRgn(bounds.X, bounds.Y, bounds.Right, bounds.Bottom);
        if (User32.SetWindowRgn(hwnd, region, true) == 0)
        {
            Gdi32.DeleteObject(region);
            return;
        }

        // SetWindowRgn transfers ownership to Windows on success.
        _appliedRegion = bounds;
    }
}
