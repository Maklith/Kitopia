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
    int VideoBitrateMbps = 8);

public interface IScreenRecordingService
{
    Task RecordAsync(ScreenCaptureInfo captureInfo, ScreenRecordingSettings settings, nint excludedWindowHandle,
        CancellationToken cancellationToken);
}
