using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Kitopia.Desktop.Controls;

public class MosaicIcon : Control
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public MosaicIcon()
    {
        _timer.Tick += (_, _) => InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer.Start();
    }


    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        if (!this.TryFindResource("SemiColorText0", out var resource) || resource is not IBrush brush)
            return;

        var pen = new Pen(brush, 2d);
        var blockSize = Math.Min(Bounds.Width, Bounds.Height) / 2;

        // 绘制像素方块
        for (var x = 0; x < 2; x++)
        for (var y = 0; y < 2; y++)
            if (Random.Shared.Next(2) == 0)
            {
                var rect = new Rect(x * blockSize, y * blockSize, blockSize, blockSize);
                // 填充方块
                context.FillRectangle(brush, rect);
                // 绘制方块边框
                context.DrawRectangle(pen, rect);
            }
    }
}