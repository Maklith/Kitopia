using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Kitopia.Desktop.Controls.Capture;

// The screenshot stays still. Only the four rectangles outside the selection change during a drag.
internal sealed class SelectionShade : Control
{
    private static readonly IBrush Shade = new ImmutableSolidColorBrush(Colors.Black, 0.5);
    private Rect _selection;

    public Rect Selection
    {
        get => _selection;
        set
        {
            if (_selection == value) return;
            _selection = value;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        var hole = bounds.Intersect(Selection);
        if (hole.Width <= 0 || hole.Height <= 0)
        {
            context.FillRectangle(Shade, bounds);
            return;
        }

        context.FillRectangle(Shade, new Rect(0, 0, bounds.Width, hole.Top));
        context.FillRectangle(Shade, new Rect(0, hole.Bottom, bounds.Width, bounds.Height - hole.Bottom));
        context.FillRectangle(Shade, new Rect(0, hole.Top, hole.Left, hole.Height));
        context.FillRectangle(Shade, new Rect(hole.Right, hole.Top, bounds.Width - hole.Right, hole.Height));
    }
}
