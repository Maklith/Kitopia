using OpenCvSharp;
using PluginCore;

namespace Kitopia.Desktop.Features.Ocr;

public interface IOcrResultWindow
{
    void Show(Mat image, IReadOnlyList<OcrTextRegion> regions);
}
