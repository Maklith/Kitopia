using System;
using OpenCvSharp;

namespace Kitopia.Desktop.Features.Utils.ImageTools;

public static class GaussianBlur
{
    // For integral sigma, the three-box Gaussian approximation uses widths 2σ-1, 2σ-1, 2σ+1.
    // Blur the caller's separate overlay in place, leaving the original screenshot untouched.
    public static void Apply(Mat overlay, int radius)
    {
        var diameter = 2 * Math.Clamp(radius, 1, 15);
        var narrow = new Size(diameter - 1, diameter - 1);
        var wide = new Size(diameter + 1, diameter + 1);
        Cv2.Blur(overlay, overlay, narrow, borderType: BorderTypes.Replicate);
        Cv2.Blur(overlay, overlay, narrow, borderType: BorderTypes.Replicate);
        Cv2.Blur(overlay, overlay, wide, borderType: BorderTypes.Replicate);
    }
}
