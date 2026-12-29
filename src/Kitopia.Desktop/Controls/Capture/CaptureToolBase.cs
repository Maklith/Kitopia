using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Kitopia.Desktop.Controls.Capture;

public class CaptureToolBase : ContentControl
{
    public static readonly StyledProperty<bool> IsSelectedProperty =
        AvaloniaProperty.Register<CaptureToolBase, bool>(nameof(IsSelected));

    public bool IsSelected
    {
        get => GetValue(IsSelectedProperty);
        set => SetValue(IsSelectedProperty, value);
    }

    protected void SelectOnCanvas()
    {
        if (this.GetVisualParent() is Canvas canvas)
        {
            foreach (var child in canvas.Children)
                if (child is CaptureToolBase tool)
                    tool.IsSelected = false;
        }

        IsSelected = true;
    }
}