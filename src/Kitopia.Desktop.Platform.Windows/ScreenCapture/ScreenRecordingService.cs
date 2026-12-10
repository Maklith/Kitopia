using System.Diagnostics;
using System.Runtime.InteropServices;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.Media;

namespace Kitopia.Desktop.Platform.Windows.ScreenCapture;

public sealed class ScreenRecordingService : IScreenRecordingService
{
    public async Task RecordAsync(ScreenCaptureInfo captureInfo, ScreenRecordingSettings settings,
        nint excludedWindowHandle, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();
        var ffmpeg = PluginManager.GetEnablePlugins().TryGetValue("kitopiaffmpeg", out var plugin)
            ? plugin.ServiceProvider?.GetService<Ffmpeg>()
            : null;
        if (ffmpeg is not { HasRequiredFiles: true })
            throw new InvalidOperationException("The Kitopia FFmpeg plugin is unavailable or incomplete.");
        _ = ffmpeg.Version;
        if (settings.Container == "gif" && (settings.RecordSystemAudio || settings.RecordMicrophone))
            throw new InvalidOperationException("GIF recordings cannot include audio.");
        if (settings.FramesPerSecond is not (15 or 30 or 60))
            throw new ArgumentOutOfRangeException(nameof(settings.FramesPerSecond));
        if (settings.VideoBitrateMbps is < 1 or > 50)
            throw new ArgumentOutOfRangeException(nameof(settings.VideoBitrateMbps));

        var audioPath = settings.RecordSystemAudio || settings.RecordMicrophone
            ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settings.OutputPath))!,
                $".{Path.GetFileNameWithoutExtension(settings.OutputPath)}.{Guid.NewGuid():N}.wav")
            : null;
        var clock = new Stopwatch();
        Task? audioTask = null;
        ScreenRecordingEncoder? encoder = null;
        var firstFrame = true;
        var nextFrameAt = TimeSpan.Zero;
        var frameInterval = TimeSpan.FromSeconds(1d / settings.FramesPerSecond);
        using var recording = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var affinityApplied = false;
        try
        {
            if (!SetWindowDisplayAffinity(excludedWindowHandle, 0x00000011))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),
                    "Unable to exclude the recording controls from screen capture.");
            affinityApplied = true;
            var videoTask = Task.Run(() => WindowsRecordingCapture.CaptureVideoD3D11(captureInfo,
                settings.IncludeCursor, converter =>
                {
                    var frameAt = clock.Elapsed;
                    if (!firstFrame && frameAt < nextFrameAt) return;
                    if (firstFrame)
                    {
                        clock.Start();
                        frameAt = clock.Elapsed;
                        firstFrame = false;
                        if (audioPath is not null)
                            audioTask = WindowsRecordingCapture.CaptureAudioAsync(settings.RecordSystemAudio,
                                settings.RecordMicrophone, audioPath, clock, recording.Token);
                    }
                    encoder ??= new ScreenRecordingEncoder(ffmpeg, settings.OutputPath, settings.Codec,
                        settings.Container, settings.FramesPerSecond, settings.VideoBitrateMbps,
                        converter.Width, converter.Height, audioPath);
                    encoder.WriteFrame(converter, recording.Token);
                    nextFrameAt += frameInterval;
                    if (nextFrameAt <= frameAt) nextFrameAt = frameAt + frameInterval;
                }, recording.Token), recording.Token);

            using var cancellationWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var stopTask = Task.Delay(Timeout.InfiniteTimeSpan, cancellationWait.Token);
            var completed = await Task.WhenAny(videoTask, stopTask).ConfigureAwait(false);
            if (completed == videoTask)
            {
                recording.Cancel();
                await videoTask.ConfigureAwait(false);
                throw new InvalidOperationException("Screen capture stopped unexpectedly.");
            }
            recording.Cancel();
            try { await videoTask.ConfigureAwait(false); }
            catch (OperationCanceledException) when (recording.IsCancellationRequested) { }
            if (firstFrame || encoder is null)
                throw new InvalidOperationException("No screen frames were captured.");
            encoder.WriteFinalFrame(CancellationToken.None);
            if (audioTask is not null) await audioTask.ConfigureAwait(false);
            await encoder.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            recording.Cancel();
            if (encoder is not null) await encoder.DisposeAsync().ConfigureAwait(false);
            try
            {
                if (audioTask is not null) await audioTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception) { }
            try
            {
                if (audioPath is not null && File.Exists(audioPath)) File.Delete(audioPath);
            }
            finally
            {
                if (affinityApplied) SetWindowDisplayAffinity(excludedWindowHandle, 0x00000000);
            }
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(nint windowHandle, uint affinity);
}
