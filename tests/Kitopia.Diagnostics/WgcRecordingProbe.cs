using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text.Json;
using System.Windows.Forms;
using Kitopia.Desktop.Platform.Windows.ScreenCapture;
using PluginCore;
using PluginCore.Media;

namespace KitopiaBenchmark;

internal static class WgcRecordingProbe
{
    public static async Task RunAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The WGC recording benchmark requires Windows.");

        var durationSeconds = ParseInt(args, 0, 8, 3, 60, "duration seconds");
        var fps = ParseInt(args, 1, 30, 15, 60, "FPS");
        if (fps is not (15 or 30 or 60)) throw new ArgumentOutOfRangeException(nameof(args), "FPS must be 15, 30, or 60.");
        var outputPath = Path.GetFullPath(args.Length > 2
            ? args[2]
            : Path.Combine("artifacts", "verification", "wgc-recording-benchmark",
                $"wgc-recording-{DateTime.Now:yyyyMMdd-HHmmss}.mp4"));
        var reportPath = outputPath + ".benchmark.json";
        if (File.Exists(outputPath) || File.Exists(reportPath))
            throw new IOException($"Benchmark output or report already exists: {outputPath}");
        var ffmpegDirectory = Path.GetFullPath(args.Length > 3
            ? args[3]
            : Path.Combine("artifacts", "ffmpeg", "win-x64", "tools", "ffmpeg"));
        if (!File.Exists(Path.Combine(ffmpegDirectory, "ffmpeg.exe")))
            throw new FileNotFoundException("Pass the directory containing the FFmpeg plugin tools.",
                Path.Combine(ffmpegDirectory, "ffmpeg.exe"));

        var capture = new ScreenCaptureByWgc();
        var captureInfo = capture.GetAllScreenInfo().FirstOrDefault();
        if (captureInfo.ScreenInfo is not { } screen)
            throw new InvalidOperationException("WGC did not find a display to capture.");
        var captureWidth = screen.Width;
        var captureHeight = screen.Height;
        if (captureWidth <= 0 || captureHeight <= 0)
            throw new InvalidOperationException("The selected display has an invalid size.");
        captureInfo.RequestRect = new Rect(0, 0, captureWidth, captureHeight);

        Form? patternForm = null;
        var paints = 0;
        var initialPaints = 0;
        var formReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFrameSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            try
            {
                Application.EnableVisualStyles();
                patternForm = CreatePatternWindow(screen, captureWidth, captureHeight);
                patternForm.Paint += (_, _) => Interlocked.Increment(ref paints);
                patternForm.Shown += (_, _) => formReady.TrySetResult();
                Application.Run(patternForm);
            }
            catch (Exception exception)
            {
                formReady.TrySetException(exception);
            }
        }) { Name = "WGC benchmark pattern" };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();
        try
        {
            await formReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch
        {
            ClosePatternWindow(patternForm);
            if (uiThread.IsAlive) uiThread.Join(TimeSpan.FromSeconds(3));
            throw;
        }
        var windowInfo = capture.GetAllWindowInfo().FirstOrDefault(window => window.Hwnd == patternForm!.Handle);
        if (windowInfo.Hwnd == 0)
        {
            ClosePatternWindow(patternForm);
            if (uiThread.IsAlive) uiThread.Join(TimeSpan.FromSeconds(3));
            throw new InvalidOperationException("Windows did not expose the benchmark window to WGC.");
        }
        captureInfo.ScreenCaptureType = ScreenCaptureType.窗口;
        captureInfo.WindowInfo = windowInfo;

        if (File.Exists(outputPath) || File.Exists(reportPath))
        {
            ClosePatternWindow(patternForm);
            if (uiThread.IsAlive) uiThread.Join(TimeSpan.FromSeconds(3));
            throw new IOException($"Benchmark output or report already exists: {outputPath}");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var callbackTimes = new List<double>();
        var submitTimes = new List<double>();
        var encodedFrames = 0;
        var skippedFrames = 0;
        var captureClock = new Stopwatch();
        var ffmpeg = new Ffmpeg(ffmpegDirectory);
        var benchmarkStart = Stopwatch.StartNew();
        ScreenRecordingEncoder? encoder = null;
        var capturedWidth = 0;
        var capturedHeight = 0;

        try
        {
            using var stop = new CancellationTokenSource();
            var captureTask = Task.Run(() => ScreenCaptureByWgc.CaptureFrames(captureInfo, false, null,
                stop.Token, onGpuFrame: converter =>
                {
                    var frameAt = captureClock.Elapsed;
                    if (encoder is null)
                    {
                        initialPaints = Volatile.Read(ref paints);
                        captureClock.Start();
                        firstFrameSeen.TrySetResult();
                    }
                    callbackTimes.Add(frameAt.TotalMilliseconds);

                    if (encoder is null)
                    {
                        capturedWidth = converter.Width;
                        capturedHeight = converter.Height;
                        encoder = new ScreenRecordingEncoder(ffmpeg, outputPath, "libopenh264", "mp4", fps, 8,
                            capturedWidth, capturedHeight, null);
                    }
                    var submitStarted = Stopwatch.GetTimestamp();
                    if (!encoder.WriteFrameAt(frameAt, converter, stop.Token))
                    {
                        skippedFrames++;
                        return;
                    }
                    submitTimes.Add(Stopwatch.GetElapsedTime(submitStarted).TotalMilliseconds);
                    encodedFrames++;
                }));

            var firstCapture = await Task.WhenAny(firstFrameSeen.Task, captureTask);
            if (firstCapture == captureTask)
            {
                await captureTask;
                throw new InvalidOperationException("WGC ended before producing its first frame.");
            }
            await firstFrameSeen.Task;
            var durationTask = Task.Delay(TimeSpan.FromSeconds(durationSeconds));
            if (await Task.WhenAny(captureTask, durationTask) == captureTask)
                await captureTask;
            await durationTask;
            captureClock.Stop();
            var patternPaints = Volatile.Read(ref paints) - initialPaints;
            stop.Cancel();
            try
            {
                await captureTask;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }

            captureClock.Stop();
            var captureDuration = captureClock.Elapsed;
            if (encodedFrames == 0 || encoder is null)
                throw new InvalidOperationException("WGC produced no frames for the benchmark.");
            if (!encoder.UsedNvenc) throw new InvalidOperationException("The production encoder fell back instead of using NVENC.");
            using var finish = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var beforeStop = encoder.FramesWritten;
            encoder.FillToDuration(captureDuration, finish.Token);
            var finalizeStarted = Stopwatch.GetTimestamp();
            await encoder.FinishAsync(finish.Token);
            var finalizeMs = Stopwatch.GetElapsedTime(finalizeStarted).TotalMilliseconds;
            benchmarkStart.Stop();

            var file = await ProbeOutputAsync(ffmpegDirectory, outputPath);
            var report = new
            {
                machine = Environment.MachineName,
                os = Environment.OSVersion.VersionString,
                runtime = Environment.Version.ToString(),
                logicalProcessors = Environment.ProcessorCount,
                captureTarget = "wgc-window",
                screen = new { width = captureWidth, height = captureHeight },
                capturedRegion = new { width = capturedWidth, height = capturedHeight },
                codec = "h264_nvenc",
                targetFps = fps,
                captureDurationSeconds = captureDuration.TotalSeconds,
                patternPaints,
                patternPaintFps = patternPaints / captureDuration.TotalSeconds,
                wgcCallbackFrames = callbackTimes.Count,
                wgcCallbackFps = callbackTimes.Count / captureDuration.TotalSeconds,
                fpsLimitedCaptureFramesWritten = encodedFrames,
                gapFrameRepeats = beforeStop - encodedFrames,
                finalFrameRepeats = encoder.FramesWritten - beforeStop,
                encoderInputFrames = encoder.FramesWritten,
                fpsLimitSkippedFrames = skippedFrames,
                encoderInputFps = encoder.FramesWritten / captureDuration.TotalSeconds,
                callbackIntervalMs = SummarizeIntervals(callbackTimes),
                gpuToNvencSubmitMs = Summarize(submitTimes),
                finalizeMs,
                totalBenchmarkSeconds = benchmarkStart.Elapsed.TotalSeconds,
                outputBytes = new FileInfo(outputPath).Length,
                output = file
            };
            var reportJson = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
            Console.WriteLine(reportJson);
            await File.WriteAllTextAsync(reportPath, reportJson);
            Console.WriteLine($"Video: {outputPath}");
            Console.WriteLine($"Report: {reportPath}");
        }
        catch (UnauthorizedAccessException exception) when (exception.HResult == unchecked((int)0x80070005))
        {
            throw new UnauthorizedAccessException(
                "Windows denied WGC capture-item creation (E_ACCESSDENIED). No performance result was produced; run in a desktop session where WGC capture is permitted.",
                exception);
        }
        finally
        {
            if (encoder is not null) await encoder.DisposeAsync();
            ClosePatternWindow(patternForm);
            if (uiThread.IsAlive) uiThread.Join(TimeSpan.FromSeconds(3));
        }
    }

    private static Form CreatePatternWindow(Rect screen, int screenWidth, int screenHeight)
    {
        var frame = 0;
        var form = new Form
        {
            Text = "Kitopia WGC recording benchmark",
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = true,
            TopMost = false,
            StartPosition = FormStartPosition.Manual,
            Location = new Point(screen.X, screen.Y),
            ClientSize = new Size(screenWidth, screenHeight),
            BackColor = Color.Black
        };
        var timer = new System.Windows.Forms.Timer { Interval = 16 };
        timer.Tick += (_, _) =>
        {
            frame++;
            form.Invalidate();
        };
        form.Paint += (_, e) =>
        {
            var bounds = form.ClientRectangle;
            e.Graphics.Clear(Color.FromArgb(18, 24, 32));
            var barWidth = Math.Max(1, bounds.Width / 32);
            for (var i = 0; i < 32; i++)
            {
                var phase = (frame * 0.11 + i * 0.57) % (Math.PI * 2);
                var barHeight = (int)(bounds.Height * (0.2 + 0.7 * (0.5 + 0.5 * Math.Sin(phase))));
                using var brush = new SolidBrush(Color.FromArgb(220, (i * 47 + frame) % 256,
                    (i * 83 + frame * 3) % 256, (i * 29 + frame * 7) % 256));
                e.Graphics.FillRectangle(brush, i * barWidth, bounds.Height - barHeight, barWidth - 2, barHeight);
            }
            var ballX = (frame * 9) % Math.Max(1, bounds.Width - 72);
            using var ballBrush = new SolidBrush(Color.White);
            e.Graphics.FillEllipse(ballBrush, ballX, 24, 48, 48);
            e.Graphics.DrawString($"WGC benchmark frame {frame}", form.Font, Brushes.White, 16, 16);
        };
        form.Shown += (_, _) => timer.Start();
        form.FormClosed += (_, _) => timer.Dispose();
        return form;
    }

    private static void ClosePatternWindow(Form? form)
    {
        if (form is null || form.IsDisposed || !form.IsHandleCreated) return;
        try { form.BeginInvoke(new Action(form.Close)); }
        catch (InvalidOperationException) { }
    }

    private static async Task<object> ProbeOutputAsync(string ffmpegDirectory, string outputPath)
    {
        var start = new ProcessStartInfo(Path.Combine(ffmpegDirectory, "ffprobe.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[]
                 {
                     "-v", "error", "-count_frames", "-select_streams", "v:0", "-show_entries",
                     "stream=codec_name,width,height,r_frame_rate,avg_frame_rate,duration,nb_read_frames",
                     "-of", "json", outputPath
                 })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start ffprobe.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var errors = await errorTask;
        if (process.ExitCode != 0) throw new InvalidDataException($"ffprobe failed: {errors}");
        using var json = JsonDocument.Parse(output);
        var stream = json.RootElement.GetProperty("streams")[0];
        return new
        {
            codec = stream.GetProperty("codec_name").GetString(),
            width = stream.GetProperty("width").GetInt32(),
            height = stream.GetProperty("height").GetInt32(),
            frameRate = stream.GetProperty("avg_frame_rate").GetString(),
            durationSeconds = ParseProbeNumber(stream, "duration"),
            frames = ParseProbeNumber(stream, "nb_read_frames")
        };
    }

    private static double? ParseProbeNumber(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) &&
        double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private static int ParseInt(string[] args, int index, int defaultValue, int minimum, int maximum, string name)
    {
        if (args.Length <= index) return defaultValue;
        if (!int.TryParse(args[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ||
            value < minimum || value > maximum)
            throw new ArgumentOutOfRangeException(nameof(args), $"{name} must be between {minimum} and {maximum}.");
        return value;
    }

    private static object Summarize(List<double> values)
    {
        if (values.Count == 0) return new { samples = 0, p50 = 0d, p95 = 0d, max = 0d };
        var sorted = values.Order().ToArray();
        return new
        {
            samples = sorted.Length,
            p50 = Percentile(sorted, 0.50),
            p95 = Percentile(sorted, 0.95),
            max = sorted[^1]
        };
    }

    private static object SummarizeIntervals(List<double> timestamps)
    {
        var intervals = new List<double>(Math.Max(0, timestamps.Count - 1));
        for (var i = 1; i < timestamps.Count; i++) intervals.Add(timestamps[i] - timestamps[i - 1]);
        return Summarize(intervals);
    }

    private static double Percentile(double[] sorted, double percentile) =>
        sorted[Math.Clamp((int)Math.Ceiling(sorted.Length * percentile) - 1, 0, sorted.Length - 1)];
}
