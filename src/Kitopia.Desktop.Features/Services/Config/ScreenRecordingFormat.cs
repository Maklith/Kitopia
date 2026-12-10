using System.ComponentModel;

namespace Kitopia.Desktop.Features.Services.Config;

public enum ScreenRecordingFormat
{
    [Description("lang.kitopia.screen_recording_h264_mp4")]
    H264Mp4 = 0,
    [Description("lang.kitopia.screen_recording_h265_mp4")]
    H265Mp4 = 1,
    [Description("lang.kitopia.screen_recording_vp9_webm")]
    Vp9WebM = 2,
    [Description("lang.kitopia.screen_recording_av1_webm")]
    Av1WebM = 3,
    [Description("lang.kitopia.screen_recording_gif")]
    Gif = 4
}
