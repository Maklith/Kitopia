using System;
using Avalonia;

namespace Kitopia.Desktop.Windows;

internal static class WindowPlacement
{
    internal static PixelPoint BesidePoint(
        PixelPoint anchor,
        PixelRect workingArea,
        double targetScaling,
        Size dipSize,
        double currentScaling = 0)
    {
        var scale = targetScaling > 0 ? targetScaling : 1.0;
        var effectiveScale = Math.Max(scale, currentScaling);
        var width = Math.Clamp((int)Math.Ceiling(dipSize.Width * effectiveScale), 1, Math.Max(1, workingArea.Width));
        var height = Math.Clamp((int)Math.Ceiling(dipSize.Height * effectiveScale), 1, Math.Max(1, workingArea.Height));
        var gap = (int)Math.Ceiling(8 * scale);

        var anchorX = Math.Clamp(anchor.X, workingArea.X, workingArea.Right);
        var anchorY = Math.Clamp(anchor.Y, workingArea.Y, workingArea.Bottom);
        var x = anchorX + gap;
        var y = anchorY + gap;
        if (x + width > workingArea.Right) x = anchorX - gap - width;
        if (y + height > workingArea.Bottom) y = anchorY - gap - height;

        var maxX = Math.Max(workingArea.X, workingArea.Right - width);
        var maxY = Math.Max(workingArea.Y, workingArea.Bottom - height);
        return new PixelPoint(Math.Clamp(x, workingArea.X, maxX), Math.Clamp(y, workingArea.Y, maxY));
    }
}
