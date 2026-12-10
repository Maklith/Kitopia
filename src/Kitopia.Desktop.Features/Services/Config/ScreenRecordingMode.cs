using System.ComponentModel;

namespace Kitopia.Desktop.Features.Services.Config;

public enum ScreenRecordingMode
{
    [Description("lang.kitopia.screen_recording_mode_region")]
    Region = 0,
    [Description("lang.kitopia.screen_recording_mode_window")]
    Window = 1,
    [Description("lang.kitopia.screen_recording_mode_full_screen")]
    FullScreen = 2
}
