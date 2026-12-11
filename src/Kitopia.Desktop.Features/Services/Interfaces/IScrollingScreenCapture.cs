using System;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using PluginCore;

namespace Kitopia.Desktop.Features.Services.Interfaces;

public interface IScrollingScreenCapture
{
    bool TryExcludeWindowFromCapture(nint windowHandle);

    (IDisposable Subscription, Func<bool>? ScrollDown)? WatchInput(PluginCore.Rect selection, int anchorX, int anchorY,
        Action takeOver, Action cancel);

    // Callbacks run sequentially on the capture thread and borrow each frame for the duration of the call.
    // Finish requests a final sample, while cancellation discards the session.
    Task CaptureAsync(ScreenCaptureInfo info, Action<Mat> onFrame, CancellationToken finish,
        CancellationToken cancellationToken);
}
