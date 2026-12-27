using System;
using System.ComponentModel.DataAnnotations;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KitopiaEx.ImageCompression;
using KitopiaEx.VideoCompression;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;
using PluginCore.Media;

namespace KitopiaEx.CustomScenarioMethods;

public enum AudioFormat { M4A, MP3, WAV, FLAC, Opus }

[ScenarioMethodCategory("lang.kitopiaex.ffmpeg.category")]
[RequiresPlugin("kitopiaffmpeg")]
public sealed class FfmpegNodes
{
    internal const string Input = "inputPath=lang.kitopiaex.ffmpeg.input";
    internal const string DirectoryLabel = "outputDirectory=lang.kitopiaex.ffmpeg.directory";
    internal const string Output = "return=lang.kitopiaex.ffmpeg.output";
    internal const string Start = "startSeconds=lang.kitopiaex.ffmpeg.start";
    internal const string Duration = "durationSeconds=lang.kitopiaex.ffmpeg.duration";
    private const string Quality = "quality=lang.kitopiaex.ffmpeg.quality";
    private const string Codec = "codec=lang.kitopiaex.video_compression.codec";
    internal const string Format = "format=lang.kitopiaex.compression.format";
    private const string MaxDimension = "maxDimension=lang.kitopiaex.compression.max_dimension";
    private const string Scale = "resizePercent=lang.kitopiaex.ffmpeg.scale";
    private const string Lossless = "lossless=lang.kitopiaex.compression.lossless";
    private const string OutputName = "outputNameFormat=lang.kitopiaex.compression.output_name_format";
    private const string Target = "targetPercent=lang.kitopiaex.ffmpeg.target";
    private const string Paths = "paths=lang.kitopiaex.utility.paths";
    private const string Outputs = "return=lang.kitopiaex.ffmpeg.outputs";
    internal const string Gain = "volumePercent=lang.kitopiaex.ffmpeg.volume";
    internal const string AudioRate = "bitrateKbps=lang.kitopiaex.ffmpeg.audio_rate";
    internal const string VideoRate = "bitrateKbps=lang.kitopiaex.ffmpeg.video_rate";
    internal const string EvenSize = "pad=ceil(iw/2)*2:ceil(ih/2)*2";
    internal const string NormalizeAudio = "loudnorm=I=-16:TP=-1.5:LRA=11,aresample=48000";

    [ScenarioMethod("lang.kitopiaex.ffmpeg.convert_video", Input, Format, Codec, Quality,
        "hdrToSdr=lang.kitopiaex.video_compression.hdr_to_sdr", DirectoryLabel, Output, Id = "ffmpeg.convert_video")]
    public Task<string> ConvertVideo([SelfInput, Required] string inputPath = "",
        [SelfInput] VideoCompressionFormat format = VideoCompressionFormat.MP4,
        [SelfInput] VideoCompressionCodec codec = VideoCompressionCodec.H264, [SelfInput] int quality = 80,
        [SelfInput] bool hdrToSdr = true, [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        ProcessVideo(inputPath, new VideoCompressionOptions
        {
            Mode = VideoCompressionMode.Conversion, Format = format, Codec = codec, Quality = quality,
            ConvertHdrToSdr = hdrToSdr
        }, outputDirectory, ct);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.compress_video", Input, Quality, Format, Codec,
        Target, MaxDimension, "keepAudio=lang.kitopiaex.video_compression.keep_audio",
        DirectoryLabel, Output, Id = "ffmpeg.compress_video")]
    public Task<string> CompressVideo([SelfInput, Required] string inputPath = "", [SelfInput] int quality = 75,
        [SelfInput] VideoCompressionFormat format = VideoCompressionFormat.MP4,
        [SelfInput] VideoCompressionCodec codec = VideoCompressionCodec.H264, [SelfInput] int targetPercent = 0,
        [SelfInput] int maxDimension = 0, [SelfInput] bool keepAudio = true,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        ProcessVideo(inputPath, new VideoCompressionOptions
        {
            Mode = targetPercent == 0 ? VideoCompressionMode.Quality : VideoCompressionMode.TargetSize,
            TargetPercent = targetPercent == 0 ? 100 : targetPercent, Quality = quality, Format = format,
            Codec = codec, MaxDimension = maxDimension, KeepAudio = keepAudio
        }, outputDirectory, ct);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.resize_video", Input, Scale,
        MaxDimension, Quality, DirectoryLabel, Output, Id = "ffmpeg.resize_video")]
    public Task<string> ResizeVideo([SelfInput, Required] string inputPath = "", [SelfInput] int resizePercent = 50,
        [SelfInput] int maxDimension = 0, [SelfInput] int quality = 80,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        ProcessVideo(inputPath, new VideoCompressionOptions
        {
            ResizePercent = resizePercent, MaxDimension = maxDimension, Quality = quality
        }, outputDirectory, ct);

    [Category("lang.kitopiaex.image")]
    [ScenarioMethod("lang.kitopiaex.ffmpeg.compress_picture", "image=lang.kitopiaex.image_data", Format, Quality,
        Scale, MaxDimension, Lossless, Target, "outputDirectory=lang.kitopiaex.ffmpeg.picture_directory", OutputName, Output,
        Id = "ffmpeg.compress_picture")]
    public async Task<string> CompressPicture(ScreenCaptureResult image,
        [SelfInput] ImageCompressionFormat format = ImageCompressionFormat.WebP, [SelfInput] int quality = 80,
        [SelfInput] int resizePercent = 100, [SelfInput] int maxDimension = 0, [SelfInput] bool lossless = false,
        [SelfInput] int targetPercent = 0, [SelfInput] string outputDirectory = "",
        [SelfInput] string outputNameFormat = ImageCompressionOptions.DefaultNameFormat, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (image.Source is null || image.Source.IsDisposed || image.Source.Empty())
            throw new ArgumentException(Lang.Get("lang.kitopiaex.no_image_data"), nameof(image));
        if (KitopiaEx.Ffmpeg is not { HasRequiredFiles: true })
            throw new InvalidOperationException(Lang.Get("lang.kitopiaex.compression.ffmpeg_missing"));
        var directory = LocalPath(string.IsNullOrWhiteSpace(outputDirectory)
            ? ScreenCaptureExs.SaveImageToFile.DefaultDirectory : outputDirectory);
        // The shared FFmpeg encoder reads a file. Keep the lossless input out of the published output folder.
        var source = Path.Combine(Path.GetTempPath(), $"Kitopia{Guid.NewGuid():N}.png");
        var file = new FileStream(source, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
        try
        {
            await using (file)
            {
                if (!Cv2.ImEncode(".png", image.Source, out var bytes))
                    throw new InvalidDataException(Lang.Get("lang.kitopiaex.no_image_data"));
                await file.WriteAsync(bytes, ct).ConfigureAwait(false);
            }
            return await CompressImage(source, format, quality, resizePercent, maxDimension, lossless,
                targetPercent, directory, outputNameFormat, ct).ConfigureAwait(false);
        }
        finally { File.Delete(source); }
    }

    [ScenarioMethod("lang.kitopiaex.ffmpeg.compress_image", Input, Format, Quality, Scale, MaxDimension, Lossless,
        Target, DirectoryLabel, OutputName, Output, Id = "ffmpeg.compress_image")]
    public Task<string> CompressImage([SelfInput, Required] string inputPath = "",
        [SelfInput] ImageCompressionFormat format = ImageCompressionFormat.WebP, [SelfInput] int quality = 80,
        [SelfInput] int resizePercent = 100, [SelfInput] int maxDimension = 0, [SelfInput] bool lossless = false,
        [SelfInput] int targetPercent = 0, [SelfInput] string outputDirectory = "",
        [SelfInput] string outputNameFormat = ImageCompressionOptions.DefaultNameFormat, CancellationToken ct = default) =>
        ProcessImage(inputPath, format, quality, resizePercent, maxDimension, lossless, targetPercent,
            outputDirectory, outputNameFormat, 1, ct);

    private static async Task<string> ProcessImage(string inputPath, ImageCompressionFormat format, int quality,
        int resizePercent, int maxDimension, bool lossless, int targetPercent, string outputDirectory,
        string outputNameFormat, int index, CancellationToken ct)
    {
        var (source, directory, ffmpeg) = Prepare(inputPath, outputDirectory, ct);
        using var file = File.OpenRead(source);
        await Probe(ffmpeg, source, ct).ConfigureAwait(false);
        var result = await new ImageCompressor(ffmpeg).CompressAsync(source, new ImageCompressionOptions
        {
            Mode = targetPercent == 0 ? ImageCompressionMode.Quality : ImageCompressionMode.TargetSize,
            TargetPercent = targetPercent == 0 ? 100 : targetPercent, Quality = quality, Format = format,
            ResizePercent = resizePercent, MaxDimension = maxDimension, Lossless = lossless,
            OutputDirectory = directory, OutputNameFormat = outputNameFormat, Index = index, SkipLarger = false
        }, ct).ConfigureAwait(false);
        return result.OutputPath!;
    }

    [ScenarioMethod("lang.kitopiaex.ffmpeg.compress_images", Paths, Format, Quality, Scale, MaxDimension, Lossless,
        Target, DirectoryLabel, OutputName, Outputs, Id = "ffmpeg.compress_images")]
    public Task<IReadOnlyList<string>> CompressImages(IReadOnlyList<string> paths,
        [SelfInput] ImageCompressionFormat format = ImageCompressionFormat.WebP, [SelfInput] int quality = 80,
        [SelfInput] int resizePercent = 100, [SelfInput] int maxDimension = 0, [SelfInput] bool lossless = false,
        [SelfInput] int targetPercent = 0, [SelfInput] string outputDirectory = "",
        [SelfInput] string outputNameFormat = ImageCompressionOptions.DefaultNameFormat, CancellationToken ct = default) =>
        CompressFiles(paths, (path, index) => ProcessImage(path, format, quality, resizePercent, maxDimension, lossless,
            targetPercent, outputDirectory, outputNameFormat, index, ct), ct);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.compress_videos", Paths, Quality, Format, Codec, Target, MaxDimension,
        "keepAudio=lang.kitopiaex.video_compression.keep_audio", DirectoryLabel, Outputs, Id = "ffmpeg.compress_videos")]
    public Task<IReadOnlyList<string>> CompressVideos(IReadOnlyList<string> paths, [SelfInput] int quality = 75,
        [SelfInput] VideoCompressionFormat format = VideoCompressionFormat.MP4,
        [SelfInput] VideoCompressionCodec codec = VideoCompressionCodec.H264, [SelfInput] int targetPercent = 0,
        [SelfInput] int maxDimension = 0, [SelfInput] bool keepAudio = true,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        CompressFiles(paths, (path, _) => CompressVideo(path, quality, format, codec, targetPercent, maxDimension,
            keepAudio, outputDirectory, ct), ct);

    private static async Task<IReadOnlyList<string>> CompressFiles(IReadOnlyList<string> paths,
        Func<string, int, Task<string>> compress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (paths.Count == 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.utility.files_required"), nameof(paths));
        var results = new string[paths.Count];
        for (var i = 0; i < results.Length; i++)
            results[i] = await compress(paths[i], i + 1).ConfigureAwait(false);
        return results;
    }

    [ScenarioMethod("lang.kitopiaex.ffmpeg.trim_video", Input, Start, Duration, VideoRate, DirectoryLabel, Output,
        Id = "ffmpeg.trim_video")]
    public Task<string> TrimVideo([SelfInput, Required] string inputPath = "", [SelfInput] double startSeconds = 0,
        [SelfInput] double durationSeconds = 10, [SelfInput] int bitrateKbps = 4000,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "clip", ".mp4", ["-map", "0:V:0", "-map", "0:a:0?",
            "-vf", EvenSize, .. H264(bitrateKbps)], ct,
            startSeconds: startSeconds, durationSeconds: durationSeconds);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.trim_audio", Input, Start, Duration, Format, AudioRate,
        DirectoryLabel, Output, Id = "ffmpeg.trim_audio")]
    public Task<string> TrimAudio([SelfInput, Required] string inputPath = "", [SelfInput] double startSeconds = 0,
        [SelfInput] double durationSeconds = 10, [SelfInput] AudioFormat format = AudioFormat.M4A,
        [SelfInput] int bitrateKbps = 192, [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "clip", AudioExtension(format),
            ["-map", "0:a:0", .. AudioEncoder(format, bitrateKbps)], ct,
            startSeconds: startSeconds, durationSeconds: durationSeconds);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.convert_audio", Input, Format, AudioRate, Gain,
        "normalize=lang.kitopiaex.ffmpeg.normalize", DirectoryLabel, Output, Id = "ffmpeg.convert_audio")]
    public Task<string> ConvertAudio([SelfInput, Required] string inputPath = "", [SelfInput] AudioFormat format = AudioFormat.M4A,
        [SelfInput] int bitrateKbps = 192, [SelfInput] int volumePercent = 100, [SelfInput] bool normalize = false,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "audio", AudioExtension(format), ["-map", "0:a:0", "-af",
            (normalize ? NormalizeAudio + "," : "") + Volume(volumePercent),
            .. AudioEncoder(format, bitrateKbps)], ct);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.extract_audio", Input, "track=lang.kitopiaex.ffmpeg.track",
        DirectoryLabel, Output, Id = "ffmpeg.extract_audio")]
    public Task<string> ExtractAudio([SelfInput, Required] string inputPath = "", [SelfInput] int track = 1,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "track", ".mka", ["-map", $"0:a:{Range(track, 1, 256) - 1}",
            "-c:a", "copy"], ct);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.remove_audio", Input, DirectoryLabel, Output, Id = "ffmpeg.remove_audio")]
    public Task<string> RemoveAudio([SelfInput, Required] string inputPath = "", [SelfInput] string outputDirectory = "",
        CancellationToken ct = default) => Export(inputPath, outputDirectory, "silent", ".mkv",
        ["-map", "0:V:0", "-c:v", "copy", "-an"], ct);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.mix_audio", Input, "secondPath=lang.kitopiaex.ffmpeg.second_audio",
        Gain, "secondVolumePercent=lang.kitopiaex.ffmpeg.second_volume", AudioRate, DirectoryLabel, Output,
        Id = "ffmpeg.mix_audio")]
    public Task<string> MixAudio([SelfInput, Required] string inputPath = "", [SelfInput, Required] string secondPath = "",
        [SelfInput] int volumePercent = 100, [SelfInput] int secondVolumePercent = 30,
        [SelfInput] int bitrateKbps = 192, [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "mix", ".m4a", ["-filter_complex",
            $"[0:a:0]{Volume(volumePercent)}[a];[1:a:0]{Volume(secondVolumePercent)}[b];" +
            "[a][b]amix=inputs=2:duration=first:normalize=0,alimiter=limit=0.95[mix]",
            "-map", "[mix]", .. AudioEncoder(AudioFormat.M4A, bitrateKbps)], ct, secondPath);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.replace_audio", Input, "secondPath=lang.kitopiaex.ffmpeg.second_audio",
        AudioRate, DirectoryLabel, Output, Id = "ffmpeg.replace_audio")]
    public Task<string> ReplaceAudio([SelfInput, Required] string inputPath = "", [SelfInput, Required] string secondPath = "",
        [SelfInput] int bitrateKbps = 192, [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "dubbed", ".mkv", ["-map", "0:V:0", "-map", "1:a:0", "-c:v", "copy",
            "-af", "apad", "-shortest", .. AudioEncoder(AudioFormat.M4A, bitrateKbps)], ct, secondPath);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.frame", Input, Start, DirectoryLabel, Output, Id = "ffmpeg.frame")]
    public Task<string> ExtractFrame([SelfInput, Required] string inputPath = "", [SelfInput] double startSeconds = 0,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "frame", ".png", ["-map", "0:V:0", "-frames:v", "1", "-c:v", "png",
            "-f", "image2", "-update", "1"], ct, startSeconds: startSeconds);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.gif", Input, Start, Duration, "width=lang.kitopiaex.ffmpeg.gif_width",
        "fps=lang.kitopiaex.ffmpeg.fps", DirectoryLabel, Output, Id = "ffmpeg.gif")]
    public Task<string> CreateGif([SelfInput, Required] string inputPath = "", [SelfInput] double startSeconds = 0,
        [SelfInput] double durationSeconds = 3, [SelfInput] int width = 480, [SelfInput] int fps = 12,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "animation", ".gif", ["-map", "0:V:0", "-vf",
            $"fps={Range(fps, 1, 60)},scale={Range(width, 16, 1920)}:-1:flags=lanczos,split[a][b];" +
            "[a]palettegen=stats_mode=single[p];[b][p]paletteuse=new=1", "-loop", "0"], ct,
            startSeconds: startSeconds, durationSeconds: durationSeconds);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.filter_video", Input, "brightness=lang.kitopiaex.ffmpeg.brightness",
        "contrast=lang.kitopiaex.ffmpeg.contrast", "saturation=lang.kitopiaex.ffmpeg.saturation",
        "mirror=lang.kitopiaex.ffmpeg.mirror", VideoRate, DirectoryLabel, Output, Id = "ffmpeg.filter_video")]
    public Task<string> FilterVideo([SelfInput, Required] string inputPath = "", [SelfInput] int brightness = 0,
        [SelfInput] int contrast = 100, [SelfInput] int saturation = 100, [SelfInput] bool mirror = false,
        [SelfInput] int bitrateKbps = 4000, [SelfInput] string outputDirectory = "", CancellationToken ct = default)
    {
        var filter = ColorFilter(brightness, contrast, saturation);
        if (mirror) filter += ",hflip";
        return Export(inputPath, outputDirectory, "filtered", ".mp4", ["-map", "0:V:0", "-map", "0:a:0?",
            "-vf", filter + "," + EvenSize, .. H264(bitrateKbps)], ct);
    }

    [ScenarioMethod("lang.kitopiaex.ffmpeg.merge_video", Input, "secondPath=lang.kitopiaex.ffmpeg.second_video",
        "width=lang.kitopiaex.ffmpeg.width", "height=lang.kitopiaex.ffmpeg.height",
        "keepAudio=lang.kitopiaex.ffmpeg.merge_audio", VideoRate, DirectoryLabel, Output, Id = "ffmpeg.merge_video")]
    public Task<string> MergeVideo([SelfInput, Required] string inputPath = "", [SelfInput, Required] string secondPath = "",
        [SelfInput] int width = 1280, [SelfInput] int height = 720, [SelfInput] bool keepAudio = true,
        [SelfInput] int bitrateKbps = 4000, [SelfInput] string outputDirectory = "", CancellationToken ct = default)
    {
        if (Range(width, 16, 4096) % 2 != 0 || Range(height, 16, 4096) % 2 != 0)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.ffmpeg.even"));
        var scale = $"scale={width}:{height}:force_original_aspect_ratio=decrease:force_divisible_by=2:reset_sar=1," +
            $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,fps=30,setpts=PTS-STARTPTS";
        var filter = $"[0:V:0]{scale}[v0];[1:V:0]{scale}[v1];";
        filter += keepAudio
            ? "[0:a:0]asetpts=PTS-STARTPTS[a0];[1:a:0]asetpts=PTS-STARTPTS[a1];[v0][a0][v1][a1]concat=n=2:v=1:a=1[v][a]"
            : "[v0][v1]concat=n=2:v=1:a=0[v]";
        List<string> args = ["-filter_complex", filter, "-map", "[v]"];
        if (keepAudio) args.AddRange(["-map", "[a]"]);
        args.AddRange(H264(bitrateKbps));
        return Export(inputPath, outputDirectory, "merged", ".mp4", args, ct, secondPath);
    }

    [ScenarioMethod("lang.kitopiaex.ffmpeg.add_subtitles", Input, "subtitlePath=lang.kitopiaex.ffmpeg.subtitle",
        DirectoryLabel, Output, Id = "ffmpeg.add_subtitles")]
    public Task<string> AddSubtitles([SelfInput, Required] string inputPath = "", [SelfInput, Required] string subtitlePath = "",
        [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "subtitled", ".mkv", ["-map", "0:V:0", "-map", "0:a?", "-map", "1:s:0",
            "-c", "copy", "-c:s", "srt"], ct, subtitlePath);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.extract_subtitles", Input, "track=lang.kitopiaex.ffmpeg.track",
        DirectoryLabel, Output, Id = "ffmpeg.extract_subtitles")]
    public Task<string> ExtractSubtitles([SelfInput, Required] string inputPath = "", [SelfInput] int track = 1,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "subtitles", ".srt", ["-map", $"0:s:{Range(track, 1, 256) - 1}",
            "-c:s", "srt"], ct);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.metadata", Input, "return=lang.kitopiaex.ffmpeg.json", Id = "ffmpeg.metadata")]
    public Task<string> ReadMetadata([SelfInput, Required] string inputPath = "", CancellationToken ct = default)
    {
        var (source, _, ffmpeg) = Prepare(inputPath, "", ct);
        return Probe(ffmpeg, source, ct);
    }

    [ScenarioMethod("lang.kitopiaex.ffmpeg.read_duration", Input, "return=lang.kitopiaex.ffmpeg.duration",
        Id = "ffmpeg.read_duration")]
    public async Task<double> ReadDuration([SelfInput, Required] string inputPath = "", CancellationToken ct = default)
    {
        using var json = JsonDocument.Parse(await ReadMetadata(inputPath, ct).ConfigureAwait(false));
        if (json.RootElement.GetProperty("format").TryGetProperty("duration", out var value) &&
            double.TryParse(value.GetString(), CultureInfo.InvariantCulture, out var duration) &&
            double.IsFinite(duration) && duration >= 0) return duration;
        throw new InvalidDataException(Lang.Get("lang.kitopiaex.ffmpeg.no_duration"));
    }

    private static async Task<string> ProcessVideo(string inputPath, VideoCompressionOptions options,
        string outputDirectory, CancellationToken ct)
    {
        var (source, directory, ffmpeg) = Prepare(inputPath, outputDirectory, ct);
        // The shared compressor auto-detects its input. Validate the demuxer and keep the file read-only until done.
        using var file = File.OpenRead(source);
        await Probe(ffmpeg, source, ct).ConfigureAwait(false);
        var result = await new VideoCompressor(ffmpeg.ToolDirectory).CompressAsync(source,
            options with { OutputDirectory = directory, SkipLarger = false }, cancellationToken: ct).ConfigureAwait(false);
        return result.OutputPath!;
    }

    internal static string AudioExtension(AudioFormat format) => Enum.IsDefined(format)
        ? "." + format.ToString().ToLowerInvariant() : throw new ArgumentOutOfRangeException(nameof(format));

    internal static string[] AudioEncoder(AudioFormat format, int bitrateKbps)
    {
        var rate = Range(bitrateKbps, 32, 320) + "k";
        return format switch
        {
            AudioFormat.M4A => ["-c:a", "aac", "-b:a", rate],
            AudioFormat.MP3 => ["-c:a", "libmp3lame", "-b:a", rate],
            AudioFormat.WAV => ["-c:a", "pcm_s16le"],
            AudioFormat.FLAC => ["-c:a", "flac"],
            AudioFormat.Opus => ["-c:a", "libopus", "-b:a", rate],
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
    }

    internal static string[] H264(int bitrateKbps, int audioKbps = 192) => ["-c:v", "libopenh264", "-pix_fmt", "yuv420p",
        "-rc_mode", "bitrate", "-b:v", Range(bitrateKbps, 64, 100000) + "k", .. AudioEncoder(AudioFormat.M4A, audioKbps),
        "-movflags", "+faststart"];

    // The LGPL bundle has lutyuv and hue, but not the GPL-only eq filter.
    internal static string ColorFilter(int brightness, int contrast, int saturation) =>
        FormattableString.Invariant($"format=yuv420p,lutyuv=y=(val-128)*{Range(contrast, 0, 300)}/100+128+({Range(brightness, -100, 100)})*219/100,hue=s={Range(saturation, 0, 300) / 100d}");

    internal static string Volume(int percent) => FormattableString.Invariant($"volume={Range(percent, 0, 400) / 100d}");

    internal static int Range(int value, int minimum, int maximum,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? name = null)
    {
        if (value < minimum || value > maximum)
            throw new ArgumentOutOfRangeException(name, value, Lang.Format("lang.kitopiaex.ffmpeg.range", minimum, maximum));
        return value;
    }

    internal static (string Source, string Directory, Ffmpeg Tools) Prepare(string inputPath, string outputDirectory,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var source = LocalPath(inputPath);
        var directory = string.IsNullOrWhiteSpace(outputDirectory) ? Path.GetDirectoryName(source)! : LocalPath(outputDirectory);
        if (!File.Exists(source)) throw new FileNotFoundException(Lang.Get("lang.kitopiaex.ffmpeg.missing"), source);
        if (KitopiaEx.Ffmpeg is not { HasRequiredFiles: true } tools)
            throw new InvalidOperationException(Lang.Get("lang.kitopiaex.compression.ffmpeg_missing"));
        return (source, directory, tools);
    }

    private static string LocalPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // Never ask the OS to open a UNC share, device namespace, alternate stream or mapped network drive.
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal) ||
            path.IndexOf(":", OperatingSystem.IsWindows() ? 2 : 0, StringComparison.Ordinal) >= 0)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.ffmpeg.local"), nameof(path));
        path = Path.GetFullPath(path);
        var root = Path.GetPathRoot(path)!;
        if (OperatingSystem.IsWindows() && (root.Length != 3 || new DriveInfo(root).DriveType == DriveType.Network))
            throw new ArgumentException(Lang.Get("lang.kitopiaex.ffmpeg.local"), nameof(path));
        var current = root;
        foreach (var segment in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Path.Exists(current)) break;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException(Lang.Get("lang.kitopiaex.ffmpeg.local"), nameof(path));
        }
        return path;
    }

    // Permit self-contained media only. In particular, a renamed playlist must not trigger secondary input requests.
    private const string Demuxers = "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,asf,flv,mpeg,mpegts," +
        "wav,flac,mp3,aac,ogg,aiff,ac3,eac3,wv,ape,srt,ass,webvtt,gif,apng,png_pipe,jpeg_pipe,webp_pipe,bmp_pipe";

    internal static Task<string> Probe(Ffmpeg ffmpeg, string source, CancellationToken ct) =>
        new VideoCompressor(ffmpeg.ToolDirectory).RunToolAsync("ffprobe", ["-v", "error", "-protocol_whitelist", "file",
            "-format_whitelist", Demuxers, "-show_entries",
            "format=format_name,duration,size,bit_rate:format_tags=title,artist,album,date:" +
            "stream=index,codec_type,codec_name,width,height,avg_frame_rate,r_frame_rate,duration,sample_rate,channels,bit_rate:" +
            "stream_disposition=attached_pic,timed_thumbnails,still_image:stream_tags=language,title",
            "-of", "json", "-i", source], null, ct);

    internal static (string Source, string Directory, Ffmpeg Tools, List<string> Args) PrepareExport(
        string inputPath, string outputDirectory, CancellationToken ct, string? secondPath = null,
        double startSeconds = 0, double? durationSeconds = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!double.IsFinite(startSeconds) || startSeconds is < 0 or > 8640000)
            throw new ArgumentOutOfRangeException(nameof(startSeconds));
        if (durationSeconds is { } duration && (!double.IsFinite(duration) || duration is < 0.001 or > 8640000))
            throw new ArgumentOutOfRangeException(nameof(durationSeconds));
        var (source, directory, ffmpeg) = Prepare(inputPath, outputDirectory, ct);
        List<string> args = ["-hide_banner", "-loglevel", "error", "-nostdin", "-abort_on", "empty_output_stream",
            "-protocol_whitelist", "file", "-format_whitelist", Demuxers];
        if (startSeconds > 0) args.AddRange(["-ss", startSeconds.ToString("0.######", CultureInfo.InvariantCulture)]);
        if (durationSeconds.HasValue)
            args.AddRange(["-t", durationSeconds.Value.ToString("0.######", CultureInfo.InvariantCulture)]);
        args.AddRange(["-i", source]);
        if (secondPath != null)
        {
            var second = LocalPath(secondPath);
            if (!File.Exists(second)) throw new FileNotFoundException(Lang.Get("lang.kitopiaex.ffmpeg.missing"), second);
            args.AddRange(["-protocol_whitelist", "file", "-format_whitelist", Demuxers, "-i", second]);
        }
        return (source, directory, ffmpeg, args);
    }

    internal static async Task<string> Export(string inputPath, string outputDirectory, string suffix, string extension,
        IReadOnlyList<string> outputOptions, CancellationToken ct, string? secondPath = null,
        double startSeconds = 0, double? durationSeconds = null)
    {
        var (source, directory, ffmpeg, args) = PrepareExport(inputPath, outputDirectory, ct, secondPath,
            startSeconds, durationSeconds);
        args.AddRange(outputOptions);
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".kitopia-{Guid.NewGuid():N}{extension}");
        // Reserve our own staging file exclusively by name. FFmpeg may truncate only this file, never the final path.
        var staging = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
        try
        {
            using (staging)
            {
                args.AddRange(["-y", temporary]);
                await new VideoCompressor(ffmpeg.ToolDirectory).RunToolAsync("ffmpeg", args, null, ct).ConfigureAwait(false);
                if (staging.Length == 0) throw new InvalidDataException(Lang.Get("lang.kitopiaex.ffmpeg.empty"));
            }
            var name = Path.GetFileNameWithoutExtension(source) + "_" + suffix;
            for (var index = 1; ; index++)
            {
                ct.ThrowIfCancellationRequested();
                var output = Path.Combine(directory, (index == 1 ? name : $"{name}_{index}") + extension);
                try
                {
                    File.Move(temporary, output);
                    return output;
                }
                catch (IOException) when (File.Exists(output)) { }
            }
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
