using System.Diagnostics;
using System.Runtime.InteropServices;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Media;
using Vanara.PInvoke;

namespace Kitopia.Desktop.Platform.Windows.ScreenCapture;

public sealed class ScreenRecordingService : IScreenRecordingService
{
    public bool TryGetWindowBounds(nint windowHandle, out ScreenRecordingWindowBounds bounds)
    {
        bounds = default;
        if (windowHandle == 0 || !User32.IsWindow(windowHandle) ||
            !User32.IsWindowVisible(windowHandle) || User32.IsIconic(windowHandle))
            return false;
        if (!User32.GetWindowRect(windowHandle, out var rect) || rect.Width <= 0 || rect.Height <= 0)
            return false;
        bounds = new ScreenRecordingWindowBounds(rect.left, rect.top, rect.Width, rect.Height);
        return true;
    }

    public void ConfigureClickThroughOverlay(nint windowHandle)
    {
        var style = User32.GetWindowLong(windowHandle, User32.WindowLongFlags.GWL_EXSTYLE);
        var clickThroughStyle = style | (int)User32.WindowStylesEx.WS_EX_TRANSPARENT |
            (int)User32.WindowStylesEx.WS_EX_TOOLWINDOW | (int)User32.WindowStylesEx.WS_EX_LAYERED;
        User32.SetWindowLong(windowHandle, User32.WindowLongFlags.GWL_EXSTYLE, clickThroughStyle);
        if (User32.GetWindowLong(windowHandle, User32.WindowLongFlags.GWL_EXSTYLE) != clickThroughStyle)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),
                "Unable to enable click-through recording outline.");
        if (!User32.SetWindowPos(windowHandle, IntPtr.Zero, 0, 0, 0, 0,
            User32.SetWindowPosFlags.SWP_NOMOVE | User32.SetWindowPosFlags.SWP_NOSIZE |
            User32.SetWindowPosFlags.SWP_NOZORDER | User32.SetWindowPosFlags.SWP_FRAMECHANGED |
            User32.SetWindowPosFlags.SWP_NOACTIVATE))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),
                "Unable to refresh click-through recording outline style.");
    }

    public async Task RecordAsync(ScreenCaptureInfo captureInfo, ScreenRecordingSettings settings,
        IReadOnlyList<nint> excludedWindowHandles, Action onRecordingStarted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(excludedWindowHandles);
        ArgumentNullException.ThrowIfNull(onRecordingStarted);
        if (excludedWindowHandles.Count == 0) throw new ArgumentException("At least one overlay window must be excluded.", nameof(excludedWindowHandles));
        cancellationToken.ThrowIfCancellationRequested();
        var ffmpeg = PluginManager.GetEnablePlugins().TryGetValue("kitopiaffmpeg", out var plugin)
            ? plugin.ServiceProvider?.GetService<Ffmpeg>()
            : null;
        if (ffmpeg is not { HasRequiredFiles: true })
            throw new InvalidOperationException("The Kitopia FFmpeg plugin is unavailable or incomplete.");
        _ = ffmpeg.Version;
        if (settings.Container == "gif" && (settings.RecordSystemAudio || settings.RecordMicrophone))
            throw new InvalidOperationException("GIF recordings cannot include audio.");
        if (settings.FramesPerSecond is < ScreenRecordingSettings.MinFramesPerSecond or > ScreenRecordingSettings.MaxFramesPerSecond)
            throw new ArgumentOutOfRangeException(nameof(settings.FramesPerSecond));
        if (settings.VideoBitrateMbps is < ScreenRecordingSettings.MinVideoBitrateMbps or > ScreenRecordingSettings.MaxVideoBitrateMbps)
            throw new ArgumentOutOfRangeException(nameof(settings.VideoBitrateMbps));

        var audioPath = settings.RecordSystemAudio || settings.RecordMicrophone
            ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settings.OutputPath))!,
                $".{Path.GetFileNameWithoutExtension(settings.OutputPath)}.{Guid.NewGuid():N}.wav")
            : null;
        var clock = new Stopwatch();
        Task? audioTask = null;
        var encoder = (ScreenRecordingEncoder?)null;
        Exception? captureFailure = null;
        Exception? audioFailure = null;
        var firstFrame = true;
        var recordingStarted = false;
        var nextFrameAt = TimeSpan.Zero;
        var frameInterval = TimeSpan.FromSeconds(1d / settings.FramesPerSecond);
        using var recording = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var stopClock = cancellationToken.Register(clock.Stop);
        var affinityApplied = new List<nint>();
        try
        {
            foreach (var handle in excludedWindowHandles)
            {
                if (!User32.SetWindowDisplayAffinity(handle, ScreenCaptureManager.ExcludeFromCapture))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),
                        "Unable to exclude the recording controls from screen capture.");
                affinityApplied.Add(handle);
            }
            var videoTask = Task.Run(() => WindowsRecordingCapture.CaptureVideoD3D11(captureInfo,
                settings.IncludeCursor, converter =>
                {
                    var frameAt = clock.Elapsed;
                    if (!firstFrame && frameAt < nextFrameAt) return;
                    if (firstFrame)
                    {
                        clock.Start();
                        frameAt = TimeSpan.Zero;
                        firstFrame = false;
                        if (audioPath is not null)
                            audioTask = WindowsRecordingCapture.CaptureAudioAsync(settings.RecordSystemAudio,
                                settings.RecordMicrophone, audioPath, clock, recording.Token);
                    }
                    encoder ??= new ScreenRecordingEncoder(ffmpeg, settings.OutputPath, settings.Codec,
                        settings.Container, settings.FramesPerSecond, settings.VideoBitrateMbps,
                        converter.Width, converter.Height, audioPath);
                    var frameSlot = TimeSpan.FromTicks(frameAt.Ticks / frameInterval.Ticks * frameInterval.Ticks);
                    while (nextFrameAt < frameSlot)
                    {
                        encoder.WriteRepeatedFrame(recording.Token);
                        nextFrameAt += frameInterval;
                    }
                    encoder.WriteFrame(converter, recording.Token);
                    if (!recordingStarted && encoder.HasEncodedFrame)
                    {
                        recordingStarted = true;
                        onRecordingStarted();
                    }
                    nextFrameAt = frameSlot + frameInterval;
                }, recording.Token), recording.Token);

            try { await videoTask.ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (TimeoutException) { throw; }
            catch (Exception exception) { captureFailure = exception; }
            finally
            {
                // Only the capture worker creates audioTask and writes frames. Join it before taking ownership.
                clock.Stop();
                recording.Cancel();
                if (audioTask is not null)
                {
                    try { await audioTask.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (recording.IsCancellationRequested) { }
                    catch (Exception exception) { audioFailure = exception; }
                }
            }
            if (!cancellationToken.IsCancellationRequested && captureFailure is null)
                throw new InvalidOperationException("Screen capture stopped unexpectedly.");
            if (firstFrame || encoder is null)
                throw new InvalidOperationException("No screen frames were captured.", captureFailure);

            // Stop ends capture, not encoding. Bound the entire catch-up loop independently of individual writes.
            using var finish = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                while (nextFrameAt < clock.Elapsed)
                {
                    encoder.WriteRepeatedFrame(finish.Token);
                    nextFrameAt += frameInterval;
                }
                await encoder.FinishAsync(finish.Token, includeAudio: audioFailure is null).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (finish.IsCancellationRequested)
            {
                throw new TimeoutException("Screen recording did not finish in time.", exception);
            }
            if (!recordingStarted && File.Exists(settings.OutputPath))
            {
                recordingStarted = true;
                onRecordingStarted();
            }
            if (captureFailure is not null || audioFailure is not null)
                throw new InvalidOperationException("Screen recording stopped after saving the captured portion.",
                    captureFailure is not null && audioFailure is not null
                        ? new AggregateException(captureFailure, audioFailure)
                        : captureFailure ?? audioFailure);
        }
        finally
        {
            try
            {
                if (encoder is not null) await encoder.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                foreach (var handle in affinityApplied)
                    User32.SetWindowDisplayAffinity(handle, User32.WindowDisplayAffinity.WDA_NONE);
                if (audioPath is not null && File.Exists(audioPath)) File.Delete(audioPath);
            }
        }
    }
}
