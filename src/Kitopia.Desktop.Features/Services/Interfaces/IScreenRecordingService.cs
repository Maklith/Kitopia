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
    int VideoBitrateMbps = 8)
{
    public const int MinFramesPerSecond = 1;
    public const int MaxFramesPerSecond = 300;
    public const int MinVideoBitrateMbps = 1;
    public const int MaxVideoBitrateMbps = 200;
}

public interface IScreenRecordingService
{
    Task RecordAsync(ScreenCaptureInfo captureInfo, ScreenRecordingSettings settings, IReadOnlyList<nint> excludedWindowHandles,
        Action onRecordingStarted, CancellationToken cancellationToken);
}
