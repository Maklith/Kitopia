using Kitopia.Desktop.Features.Services.Config;
using PluginCore;

namespace Kitopia.Desktop.Features.Services.Interfaces;

public sealed record ScreenRecordingSettings(
    string OutputPath,
    string Container,
    string Codec,
    int FramesPerSecond,
    bool RecordSystemAudio,
    bool RecordMicrophone,
    bool IncludeCursor,
    int VideoBitrateMbps = 8,
    ScreenRecordingMode Mode = ScreenRecordingMode.Region)
{
    public const int MinFramesPerSecond = 1;
    public const int MaxFramesPerSecond = 300;
    public const int MinVideoBitrateMbps = 1;
    public const int MaxVideoBitrateMbps = 200;
}

public interface IScreenRecordingService
{
    bool TryGetWindowBounds(nint windowHandle, out ScreenRecordingWindowBounds bounds);
    void ConfigureClickThroughOverlay(nint windowHandle);
    Task RecordAsync(ScreenCaptureInfo captureInfo, ScreenRecordingSettings settings, IReadOnlyList<nint> excludedWindowHandles,
        Action onRecordingStarted, CancellationToken cancellationToken);
}

public readonly record struct ScreenRecordingWindowBounds(int X, int Y, int Width, int Height);
