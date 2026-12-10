using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Kitopia.Desktop.Platform.Windows.ScreenCapture;

public static partial class WindowsRecordingCapture {
    private const int AudioSampleRate = 48000;
    private const int AudioChannels = 2;

    public static Task CaptureAudioAsync(bool systemAudio, bool microphone, string wavePath,
        Stopwatch recordingClock, CancellationToken stop) =>
        Task.Run(() => CaptureAudioCoreAsync(systemAudio, microphone, wavePath, recordingClock, stop), stop);

    private static async Task CaptureAudioCoreAsync(bool systemAudio, bool microphone, string wavePath,
        Stopwatch recordingClock, CancellationToken stop) {
        ArgumentException.ThrowIfNullOrWhiteSpace(wavePath);
        ArgumentNullException.ThrowIfNull(recordingClock);
        if (!systemAudio && !microphone) return;
        stop.ThrowIfCancellationRequested();

        var directory = Path.GetDirectoryName(Path.GetFullPath(wavePath))!;
        Directory.CreateDirectory(directory);
        var captures = new List<AudioInput>();
        var tempPaths = new List<string>();
        try {
            using var enumerator = new MMDeviceEnumerator();
            if (systemAudio)
                captures.Add(CreateInput(enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia),
                    "system"));
            if (microphone)
                captures.Add(CreateInput(enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications),
                    "microphone"));

            foreach (var capture in captures) {
                capture.TempPath = Path.Combine(directory, $".{Path.GetFileName(wavePath)}.{Guid.NewGuid():N}.wav");
                tempPaths.Add(capture.TempPath);
                capture.Writer = new WaveFileWriter(capture.TempPath, capture.Capture.WaveFormat);
                capture.Capture.DataAvailable += (_, args) => {
                    try {
                        lock (capture.WriterLock) {
                            if (capture.StartOffset == null) {
                                var blockDuration = TimeSpan.FromSeconds((double)args.BytesRecorded /
                                    capture.Capture.WaveFormat.AverageBytesPerSecond);
                                capture.StartOffset = recordingClock.Elapsed - blockDuration;
                                if (capture.StartOffset < TimeSpan.Zero) capture.StartOffset = TimeSpan.Zero;
                            }
                            capture.Writer.Write(args.Buffer, 0, args.BytesRecorded);
                        }
                    }
                    catch (Exception ex) {
                        capture.Error ??= ex;
                        try { capture.Capture.StopRecording(); }
                        catch (Exception stopError) { capture.Error ??= stopError; }
                    }
                };
                capture.Capture.RecordingStopped += (_, args) => {
                    capture.Error ??= args.Exception;
                    if (!stop.IsCancellationRequested && capture.Error == null)
                        capture.Error = new IOException($"The {capture.Name} audio device stopped unexpectedly.");
                    capture.Stopped.TrySetResult();
                };
            }

            var started = new HashSet<AudioInput>();
            try {
                foreach (var capture in captures) {
                    stop.ThrowIfCancellationRequested();
                    capture.Capture.StartRecording();
                    started.Add(capture);
                }
                var allStopped = Task.WhenAll(captures.Select(capture => capture.Stopped.Task));
                await Task.WhenAny(Task.Delay(Timeout.InfiniteTimeSpan, stop), allStopped).ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
                await allStopped.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally {
                foreach (var capture in captures) {
                    if (!started.Contains(capture)) {
                        capture.Stopped.TrySetResult();
                        continue;
                    }
                    try { capture.Capture.StopRecording(); }
                    catch (Exception ex) { capture.Error ??= ex; }
                }
                await Task.WhenAll(captures.Select(capture => capture.Stopped.Task)).ConfigureAwait(false);
                foreach (var capture in captures) {
                    lock (capture.WriterLock) {
                        capture.Writer?.Dispose();
                        capture.Writer = null!;
                    }
                    if (capture.Error != null)
                        throw new IOException($"Audio capture failed for the {capture.Name} device.",
                            capture.Error);
                }
            }

            MixAudio(captures, wavePath, CancellationToken.None);
        }
        finally {
            foreach (var capture in captures) {
                capture.Writer?.Dispose();
                capture.Capture.Dispose();
                capture.Device.Dispose();
            }
            foreach (var path in tempPaths) {
                try { File.Delete(path); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static AudioInput CreateInput(MMDevice device, string name) {
        try {
            return new AudioInput(device, new WasapiCapture(device), name);
        }
        catch {
            device.Dispose();
            throw;
        }
    }

    private static void MixAudio(IReadOnlyList<AudioInput> captures, string wavePath, CancellationToken stop) {
        if (!captures.Any(capture => capture.StartOffset is not null)) return;
        var providers = new List<ISampleProvider>();
        var resamplers = new List<MediaFoundationResampler>();
        var readers = new List<WaveFileReader>();
        try {
            foreach (var capture in captures) {
                if (capture.StartOffset == null) continue;
                var reader = new WaveFileReader(capture.TempPath);
                readers.Add(reader);
                var resampler = new MediaFoundationResampler(reader,
                    new WaveFormat(AudioSampleRate, 16, AudioChannels));
                resamplers.Add(resampler);
                providers.Add(new OffsetSampleProvider(resampler.ToSampleProvider()) {
                    DelayBy = capture.StartOffset.Value
                });
            }

            var format = WaveFormat.CreateIeeeFloatWaveFormat(AudioSampleRate, AudioChannels);
            var mixer = new MixingSampleProvider(format) { ReadFully = false };
            foreach (var provider in providers) mixer.AddMixerInput(provider);
            using var writer = new WaveFileWriter(wavePath, format);
            var samples = new float[AudioSampleRate * AudioChannels / 10];
            var bytes = new byte[samples.Length * sizeof(float)];
            while (true) {
                stop.ThrowIfCancellationRequested();
                var read = mixer.Read(samples, 0, samples.Length);
                if (read == 0) break;
                Buffer.BlockCopy(samples, 0, bytes, 0, read * sizeof(float));
                writer.Write(bytes, 0, read * sizeof(float));
            }
        }
        finally {
            foreach (var resampler in resamplers) resampler.Dispose();
            foreach (var reader in readers) reader.Dispose();
        }
    }

    private sealed class AudioInput(MMDevice device, WasapiCapture capture, string name) {
        public MMDevice Device { get; } = device;
        public WasapiCapture Capture { get; } = capture;
        public string Name { get; } = name;
        public string TempPath { get; set; } = string.Empty;
        public WaveFileWriter Writer { get; set; } = null!;
        public object WriterLock { get; } = new();
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan? StartOffset { get; set; }
        public Exception? Error { get; set; }
    }
}
