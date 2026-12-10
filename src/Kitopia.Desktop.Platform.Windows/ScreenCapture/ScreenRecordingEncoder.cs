using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Kitopia.Desktop.Features.Services.Interfaces;
using OpenCvSharp;
using PluginCore.Media;

namespace Kitopia.Desktop.Platform.Windows.ScreenCapture;

internal sealed class ScreenRecordingEncoder : IAsyncDisposable
{
    private readonly Ffmpeg _ffmpeg;
    private readonly string _codec;
    private readonly ProcessStartInfo _cpuStartInfo;
    private readonly string _outputPath;
    private readonly string _partialPath;
    private readonly string _nvencRawPath;
    private readonly string _ffmpegPath;
    private readonly string _container;
    private readonly string? _audioPath;
    private readonly int _fps;
    private readonly int _videoBitrateMbps;
    private Process? _process;
    private Stream? _videoInput;
    private Task<string>? _errorOutput;
    private Task? _progressOutput;
    private readonly TaskCompletionSource _firstFrameEncoded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ScreenRecordingNvencEncoder? _nvenc;
    private Mat? _lastFrame;
    private bool _nvencUsed;
    private bool _nvencUnavailable;
    internal string? NvencFailure { get; private set; }
    private bool _finished;

    public int Width { get; }
    public int Height { get; }
    internal bool UsedNvenc => _nvencUsed;
    internal bool HasEncodedFrame => _nvenc?.HasEncodedFrame ?? _firstFrameEncoded.Task.IsCompletedSuccessfully;

    public ScreenRecordingEncoder(Ffmpeg ffmpeg, string outputPath, string codec, string container,
        int fps, int videoBitrateMbps, int width, int height, string? audioPath)
    {
        ArgumentNullException.ThrowIfNull(ffmpeg);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(codec);
        if (fps is < ScreenRecordingSettings.MinFramesPerSecond or > ScreenRecordingSettings.MaxFramesPerSecond)
            throw new ArgumentOutOfRangeException(nameof(fps));
        if (videoBitrateMbps is < ScreenRecordingSettings.MinVideoBitrateMbps or > ScreenRecordingSettings.MaxVideoBitrateMbps)
            throw new ArgumentOutOfRangeException(nameof(videoBitrateMbps));
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (audioPath is not null && container is "gif") throw new ArgumentException("GIF cannot contain audio.", nameof(audioPath));
        _ffmpeg = ffmpeg;
        _codec = codec;
        _ffmpegPath = Path.Combine(ffmpeg.ToolDirectory, "ffmpeg.exe");
        if (!File.Exists(_ffmpegPath)) throw new FileNotFoundException("FFmpeg is not installed.", _ffmpegPath);
        _outputPath = Path.GetFullPath(outputPath);
        _partialPath = Path.Combine(Path.GetDirectoryName(_outputPath)!, $".{Path.GetFileNameWithoutExtension(_outputPath)}.{Guid.NewGuid():N}.partial.{container}");
        _nvencRawPath = _partialPath + "." + (codec switch
        {
            "libopenh264" => "h264",
            "libkvazaar" => "hevc",
            "libsvtav1" => "obu",
            _ => "raw"
        });
        _container = container;
        _audioPath = audioPath;
        _fps = fps;
        _videoBitrateMbps = videoBitrateMbps;
        Width = (width + 1) & ~1;
        Height = (height + 1) & ~1;

        Directory.CreateDirectory(Path.GetDirectoryName(_outputPath)!);
        _cpuStartInfo = new ProcessStartInfo(_ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        Add(_cpuStartInfo, "-hide_banner", "-nostats", "-loglevel", "error", "-stats_period", "0.05",
            "-progress", "pipe:1", "-f", "rawvideo", "-pixel_format", "bgra",
            "-video_size", $"{Width}x{Height}", "-framerate", fps.ToString(CultureInfo.InvariantCulture),
            "-i", "pipe:0", "-fps_mode:v", "cfr", "-r",
            fps.ToString(CultureInfo.InvariantCulture), "-an", "-c:v", codec);
        AddCodecOptions(_cpuStartInfo, codec, videoBitrateMbps, fps);
        if (container == "mp4") Add(_cpuStartInfo, "-movflags", "+faststart");
        Add(_cpuStartInfo, "-f", container, _partialPath);
    }

    public void WriteFrame(D3D11ColorConverter converter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(converter);
        cancellationToken.ThrowIfCancellationRequested();
        if (_finished) throw new InvalidOperationException("The video encoder is already finished.");
        if (_nvenc is null && !_nvencUnavailable && _container != "gif" && IsNvencCodec(_codec))
        {
            try
            {
                _nvenc = new ScreenRecordingNvencEncoder(_ffmpeg, converter, _codec, _nvencRawPath,
                    _fps, _videoBitrateMbps, Width, Height);
                _nvencUsed = true;
            }
            catch (Exception ex)
            {
                _nvencUnavailable = true;
                NvencFailure = ex.ToString();
                Debug.WriteLine($"NVENC unavailable; using the CPU FFmpeg path: {ex.Message}");
                if (File.Exists(_nvencRawPath)) File.Delete(_nvencRawPath);
            }
        }

        if (_nvenc is not null)
        {
            _nvenc.WriteFrame(converter);
            return;
        }

        using var frame = converter.Convert();
        WriteFrame(frame, cancellationToken);
    }

    public void WriteFrame(Mat frame, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frame);
        cancellationToken.ThrowIfCancellationRequested();
        if (_finished) throw new InvalidOperationException("The video encoder is already finished.");
        EnsureCpuEncoder();
        using var resized = new Mat();
        var source = frame;
        if (frame.Width != Width || frame.Height != Height)
        {
            if (frame.Width <= Width && frame.Height <= Height &&
                Width - frame.Width <= 1 && Height - frame.Height <= 1)
            {
                Cv2.CopyMakeBorder(frame, resized, 0, Height - frame.Height, 0, Width - frame.Width,
                    BorderTypes.Replicate);
            }
            else
            {
                Cv2.Resize(frame, resized, new OpenCvSharp.Size(Width, Height), 0, 0, InterpolationFlags.Area);
            }
            source = resized;
        }
        _lastFrame ??= new Mat();
        source.CopyTo(_lastFrame);
        WriteRawFrame(_lastFrame, cancellationToken);
    }

    public void WriteRepeatedFrame(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_nvenc is not null)
        {
            _nvenc.WriteRepeatedFrame();
            return;
        }
        if (_lastFrame is { } frame) WriteRawFrame(frame, cancellationToken);
    }

    public void WriteFinalFrame(CancellationToken cancellationToken)
    {
        if (_nvenc is not null)
        {
            _nvenc.WriteFinalFrame();
            return;
        }
        if (_lastFrame is { } frame) WriteRawFrame(frame, cancellationToken);
    }

    private void EnsureCpuEncoder()
    {
        if (_process is not null) return;
        _process = Process.Start(_cpuStartInfo) ?? throw new InvalidOperationException("Unable to start FFmpeg.");
        _videoInput = _process.StandardInput.BaseStream;
        _errorOutput = ReadErrorsAsync(_process.StandardError);
        _progressOutput = ReadProgressAsync(_process.StandardOutput);
    }

    private static bool IsNvencCodec(string codec) => codec is "libopenh264" or "libkvazaar" or "libsvtav1";

    private unsafe void WriteRawFrame(Mat source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureCpuEncoder();
        if (_process!.HasExited) throw new InvalidOperationException("The video encoder stopped unexpectedly.");
        if (!source.IsContinuous()) throw new InvalidDataException("The captured frame is not contiguous.");
        var length = checked((int)(source.Total() * source.ElemSize()));
        _videoInput!.Write(new ReadOnlySpan<byte>((void*)source.DataPointer, length));
    }

    public async Task FinishAsync(CancellationToken cancellationToken, bool includeAudio = true)
    {
        if (_finished) return;
        _finished = true;
        if (_nvenc is not null)
        {
            _nvenc.Finish();
            if (!_nvenc.HasEncodedFrame) throw new InvalidDataException("NVENC produced no video frames.");
            _nvenc.Dispose();
            _nvenc = null;
            await RemuxNvencAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (_process is null) throw new InvalidDataException("No video frames were encoded.");
            _videoInput!.Dispose();
            await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var errors = await _errorOutput!.ConfigureAwait(false);
            await _progressOutput!.ConfigureAwait(false);
            _firstFrameEncoded.Task.GetAwaiter().GetResult();
            if (_process.ExitCode != 0) throw new InvalidDataException($"FFmpeg video encoding failed ({_process.ExitCode}): {errors}");
        }

        if (!File.Exists(_partialPath) || new FileInfo(_partialPath).Length == 0)
            throw new InvalidDataException("FFmpeg produced no video output.");

        if (includeAudio && _audioPath is not null && _container is not "gif" && File.Exists(_audioPath) && new FileInfo(_audioPath).Length > 44)
            await MuxAudioAsync(cancellationToken).ConfigureAwait(false);
        else
            File.Move(_partialPath, _outputPath, overwrite: true);
    }

    private async Task RemuxNvencAsync(CancellationToken cancellationToken)
    {
        var demuxer = Path.GetExtension(_nvencRawPath) switch
        {
            ".h264" => "h264",
            ".hevc" => "hevc",
            ".obu" => "obu",
            _ => throw new InvalidDataException("Unknown NVENC bitstream format.")
        };
        var start = new ProcessStartInfo(_ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        Add(start, "-hide_banner", "-nostats", "-loglevel", "error", "-r",
            _fps.ToString(CultureInfo.InvariantCulture), "-f", demuxer, "-i", _nvencRawPath,
            "-fps_mode:v", "cfr", "-r", (_container == "gif" ? 15 : _fps).ToString(CultureInfo.InvariantCulture),
            "-an", "-c:v", "copy");
        if (_container == "mp4") Add(start, "-movflags", "+faststart");
        Add(start, "-f", _container, _partialPath);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start FFmpeg NVENC remuxing.");
        using var registration = cancellationToken.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        var errorsTask = ReadErrorsAsync(process.StandardError);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var errors = await errorsTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidDataException($"FFmpeg NVENC remux failed ({process.ExitCode}): {errors}");
        File.Delete(_nvencRawPath);
    }

    private async Task MuxAudioAsync(CancellationToken cancellationToken)
    {
        var muxedPath = _partialPath + ".muxed." + _container;
        try
        {
            var start = new ProcessStartInfo(_ffmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            Add(start, "-hide_banner", "-nostats", "-loglevel", "error", "-i", _partialPath, "-i", _audioPath!,
                "-map", "0:v:0", "-map", "1:a:0", "-c:v", "copy", "-c:a", _container == "webm" ? "libopus" : "aac",
                "-shortest");
            if (_container == "mp4") Add(start, "-movflags", "+faststart");
            Add(start, "-f", _container, muxedPath);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start FFmpeg audio muxing.");
            using var registration = cancellationToken.Register(() =>
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            });
            var errorsTask = ReadErrorsAsync(process.StandardError);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var errors = await errorsTask.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidDataException($"FFmpeg audio muxing failed ({process.ExitCode}): {errors}");
            File.Move(muxedPath, _outputPath, overwrite: true);
            File.Delete(_partialPath);
        }
        finally
        {
            if (File.Exists(muxedPath)) File.Delete(muxedPath);
        }
    }

    private static void AddCodecOptions(ProcessStartInfo start, string codec, int videoBitrateMbps, int fps)
    {
        var bitrate = ((long)videoBitrateMbps * 1_000_000).ToString(CultureInfo.InvariantCulture);
        var maxRate = ((long)videoBitrateMbps * 1_500_000).ToString(CultureInfo.InvariantCulture);
        var buffer = ((long)videoBitrateMbps * 2_000_000).ToString(CultureInfo.InvariantCulture);
        switch (codec)
        {
            case "libopenh264": Add(start, "-b:v", bitrate, "-maxrate", maxRate, "-bufsize", buffer, "-pix_fmt", "yuv420p"); break;
            case "libkvazaar": Add(start, "-preset", "ultrafast", "-threads", Math.Min(Environment.ProcessorCount, 8).ToString(CultureInfo.InvariantCulture), "-b:v", bitrate, "-pix_fmt", "yuv420p"); break;
            case "libvpx-vp9": Add(start, "-deadline", "realtime", "-cpu-used", "6", "-row-mt", "1", "-threads", Math.Min(Environment.ProcessorCount, 8).ToString(CultureInfo.InvariantCulture), "-b:v", bitrate); break;
            case "libsvtav1": Add(start, "-preset", "10", "-b:v", bitrate, "-threads", Math.Min(Environment.ProcessorCount, 8).ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p"); break;
            case "gif": Add(start, "-vf", $"fps={fps},split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse", "-loop", "0"); break;
            default: throw new NotSupportedException($"Unsupported recording encoder: {codec}");
        }
    }

    private static void Add(ProcessStartInfo start, params string[] arguments)
    {
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
    }

    private async Task ReadProgressAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith("frame=", StringComparison.Ordinal) &&
                int.TryParse(line.AsSpan("frame=".Length).Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var frames) && frames > 0)
                _firstFrameEncoded.TrySetResult();
        }
        if (!_firstFrameEncoded.Task.IsCompleted)
            _firstFrameEncoded.TrySetException(new InvalidDataException("FFmpeg exited before encoding a frame."));
    }

    private static async Task<string> ReadErrorsAsync(StreamReader reader)
    {
        var lines = new Queue<string>();
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (lines.Count == 32) lines.Dequeue();
            lines.Enqueue(line);
        }
        return string.Join(Environment.NewLine, lines);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_finished && _process is { HasExited: false })
        {
            try { _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
        _nvenc?.Dispose();
        _process?.Dispose();
        _lastFrame?.Dispose();
        if (File.Exists(_partialPath)) File.Delete(_partialPath);
        if (File.Exists(_nvencRawPath)) File.Delete(_nvencRawPath);
        await Task.CompletedTask;
    }
}
