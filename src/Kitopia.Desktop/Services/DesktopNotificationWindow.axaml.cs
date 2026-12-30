using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vanara.PInvoke;

namespace Kitopia.Desktop.Services;

public partial class DesktopNotificationWindow : Window
{
    private readonly DispatcherTimer _regionSyncTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };

    public DesktopNotificationWindow()
    {
        InitializeComponent();
        _regionSyncTimer.Tick += (_, _) => UpdateWindowRegionToCards();

        // Moving or clipping the HWND in IsVisibleChanged can feed its default size back into the first layout.
        Opened += (_, _) =>
        {
            Reposition();
            ScrollToLatest();
            UpdateWindowRegionToCards();
        };
        SizeChanged += (_, _) =>
        {
            if (IsVisible)
            {
                Reposition();
                UpdateWindowRegionToCards();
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
        Dispatcher.UIThread.Post(() => NotificationScrollViewer.ScrollToEnd(), DispatcherPriority.Background);
    }

    protected override void IsVisibleChanged(AvaloniaPropertyChangedEventArgs e)
    {
        base.IsVisibleChanged(e);
        if (e.NewValue is true)
        {
            _regionSyncTimer.Start();
        }
        else
        {
            _regionSyncTimer.Stop();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _regionSyncTimer.Stop();
        base.OnClosed(e);
    }

    private void UpdateWindowRegionToCards()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var hwnd = TryGetPlatformHandle()?.Handle;
        if (!hwnd.HasValue)
        {
            return;
        }

        var scale = RenderScaling <= 0 ? 1 : RenderScaling;
        var shadowPadding = Math.Max(1, (int)Math.Ceiling(12 * scale));
        var unionRegion = Gdi32.CreateRectRgn(0, 0, 0, 0);

        try
        {
            var cards = this.GetVisualDescendants()
                .OfType<Control>()
                .Where(control => control.Classes.Contains("notification-card")
                                  && control is { IsVisible: true, Bounds: { Width: > 0, Height: > 0 } });

            foreach (var card in cards)
            {
                var topLeft = card.TranslatePoint(default, this);
                if (topLeft is null)
                {
                    continue;
                }

                var left = (int)Math.Floor(topLeft.Value.X * scale) - shadowPadding;
                var top = (int)Math.Floor(topLeft.Value.Y * scale) - shadowPadding;
                var right = (int)Math.Ceiling((topLeft.Value.X + card.Bounds.Width) * scale) + shadowPadding;
                var bottom = (int)Math.Ceiling((topLeft.Value.Y + card.Bounds.Height) * scale) + shadowPadding;

                var cardRegion = Gdi32.CreateRectRgn(left, top, right, bottom);
                Gdi32.CombineRgn(unionRegion, unionRegion, cardRegion, Gdi32.RGN_COMB.RGN_OR);
                Gdi32.DeleteObject(cardRegion);
            }

            if (User32.SetWindowRgn(hwnd.Value, unionRegion, true) == 0)
            {
                Gdi32.DeleteObject(unionRegion);
            }
        }
        catch
        {
            Gdi32.DeleteObject(unionRegion);
            throw;
        }
    }
}
