using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Kitopia.Feature.Localization;
using OpenCvSharp;
using Window = Avalonia.Controls.Window;

namespace Kitopia.Desktop.Windows;

public partial class LongScreenshotProgressWindow : Window
{
    private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task<bool> Completion => _completion.Task;

    public LongScreenshotProgressWindow()
    {
        InitializeComponent();
    }

    internal bool TryPositionOutside(PixelRect selection, PixelPoint confirmedAt)
    {
        var preferred = Screens.ScreenFromPoint(selection.Center) ?? Screens.Primary;
        foreach (var screen in Screens.All.OrderByDescending(screen => screen.Equals(preferred)))
        {
            var area = screen.WorkingArea;
            var width = (int)Math.Ceiling(Width * screen.Scaling);
            var height = (int)Math.Ceiling(Height * screen.Scaling);
            if (width > area.Width || height > area.Height) continue;

            var x = Math.Clamp(selection.X, area.X, area.Right - width);
            var y = Math.Clamp(selection.Y, area.Y, area.Bottom - height);
            PixelPoint[] candidates =
            [
                new(selection.Right, y), new(selection.X - width, y),
                new(x, selection.Bottom), new(x, selection.Y - height), area.Position
            ];
            foreach (var point in candidates)
            {
                var bounds = new PixelRect(point, new PixelSize(width, height));
                if (!area.Contains(bounds) || bounds.Intersects(selection)) continue;
                Position = point;
                return true;
            }
        }

        if (preferred is { } fallback)
        {
            var area = fallback.WorkingArea;
            var width = (int)Math.Ceiling(Width * fallback.Scaling);
            var height = (int)Math.Ceiling(Height * fallback.Scaling);
            var right = Math.Max(area.X, area.Right - width);
            var bottom = Math.Max(area.Y, area.Bottom - height);
            Position = new PixelPoint(
                confirmedAt.X < area.Center.X ? right : area.X,
                confirmedAt.Y < area.Center.Y ? bottom : area.Y);
        }
        else
        {
            Position = selection.Position;
        }
        return false;
    }

    internal void EnableDragging()
    {
        PreviewHeader.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
        };
    }

    internal void UpdateImage(Mat mat)
    {
        var scale = Math.Min(1, Math.Min(Width / mat.Cols, Height / mat.Rows));
        var size = new PixelSize(Math.Max(1, (int)(mat.Cols * scale)), Math.Max(1, (int)(mat.Rows * scale)));
        var bitmap = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888);
        var previous = PreviewImage.Source as Bitmap;
        try
        {
            using (var buffer = bitmap.Lock())
            using (var thumbnail = Mat.WrapPixelData(size.Height, size.Width, MatType.CV_8UC4,
                       buffer.Address, buffer.RowBytes))
            {
                Cv2.Resize(mat, thumbnail, thumbnail.Size());
            }
            PreviewImage.Source = bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        previous?.Dispose();
        FinishButton.IsEnabled = true;
    }

    internal void ShowAutoScrollHint(bool paused) => PreviewHeader.Text = Lang.Get(paused
        ? "lang.kitopia.scrolling_screenshot_auto_scroll_paused"
        : "lang.kitopia.scrolling_screenshot_auto_scroll");

    internal void ShowManualScrollHint() =>
        PreviewHeader.Text = Lang.Get("lang.kitopia.scrolling_screenshot_move_manually");

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        var bitmap = PreviewImage.Source as Bitmap;
        PreviewImage.Source = null;
        bitmap?.Dispose();
        _completion.TrySetResult(false);
        base.OnClosed(e);
    }

    private void FinishButton_Click(object? sender, RoutedEventArgs e)
    {
        _completion.TrySetResult(true);
        Close();
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e) => Close();
}
