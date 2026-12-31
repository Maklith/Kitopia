using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Kitopia.Desktop.Controls;

public class MosaicIcon : Control
{
    public override void Render(DrawingContext context)
    {
        if (!this.TryFindResource("SemiColorText0", out var resource) || resource is not IBrush brush)
            return;

        var blockSize = Math.Min(Bounds.Width, Bounds.Height) / 3;
        for (var row = 0; row < 3; row++)
        for (var column = row % 2; column < 3; column += 2)
            context.FillRectangle(brush, new Rect(column * blockSize, row * blockSize, blockSize, blockSize));
    }
}