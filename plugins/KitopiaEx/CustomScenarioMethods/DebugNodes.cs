using System;
using System.Diagnostics;
using System.Threading;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.utility.wait_debug")]
public sealed class DebugNodes
{
    [ScenarioMethod("lang.kitopiaex.utility.debug_value", "value=lang.kitopiaex.utility.value",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.debug_summary", Id = "debug.log-value")]
    public static string LogValue(object? value, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Never stringify, enumerate or forward the original value: image inputs are borrowed.
        var image = value is ScreenCaptureResult capture ? capture.Source : value as Mat;
        var summary = value switch
        {
            null => "null",
            string text => $"String [{text.Length}]",
            Array array => $"{array.GetType().Name} [{array.Length}]",
            _ when image is { IsDisposed: false } => $"{value.GetType().Name} [{image.Width} × {image.Height}]",
            _ => value.GetType().Name
        };
        Kitopia.Logger?.Information("[Scenario] {Summary}", summary);
        return summary;
    }

    [ScenarioMethod("lang.kitopiaex.utility.debug_assert", "condition=lang.kitopiaex.utility.debug_condition",
        "ct=lang.kitopiaex.utility.cancellation", Id = "debug.assert")]
    public static void Assert([SelfInput] bool condition = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!condition) throw new InvalidOperationException(Lang.Get("lang.kitopiaex.utility.debug_assert_failed"));
    }

    [ScenarioMethod("lang.kitopiaex.utility.debug_start", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.debug_timer", Id = "debug.start-timer")]
    public static Stopwatch StartTimer(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Stopwatch.StartNew();
    }

    [ScenarioMethod("lang.kitopiaex.utility.debug_elapsed", "timer=lang.kitopiaex.utility.debug_timer",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.milliseconds", Id = "debug.elapsed")]
    public static double Elapsed(Stopwatch timer, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(timer);
        var milliseconds = timer.Elapsed.TotalMilliseconds;
        Kitopia.Logger?.Information("[Scenario] {ElapsedMilliseconds} ms", milliseconds);
        return milliseconds;
    }
}
