using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Platform;
using Bitmap = Avalonia.Media.Imaging.Bitmap;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace Kitopia.Desktop.Features.Utils;

public static class DrawingBitmapToAvaloniaEx
{
    /// <summary>Copies the pixels and disposes the source bitmap, including on conversion failure.</summary>
    [SupportedOSPlatform("windows6.1")]
    public static Bitmap ToAvaloniaBitmap(this System.Drawing.Bitmap bitmapTmp)
    {
        using (bitmapTmp)
        {
            var data = bitmapTmp.LockBits(new Rectangle(0, 0, bitmapTmp.Width, bitmapTmp.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                return new Bitmap(Avalonia.Platform.PixelFormat.Bgra8888, AlphaFormat.Unpremul,
                    data.Scan0, new PixelSize(data.Width, data.Height), new Vector(96, 96), data.Stride);
            }
            finally
            {
                bitmapTmp.UnlockBits(data);
            }
        }
    }
}