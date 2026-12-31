using System;

namespace Kitopia.Feature.Avalonia;

/// <summary>Hosts set the system preference before loading styles. No view or animation is retained here.</summary>
public static class Motion
{
    public static bool IsEnabled { get; set; } = true;
    public static bool IsDisabled => !IsEnabled;
    public static TimeSpan Feedback => IsEnabled ? TimeSpan.FromMilliseconds(80) : TimeSpan.Zero;
    public static TimeSpan State => IsEnabled ? TimeSpan.FromMilliseconds(110) : TimeSpan.Zero;
    public static TimeSpan Enter => IsEnabled ? TimeSpan.FromMilliseconds(155) : TimeSpan.Zero;
    public static TimeSpan Exit => IsEnabled ? TimeSpan.FromMilliseconds(100) : TimeSpan.Zero;
}
