using OpenCvSharp;
using PluginCore;

namespace Kitopia.Desktop.Platform.Windows.ScreenCapture;

public static partial class WindowsRecordingCapture {
    /// <summary>Captures BGRA frames on the calling worker. Each frame is valid only during the callback.</summary>
    internal static void CaptureVideoD3D11(ScreenCaptureInfo info, bool cursor,
        Action<D3D11ColorConverter> onFrame, CancellationToken stop) {
        ArgumentNullException.ThrowIfNull(onFrame);
        ScreenCaptureByWgc.CaptureFrames(info, cursor, null, stop, onGpuFrame: onFrame);
    }
}
