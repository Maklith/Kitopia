using System;
using System.Collections.Generic;
using PluginCore;

namespace Kitopia.Desktop.Features.Services.Interfaces;

// Optional path for selection windows. An unsupported provider falls back to the SDK's owned Mat results.
public interface IScreenCapturePreview
{
    List<ScreenCaptureInfo>? GetPreviewScreens();

    // The destination starts at this screen's top-left pixel in a BGRA canvas, borrowed only for this call.
    void CopyPreview(ScreenCaptureInfo screen, Span<byte> destination, int rowBytes);
}
