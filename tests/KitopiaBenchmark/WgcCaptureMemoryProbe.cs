using System.Diagnostics;
using Kitopia.Desktop.Platform.Windows.ScreenCapture;

namespace KitopiaBenchmark;

internal static class WgcCaptureMemoryProbe
{
    public static async Task RunAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The WGC capture memory probe requires Windows.");

        var rounds = args.Length > 0 && int.TryParse(args[0], out var parsedRounds) ? parsedRounds : 4;
        var settleSeconds = args.Length > 1 && int.TryParse(args[1], out var parsedSettle) ? parsedSettle : 12;
        var screenIndex = args.Length > 2 && int.TryParse(args[2], out var parsedScreen) ? parsedScreen : -1;
        var captureOnly = args.Length > 3 && bool.TryParse(args[3], out var parsedCaptureOnly) && parsedCaptureOnly;
        var collectAfterCapture = args.Length > 4 && bool.TryParse(args[4], out var parsedCollect) && parsedCollect;
        var framePoolOnly = args.Length > 5 && bool.TryParse(args[5], out var parsedPoolOnly) && parsedPoolOnly;
        var debugDevice = args.Length > 6 && bool.Parse(args[6]);
        var stage = args.Length > 7 ? Enum.Parse<WgcScreenshotStage>(args[7], ignoreCase: true) : WgcScreenshotStage.Complete;
        if (!Enum.IsDefined(stage) || (stage != WgcScreenshotStage.Complete && (captureOnly || framePoolOnly)))
            throw new ArgumentException("A screenshot stage requires capture-only and frame-pool-only to be false.", nameof(args));
        if (rounds is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(args), "Rounds must be 1 to 20.");
        if (settleSeconds is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(args), "Settle seconds must be 1 to 60.");

        var capture = new ScreenCaptureByWgc();
        var screens = capture.GetAllScreenInfo();
        if (screenIndex < -1 || screenIndex >= screens.Count)
            throw new ArgumentOutOfRangeException(nameof(args), $"Screen index must be -1 or between 0 and {screens.Count - 1}.");
        var selectedScreens = screenIndex < 0 ? screens : [screens[screenIndex]];
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"PID={Environment.ProcessId} Screens={screens.Count} Selected={string.Join(';', selectedScreens.Select(s => s.ScreenInfo))} CaptureOnly={captureOnly} FramePoolOnly={framePoolOnly} CollectAfterCapture={collectAfterCapture} DebugDevice={debugDevice} Stage={stage} Rounds={rounds} SettleSeconds={settleSeconds}");
        Console.WriteLine("BASELINE");
        await Task.Delay(TimeSpan.FromSeconds(settleSeconds));
        ReportMemory(process, round: 0);

        for (var round = 1; round <= rounds; round++)
        {
            var startedAt = Stopwatch.GetTimestamp();
            if (captureOnly || framePoolOnly || debugDevice || stage != WgcScreenshotStage.Complete)
            {
                foreach (var screen in selectedScreens)
                {
                    var result = ScreenCaptureByWgc.CaptureFrames(screen, false, null,
                        CancellationToken.None, captureOnly: captureOnly || framePoolOnly,
                        framePoolOnly: framePoolOnly, debugDevice: debugDevice, stage: stage);
                    result.Source?.Dispose();
                }
            }
            else if (screenIndex < 0)
            {
                var results = capture.CaptureAllScreenMat();
                try
                {
                    foreach (var result in results)
                        result.Source?.Dispose();
                }
                finally
                {
                    results.Clear();
                }
            }
            else
            {
                var result = capture.CaptureScreenMat(selectedScreens[0]);
                result.Source?.Dispose();
            }

            if (collectAfterCapture)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
            }
            var elapsed = Stopwatch.GetElapsedTime(startedAt);
            Console.WriteLine($"ROUND {round} COMPLETE Screens={selectedScreens.Count} ElapsedMs={elapsed.TotalMilliseconds:F0}");
            await Task.Delay(TimeSpan.FromSeconds(settleSeconds));
            ReportMemory(process, round);
        }

        Console.WriteLine("DONE");
    }

    private static void ReportMemory(Process process, int round)
    {
        process.Refresh();
        Console.WriteLine($"MEMORY Round={round} PrivateBytes={process.PrivateMemorySize64} WorkingSetBytes={process.WorkingSet64} ManagedBytes={GC.GetTotalMemory(forceFullCollection: false)}");
    }
}
